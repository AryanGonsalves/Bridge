import CryptoKit
import Foundation

/// Builds clip.push bodies and the hashes the PC checks.
public enum ClipFactory {
    public static func text(_ text: String) -> ClipPushBody {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        let isURL: Bool = {
            guard let url = URL(string: trimmed), let scheme = url.scheme?.lowercased() else { return false }
            return (scheme == "http" || scheme == "https") && url.host != nil
        }()
        return ClipPushBody(kind: isURL ? .url : .text, sha256: sha256Hex(Data(text.utf8)), text: text, size: text.utf8.count)
    }

    /// Inline when small; otherwise the caller uploads the bytes first and passes the blob reference.
    public static func image(_ bytes: Data, mime: String, blobRef: String? = nil) throws -> ClipPushBody {
        guard bytes.count <= ClipLimits.maxClipBytes else { throw ClipError.tooLarge }
        if bytes.count <= ClipLimits.inlineImageBytes {
            return ClipPushBody(kind: .image, sha256: sha256Hex(bytes), mime: mime, data: bytes.base64EncodedString(), size: bytes.count)
        }
        guard let blobRef else { throw ClipError.needsBlob }
        return ClipPushBody(kind: .image, sha256: sha256Hex(bytes), mime: mime, blobRef: blobRef, size: bytes.count)
    }

    public static func sha256Hex(_ data: Data) -> String {
        SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
    }

    /// Checks a received text clip against its hash.
    public static func verify(_ clip: ClipPushBody, imageBytes: Data? = nil) -> Bool {
        switch clip.kind {
        case .text, .url:
            guard let text = clip.text else { return false }
            return sha256Hex(Data(text.utf8)) == clip.sha256.lowercased()
        case .image:
            guard let bytes = imageBytes else { return false }
            return sha256Hex(bytes) == clip.sha256.lowercased()
        }
    }
}

public enum ClipError: Error, Equatable {
    case tooLarge
    case needsBlob
}
