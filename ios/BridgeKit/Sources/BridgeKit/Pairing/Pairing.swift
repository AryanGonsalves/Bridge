import CryptoKit
import Foundation

/// What the PC's QR code encodes. The phone pins `fingerprint` on its first connection.
public struct QRPayload: Codable, Equatable, Sendable {
    public var v: Int
    public var deviceId: String
    public var name: String
    public var fingerprint: String
    public var addresses: [String]
    public var port: Int
    public var secret: String
    public var expiresAtMs: Int64

    enum CodingKeys: String, CodingKey {
        case v
        case deviceId = "id"
        case name
        case fingerprint = "fp"
        case addresses = "addrs"
        case port
        case secret
        case expiresAtMs = "exp"
    }

    public var isExpired: Bool { Int64(Date().timeIntervalSince1970 * 1000) >= expiresAtMs }
    public var secretBytes: Data? { Base64URL.decode(secret) }
}

/// Phone to PC, `POST /v1/pair`, sent over TLS with the phone's client certificate.
public struct PairRequest: Codable, Equatable, Sendable {
    public var deviceId: String
    public var name: String
    public var platform: DevicePlatform
    public var proof: String

    public init(deviceId: String, name: String, platform: DevicePlatform, proof: String) {
        self.deviceId = deviceId
        self.name = name
        self.platform = platform
        self.proof = proof
    }
}

/// PC to phone. The phone checks `proof` and shows `confirm`.
public struct PairResponse: Codable, Equatable, Sendable {
    public var deviceId: String
    public var name: String
    public var confirm: String
    public var proof: String
}

/// The math both sides run; must match `Bridge.Core.Pairing.PairingCrypto` byte for byte.
public enum PairingCrypto {
    public static let clientLabel = "bridge-pair-v1-client"
    public static let serverLabel = "bridge-pair-v1-server"
    public static let confirmLabel = "bridge-confirm-v1"

    public static func clientProof(secret: Data, phoneFingerprint: String, pcFingerprint: String) -> String {
        proof(secret: secret, label: clientLabel, phone: phoneFingerprint, pc: pcFingerprint)
    }

    public static func serverProof(secret: Data, phoneFingerprint: String, pcFingerprint: String) -> String {
        proof(secret: secret, label: serverLabel, phone: phoneFingerprint, pc: pcFingerprint)
    }

    private static func proof(secret: Data, label: String, phone: String, pc: String) -> String {
        let message = Data("\(label)|\(phone)|\(pc)".utf8)
        let mac = HMAC<SHA256>.authenticationCode(for: message, using: SymmetricKey(data: secret))
        return Base64URL.encode(Data(mac))
    }

    /// Constant-time comparison of two proofs.
    public static func proofsMatch(_ a: String, _ b: String) -> Bool {
        let x = Array(a.utf8), y = Array(b.utf8)
        guard x.count == y.count else { return false }
        var difference: UInt8 = 0
        for i in 0..<x.count { difference |= x[i] ^ y[i] }
        return difference == 0
    }

    /// 6-digit code both screens show. Order of the fingerprints does not matter.
    public static func confirmationCode(_ fingerprintA: String, _ fingerprintB: String) -> String {
        let (first, second) = fingerprintA.utf8.lexicographicallyPrecedes(fingerprintB.utf8) || fingerprintA == fingerprintB
            ? (fingerprintA, fingerprintB)
            : (fingerprintB, fingerprintA)
        let digest = Array(SHA256.hash(data: Data("\(confirmLabel)|\(first)|\(second)".utf8)))
        let number = (UInt32(digest[0]) << 24 | UInt32(digest[1]) << 16 | UInt32(digest[2]) << 8 | UInt32(digest[3])) % 1_000_000
        return String(format: "%06u", number)
    }
}

/// The text in the pairing QR code: `bridge://pair?d=<base64url JSON>`.
public enum PairingLink {
    public static let prefix = "bridge://pair?d="

    public static func parse(_ text: String) throws -> QRPayload {
        guard text.hasPrefix(prefix), let data = Base64URL.decode(String(text.dropFirst(prefix.count))) else {
            throw PairingError.notAPairingLink
        }
        let payload: QRPayload
        do {
            payload = try ProtocolJSON.decoder().decode(QRPayload.self, from: data)
        } catch {
            throw PairingError.notAPairingLink
        }
        guard payload.v == 1 else { throw PairingError.unsupportedVersion(payload.v) }
        return payload
    }

    public static func make(_ payload: QRPayload) throws -> String {
        prefix + Base64URL.encode(try ProtocolJSON.encoder().encode(payload))
    }
}

public enum PairingError: Error, Equatable {
    case notAPairingLink
    case unsupportedVersion(Int)
    case expired
    case serverProofMismatch
    case codeMismatch
    case rejected(status: Int, code: String)
    case unreachable
}

public enum Base64URL {
    public static func encode(_ data: Data) -> String {
        data.base64EncodedString()
            .replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_")
            .replacingOccurrences(of: "=", with: "")
    }

    public static func decode(_ text: String) -> Data? {
        var s = text.replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        let padding = (4 - s.count % 4) % 4
        s += String(repeating: "=", count: padding)
        return Data(base64Encoded: s)
    }
}
