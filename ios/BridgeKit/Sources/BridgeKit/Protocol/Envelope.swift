import Foundation

public enum ProtocolError: Error, Equatable, CustomStringConvertible {
    case invalidJSON
    case missingField(String)
    case unsupportedVersion(Int)
    case badBody(String)

    public var description: String {
        switch self {
        case .invalidJSON: return "Frame is not valid JSON."
        case .missingField(let name): return "Frame is missing '\(name)'."
        case .unsupportedVersion(let v): return "Unsupported protocol version \(v)."
        case .badBody(let detail): return "Message body could not be read: \(detail)"
        }
    }
}

public enum ProtocolJSON {
    public static func encoder() -> JSONEncoder {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
        return encoder
    }

    public static func decoder() -> JSONDecoder { JSONDecoder() }
}

/// One control-channel frame. Matches `protocol/schemas/v1.schema.json`.
///
/// The body is kept as raw JSON bytes so a frame can be parsed before its type is known, and so numbers and
/// booleans pass through exactly as the sender wrote them.
public struct Envelope: Equatable, Sendable {
    public static let currentVersion = 1

    public var v: Int
    public var id: String
    public var type: String
    public var from: String
    public var ts: Int64
    /// The `body` object as UTF-8 JSON.
    public var bodyJSON: Data

    public init(type: String, from: String, bodyJSON: Data = Data("{}".utf8), id: String = ULID.make(), ts: Int64? = nil) {
        self.v = Envelope.currentVersion
        self.id = id
        self.type = type
        self.from = from
        self.ts = ts ?? Int64(Date().timeIntervalSince1970 * 1000)
        self.bodyJSON = bodyJSON
    }

    public init<Body: Encodable>(type: String, from: String, body: Body, id: String = ULID.make()) throws {
        self.init(type: type, from: from, bodyJSON: try ProtocolJSON.encoder().encode(body), id: id)
    }

    public func decodeBody<Body: Decodable>(_ type: Body.Type) throws -> Body {
        do {
            return try ProtocolJSON.decoder().decode(type, from: bodyJSON)
        } catch {
            throw ProtocolError.badBody(String(describing: error))
        }
    }

    public func serialized() throws -> String {
        let body = try JSONSerialization.jsonObject(with: bodyJSON)
        let object: [String: Any] = ["v": v, "id": id, "type": type, "from": from, "ts": ts, "body": body]
        let data = try JSONSerialization.data(withJSONObject: object, options: [.sortedKeys, .withoutEscapingSlashes])
        return String(decoding: data, as: UTF8.self)
    }

    public static func parse(_ text: String) throws -> Envelope {
        guard let data = text.data(using: .utf8),
              let object = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else {
            throw ProtocolError.invalidJSON
        }
        for field in ["v", "id", "type", "from", "ts", "body"] where object[field] == nil {
            throw ProtocolError.missingField(field)
        }
        guard let version = (object["v"] as? NSNumber)?.intValue else { throw ProtocolError.missingField("v") }
        guard version == currentVersion else { throw ProtocolError.unsupportedVersion(version) }
        guard let type = object["type"] as? String, !type.isEmpty else { throw ProtocolError.missingField("type") }
        guard let from = object["from"] as? String, !from.isEmpty else { throw ProtocolError.missingField("from") }
        guard let id = object["id"] as? String else { throw ProtocolError.missingField("id") }
        guard let ts = (object["ts"] as? NSNumber)?.int64Value else { throw ProtocolError.missingField("ts") }
        guard let body = object["body"], JSONSerialization.isValidJSONObject(body) else {
            throw ProtocolError.missingField("body")
        }
        let bodyJSON = try JSONSerialization.data(withJSONObject: body, options: [.sortedKeys, .withoutEscapingSlashes])
        return Envelope(type: type, from: from, bodyJSON: bodyJSON, id: id, ts: ts)
    }
}
