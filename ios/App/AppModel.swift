import BridgeKit
import Foundation
import SwiftUI
import UIKit

/// App state: pairing, the live connection to the PC, and what arrived from it.
@MainActor
final class AppModel: ObservableObject {
    enum Status: Equatable {
        case unpaired
        case pairing(code: String)
        case connecting
        case connected(pcName: String)
        case offline(reason: String)
    }

    struct FromPC: Equatable {
        enum Content: Equatable {
            case text(String)
            case image(Data)
        }
        var content: Content
        var receivedAt: Date
        var copied: Bool
    }

    @Published private(set) var status: Status = .unpaired
    @Published private(set) var pc: PairedPC?
    @Published private(set) var fromPC: FromPC?
    @Published var banner: String?
    @Published private(set) var isSending = false
    @Published var autoCopyFromPC: Bool {
        didSet { UserDefaults.standard.set(autoCopyFromPC, forKey: "autoCopyFromPC") }
    }

    private var connection: BridgeConnection?
    private var isActive = false
    private var reconnectTask: Task<Void, Never>?

    init() {
        autoCopyFromPC = UserDefaults.standard.object(forKey: "autoCopyFromPC") as? Bool ?? true
        pc = BridgeService.pairedPC
        status = pc == nil ? .unpaired : .offline(reason: "Not connected yet")
        loadPending()
    }

    /// Picks up an item a background Bluetooth wake fetched but iOS didn't let it put on the clipboard.
    private func loadPending() {
        if let image = BridgeService.pendingClipImage {
            fromPC = FromPC(content: .image(image), receivedAt: Date(), copied: false)
        } else if let text = BridgeService.pendingClipText {
            fromPC = FromPC(content: .text(text), receivedAt: Date(), copied: false)
        }
    }

    // MARK: - Scene lifecycle

    func becameActive() {
        isActive = true
        loadPending()
        applyPendingClipIfNeeded()
        connect()
    }

    func enteredBackground() {
        isActive = false
        Presence.foregroundConnected = false
        reconnectTask?.cancel()
        // iOS suspends the app shortly; close cleanly so the PC queues clipboard items instead of losing them.
        connection?.disconnect(reason: "app in background")
        connection = nil
    }

    // MARK: - Pairing

    func handle(url: URL) {
        guard url.scheme == "bridge" else { return }
        do {
            let payload = try PairingLink.parse(url.absoluteString)
            Task { await pair(with: payload) }
        } catch {
            banner = (error as? PairingError)?.description ?? "That isn't a Bridge pairing code."
        }
    }

    /// For when the Camera app isn't an option: copy the pairing link on the PC and paste it here.
    func pairFromClipboard() {
        guard let text = UIPasteboard.general.string, let url = URL(string: text.trimmingCharacters(in: .whitespacesAndNewlines)) else {
            banner = "Copy the bridge://pair link from your PC first."
            return
        }
        handle(url: url)
    }

    private func pair(with payload: QRPayload) async {
        do {
            let credentials = try BridgeService.credentials()
            let client = PairingClient(identity: credentials.identity, secIdentity: credentials.secIdentity,
                                       deviceName: BridgeService.deviceName, platform: BridgeService.platform)
            status = .pairing(code: client.confirmationCode(for: payload))
            let paired = try await client.pair(with: payload)
            BridgeService.pairedPC = paired
            pc = paired
            banner = "Paired with \(paired.name)."
            Notify.requestPermission()
            Presence.shared.start()
            Diagnostics.add("Paired with \(paired.name)")
            connect()
        } catch {
            status = pc == nil ? .unpaired : .offline(reason: "Pairing failed")
            banner = (error as? PairingError)?.description ?? String(describing: error)
        }
    }

    func unpair() {
        Presence.shared.forget()
        Presence.foregroundConnected = false
        connection?.disconnect(reason: "unpaired")
        connection = nil
        BridgeService.pairedPC = nil
        BridgeService.pendingClipText = nil
        BridgeService.pendingClipImage = nil
        pc = nil
        fromPC = nil
        status = .unpaired
    }

    // MARK: - Connection

    func connect() {
        guard let pc, isActive else { return }
        if connection?.isConnected == true { return }
        reconnectTask?.cancel()
        status = .connecting
        reconnectTask = Task { [weak self] in
            guard let self else { return }
            do {
                let credentials = try BridgeService.credentials()
                let connection = BridgeConnection(pc: pc, identity: credentials.identity, secIdentity: credentials.secIdentity,
                                                  hello: BridgeService.hello())
                connection.onEvent = { [weak self] event in
                    Task { @MainActor in self?.handle(event) }
                }
                self.connection = connection
                let address = try await connection.connect()
                var updated = pc
                updated.prefer(address)
                BridgeService.pairedPC = updated
                self.pc = updated
            } catch {
                self.status = .offline(reason: (error as? CustomStringConvertible)?.description ?? error.localizedDescription)
                self.scheduleReconnect()
            }
        }
    }

    private func scheduleReconnect() {
        guard isActive else { return }
        reconnectTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 5_000_000_000)
            guard !Task.isCancelled else { return }
            self?.connect()
        }
    }

    private func handle(_ event: BridgeEvent) {
        switch event {
        case .connected(let name):
            status = .connected(pcName: name)
            Presence.foregroundConnected = true
        case .disconnected(let reason):
            Presence.foregroundConnected = false
            if pc != nil { status = .offline(reason: reason) }
            if isActive && reason != "reconnecting" && reason != "app in background" { scheduleReconnect() }
        case .clipboard(let clip, let imageData):
            receive(clip, imageData: imageData)
        case .openURL(let body):
            if let url = URL(string: body.url), isActive {
                UIApplication.shared.open(url)
                banner = "Opened a link from your PC."
            }
        case .fileOffer(let offerId, let offer):
            Task { await accept(offerId, offer) }
        case .error(let message):
            banner = message
        }
    }

    // MARK: - Clipboard

    private func receive(_ clip: ClipPushBody, imageData: Data?) {
        let content: FromPC.Content
        if let imageData { content = .image(imageData) } else { content = .text(clip.text ?? "") }
        fromPC = FromPC(content: content, receivedAt: Date(), copied: false)

        switch content {
        case .text(let text): BridgeService.pendingClipText = text
        case .image(let data): BridgeService.pendingClipImage = data
        }
        if isActive && autoCopyFromPC {
            copyFromPC()
        } else {
            notifyClipboard(content)
        }
    }

    /// Puts the PC's latest item on the iPhone clipboard. Writing never shows a prompt.
    func copyFromPC() {
        guard var item = fromPC else { return }
        switch item.content {
        case .text(let text): UIPasteboard.general.string = text
        case .image(let data): UIPasteboard.general.image = UIImage(data: data)
        }
        item.copied = true
        fromPC = item
        BridgeService.pendingClipText = nil
        BridgeService.pendingClipImage = nil
    }

    private func applyPendingClipIfNeeded() {
        guard autoCopyFromPC, let item = fromPC, !item.copied else { return }
        copyFromPC()
        banner = "Copied from your PC."
    }

    func sendClipboard() {
        guard !isSending else { return }
        isSending = true
        Task {
            defer { isSending = false }
            guard let connection, connection.isConnected else {
                banner = "Not connected to your PC yet."
                return
            }
            guard let clip = BridgeService.readClipboard() else {
                banner = "Your clipboard is empty."
                return
            }
            do {
                switch clip {
                case .text(let text): try await connection.sendClipboardText(text)
                case .image(let data, let mime): try await connection.sendClipboardImage(data, mime: mime)
                }
                banner = "Sent \(clip.summary) to your PC."
            } catch {
                banner = "Couldn't send: \((error as? CustomStringConvertible)?.description ?? error.localizedDescription)"
            }
        }
    }

    // MARK: - Files

    private func accept(_ offerId: String, _ offer: FileOfferBody) async {
        guard let connection else { return }
        do {
            let folder = try receivedFolder()
            let saved = try await connection.acceptOffer(offerId, offer, saveTo: folder)
            banner = "Saved \(saved.count) file(s) to Files > On My iPhone > Bridge > Received."
        } catch {
            banner = "Couldn't receive files: \(error.localizedDescription)"
        }
    }

    private func receivedFolder() throws -> URL {
        let documents = try FileManager.default.url(for: .documentDirectory, in: .userDomainMask, appropriateFor: nil, create: true)
        let folder = documents.appendingPathComponent("Received", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        return folder
    }

    // MARK: - Notifications

    private func notifyClipboard(_ content: FromPC.Content) {
        switch content {
        case .text(let text): Notify.post(title: "Copied on PC", body: text.count > 120 ? String(text.prefix(120)) + "…" : text)
        case .image: Notify.post(title: "Copied on PC", body: "An image. Open Bridge to paste it here.")
        }
    }
}
