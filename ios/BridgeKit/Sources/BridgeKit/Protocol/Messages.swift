import Foundation

/// Message type strings for protocol v1. Unknown types are ignored by receivers.
public enum MessageType {
    public static let hello = "hello"
    public static let clipPush = "clip.push"
    public static let clipAck = "clip.ack"
    public static let fileOffer = "file.offer"
    public static let fileAccept = "file.accept"
    public static let fileReject = "file.reject"
    public static let fileDone = "file.done"
    public static let urlOpen = "url.open"
    public static let ping = "ping"
    public static let pong = "pong"
    public static let error = "error"
}

public enum Capability {
    public static let clipText = "clip.text"
    public static let clipImage = "clip.image"
    public static let files = "files"
    public static let url = "url"
    public static let all = [clipText, clipImage, files, url]
}

public enum DevicePlatform: String, Codable, Sendable {
    case windows, ios, ipados, other
}

public enum ClipKind: String, Codable, Sendable {
    case text, url, image
}

public enum ClipLimits {
    /// Images at or below this size are sent inline as base64.
    public static let inlineImageBytes = 256 * 1024
    /// Clipboard items above this size go through file transfer instead.
    public static let maxClipBytes = 10 * 1024 * 1024
}

public struct HelloBody: Codable, Equatable, Sendable {
    public var name: String
    public var platform: DevicePlatform
    public var appVersion: String
    public var capabilities: [String]

    public init(name: String, platform: DevicePlatform, appVersion: String, capabilities: [String] = Capability.all) {
        self.name = name
        self.platform = platform
        self.appVersion = appVersion
        self.capabilities = capabilities
    }
}

public struct ClipPushBody: Codable, Equatable, Sendable {
    public var kind: ClipKind
    public var sha256: String
    public var text: String?
    public var mime: String?
    public var data: String?
    public var blobRef: String?
    public var size: Int?

    public init(kind: ClipKind, sha256: String, text: String? = nil, mime: String? = nil,
                data: String? = nil, blobRef: String? = nil, size: Int? = nil) {
        self.kind = kind
        self.sha256 = sha256
        self.text = text
        self.mime = mime
        self.data = data
        self.blobRef = blobRef
        self.size = size
    }
}

public struct ClipAckBody: Codable, Equatable, Sendable {
    public var id: String
    public init(id: String) { self.id = id }
}

public struct FileMeta: Codable, Equatable, Sendable {
    public var name: String
    public var size: Int64
    public var mime: String
    public var sha256: String

    public init(name: String, size: Int64, mime: String, sha256: String) {
        self.name = name
        self.size = size
        self.mime = mime
        self.sha256 = sha256
    }
}

public struct FileOfferBody: Codable, Equatable, Sendable {
    public var files: [FileMeta]
    public init(files: [FileMeta]) { self.files = files }
}

/// When the PC receives, it returns one upload path per file. When the phone receives, `uploadUrls` is nil
/// and the phone downloads from `/v1/blob/out/{offerId}/{index}`.
public struct FileAcceptBody: Codable, Equatable, Sendable {
    public var offerId: String
    public var uploadUrls: [String]?
    public init(offerId: String, uploadUrls: [String]? = nil) {
        self.offerId = offerId
        self.uploadUrls = uploadUrls
    }
}

public struct FileRejectBody: Codable, Equatable, Sendable {
    public var offerId: String
    public var reason: String
    public init(offerId: String, reason: String) {
        self.offerId = offerId
        self.reason = reason
    }
}

public struct FileResult: Codable, Equatable, Sendable {
    public var name: String
    public var ok: Bool
    public var error: String?
    public init(name: String, ok: Bool, error: String? = nil) {
        self.name = name
        self.ok = ok
        self.error = error
    }
}

public struct FileDoneBody: Codable, Equatable, Sendable {
    public var offerId: String
    public var results: [FileResult]
    public init(offerId: String, results: [FileResult]) {
        self.offerId = offerId
        self.results = results
    }
}

public struct UrlOpenBody: Codable, Equatable, Sendable {
    public var url: String
    public var title: String?
    public init(url: String, title: String? = nil) {
        self.url = url
        self.title = title
    }
}

public struct ErrorBody: Codable, Equatable, Sendable {
    public var code: String
    public var message: String
    public var refId: String?
    public init(code: String, message: String, refId: String? = nil) {
        self.code = code
        self.message = message
        self.refId = refId
    }
}
