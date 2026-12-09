import CryptoKit
import Foundation

/// The phone's long-lived identity: a device ID and a P-256 key. The self-signed certificate is presented to the
/// PC as the TLS client certificate; the PC pins the key's fingerprint during pairing.
public struct DeviceIdentity: Sendable {
    public let deviceId: String
    public let privateKey: P256.Signing.PrivateKey

    public init(deviceId: String = UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased(),
                privateKey: P256.Signing.PrivateKey = P256.Signing.PrivateKey()) {
        self.deviceId = deviceId
        self.privateKey = privateKey
    }

    /// DER SubjectPublicKeyInfo, the same bytes .NET's ExportSubjectPublicKeyInfo produces.
    public var subjectPublicKeyInfo: Data { privateKey.publicKey.derRepresentation }

    /// Lowercase hex SHA-256 of the SubjectPublicKeyInfo.
    public var fingerprint: String { Fingerprint.of(subjectPublicKeyInfo: subjectPublicKeyInfo) }

    /// A self-signed X.509 v3 certificate over this key, valid for 20 years, usable for TLS client and server auth.
    public func selfSignedCertificate(now: Date = Date()) throws -> Data {
        try SelfSignedCertificate.make(commonName: "Bridge \(deviceId)", key: privateKey, notBefore: now.addingTimeInterval(-86_400),
                                       notAfter: now.addingTimeInterval(20 * 365 * 86_400))
    }
}

public enum Fingerprint {
    public static func of(subjectPublicKeyInfo: Data) -> String {
        SHA256.hash(data: subjectPublicKeyInfo).map { String(format: "%02x", $0) }.joined()
    }

    /// Groups a fingerprint for display: "ab12 cd34 ...".
    public static func pretty(_ fingerprint: String) -> String {
        stride(from: 0, to: fingerprint.count, by: 4).map { start -> String in
            let s = fingerprint.index(fingerprint.startIndex, offsetBy: start)
            let e = fingerprint.index(s, offsetBy: 4, limitedBy: fingerprint.endIndex) ?? fingerprint.endIndex
            return String(fingerprint[s..<e])
        }.joined(separator: " ")
    }
}

enum SelfSignedCertificate {
    private static let ecdsaWithSHA256 = "1.2.840.10045.4.3.2"
    private static let commonNameOID = "2.5.4.3"
    private static let basicConstraintsOID = "2.5.29.19"
    private static let keyUsageOID = "2.5.29.15"
    private static let extKeyUsageOID = "2.5.29.37"
    private static let serverAuthOID = "1.3.6.1.5.5.7.3.1"
    private static let clientAuthOID = "1.3.6.1.5.5.7.3.2"

    static func make(commonName: String, key: P256.Signing.PrivateKey, notBefore: Date, notAfter: Date) throws -> Data {
        let tbs = tbsCertificate(commonName: commonName, publicKeyInfo: Array(key.publicKey.derRepresentation),
                                 notBefore: notBefore, notAfter: notAfter)
        let signature = try key.signature(for: Data(tbs)).derRepresentation
        let certificate = DER.sequence([
            tbs,
            DER.sequence([DER.objectIdentifier(ecdsaWithSHA256)]),
            DER.bitString(Array(signature)),
        ])
        return Data(certificate)
    }

    static func tbsCertificate(commonName: String, publicKeyInfo: [UInt8], notBefore: Date, notAfter: Date) -> [UInt8] {
        var serial = [UInt8](repeating: 0, count: 16)
        var generator = SystemRandomNumberGenerator()
        for i in serial.indices { serial[i] = UInt8.random(in: .min ... .max, using: &generator) }
        serial[0] &= 0x7F
        serial[0] |= 0x01 // never zero, never negative

        let name = DER.sequence([
            DER.set([DER.sequence([DER.objectIdentifier(commonNameOID), DER.utf8String(commonName)])]),
        ])

        let extensions = DER.sequence([
            // Basic constraints, critical: not a CA.
            DER.sequence([DER.objectIdentifier(basicConstraintsOID), DER.boolean(true), DER.octetString(DER.sequence([]))]),
            // Key usage, critical: digitalSignature (bit 0) -> BIT STRING with 7 unused bits, value 0x80.
            DER.sequence([DER.objectIdentifier(keyUsageOID), DER.boolean(true), DER.octetString(DER.tlv(0x03, [0x07, 0x80]))]),
            // Extended key usage: server and client authentication.
            DER.sequence([DER.objectIdentifier(extKeyUsageOID),
                          DER.octetString(DER.sequence([DER.objectIdentifier(serverAuthOID), DER.objectIdentifier(clientAuthOID)]))]),
        ])

        return DER.sequence([
            DER.explicit(0, DER.integer(2)), // version v3
            DER.integer(serial),
            DER.sequence([DER.objectIdentifier(ecdsaWithSHA256)]),
            name,
            DER.sequence([DER.time(notBefore), DER.time(notAfter)]),
            name,
            publicKeyInfo,
            DER.explicit(3, extensions),
        ])
    }
}
