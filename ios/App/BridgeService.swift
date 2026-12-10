import BridgeKit
import Foundation
import Security
import UIKit

/// Storage and one-shot actions shared by the app UI and the App Intents (Back Tap, Action Button, Shortcuts).
/// Intents run in the app's own process, so plain UserDefaults and the Keychain are enough; no App Group needed.
enum BridgeService {
    private static let pairedPCKey = "pairedPC"
    private static let pendingClipKey = "pendingClipFromPC"

    static let identityStore = IdentityStore()

    // MARK: - Persistence

    static var pairedPC: PairedPC? {
        get {
            guard let data = UserDefaults.standard.data(forKey: pairedPCKey) else { return nil }
            return try? JSONDecoder().decode(PairedPC.self, from: data)
        }
        set {
            if let newValue, let data = try? JSONEncoder().encode(newValue) {
                UserDefaults.standard.set(data, forKey: pairedPCKey)
            } else {
                UserDefaults.standard.removeObject(forKey: pairedPCKey)
            }
        }
    }

    /// The latest clipboard image from the PC that has not been put on the iPhone clipboard yet (kept as a file).
    static var pendingClipImage: Data? {
        get { try? Data(contentsOf: pendingImageURL) }
        set {
            if let newValue { try? newValue.write(to: pendingImageURL, options: .atomic) }
            else { try? FileManager.default.removeItem(at: pendingImageURL) }
        }
    }

    private static var pendingImageURL: URL {
        FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask)[0].appendingPathComponent("pending-clip-image")
    }

    /// The latest clipboard text from the PC that has not been put on the iPhone clipboard yet.
    static var pendingClipText: String? {
        get { UserDefaults.standard.string(forKey: pendingClipKey) }
        set { UserDefaults.standard.set(newValue, forKey: pendingClipKey) }
    }

    // MARK: - Identity

    struct Credentials {
        let identity: DeviceIdentity
        let secIdentity: SecIdentity
    }

    static func credentials() throws -> Credentials {
        let (identity, certificate) = try identityStore.loadOrCreate()
        let secIdentity = try identityStore.secIdentity(for: identity, certificate: certificate)
        return Credentials(identity: identity, secIdentity: secIdentity)
    }

    @MainActor static var deviceName: String { UIDevice.current.name }

    @MainActor static var platform: DevicePlatform {
        UIDevice.current.userInterfaceIdiom == .pad ? .ipados : .ios
    }

    @MainActor static func hello() -> HelloBody {
        let version = Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "0.0.0"
        return HelloBody(name: deviceName, platform: platform, appVersion: version)
    }

    // MARK: - One-shot send (used by the App Intent)

    enum SendError: LocalizedError {
        case notPaired
        case emptyClipboard

        var errorDescription: String? {
            switch self {
            case .notPaired: return "Bridge isn't paired with a PC yet. Open Bridge and scan the code on your PC."
            case .emptyClipboard: return "The clipboard is empty."
            }
        }
    }

    /// What is on the iPhone clipboard right now. Reading it may show the iOS paste prompt unless
    /// Settings > Bridge > Paste from Other Apps is set to Allow.
    @MainActor static func readClipboard() -> LocalClip? {
        let board = UIPasteboard.general
        if board.hasImages, let image = board.image, let encoded = encodeForClipboard(image) {
            return .image(encoded.data, mime: encoded.mime)
        }
        if board.hasURLs, let url = board.url { return .text(url.absoluteString) }
        if board.hasStrings, let text = board.string, !text.isEmpty { return .text(text) }
        return nil
    }

    enum LocalClip {
        case text(String)
        case image(Data, mime: String)

        var summary: String {
            switch self {
            case .text(let text): return text.count > 40 ? String(text.prefix(40)) + "…" : text
            case .image(let data, _): return "an image (\(ByteCountFormatter.string(fromByteCount: Int64(data.count), countStyle: .file)))"
            }
        }
    }

    /// PNG when it fits the 10 MB clipboard limit (screenshots stay pixel-perfect); otherwise JPEG, stepping the
    /// quality down until it fits (full-size camera photos). Returns nil only if even that is too large.
    static func encodeForClipboard(_ image: UIImage) -> (data: Data, mime: String)? {
        if let png = image.pngData(), png.count <= ClipLimits.maxClipBytes {
            return (png, "image/png")
        }
        for quality in [0.9, 0.75, 0.6, 0.45] as [CGFloat] {
            if let jpeg = image.jpegData(compressionQuality: quality), jpeg.count <= ClipLimits.maxClipBytes {
                return (jpeg, "image/jpeg")
            }
        }
        return nil
    }

    /// Connects, sends the clipboard, waits for the PC's acknowledgement, and disconnects.
    @MainActor static func sendClipboardOnce() async throws -> String {
        guard let pc = pairedPC else { throw SendError.notPaired }
        guard let clip = readClipboard() else { throw SendError.emptyClipboard }
        let credentials = try credentials()
        let connection = BridgeConnection(pc: pc, identity: credentials.identity, secIdentity: credentials.secIdentity, hello: hello())
        let address = try await connection.connect()
        defer { connection.disconnect(reason: "sent") }
        switch clip {
        case .text(let text): try await connection.sendClipboardText(text)
        case .image(let data, let mime): try await connection.sendClipboardImage(data, mime: mime)
        }
        var updated = pc
        updated.prefer(address)
        pairedPC = updated
        return clip.summary
    }
}
