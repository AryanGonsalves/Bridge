import CryptoKit
import Foundation
import Security

/// Keeps the phone's identity in the Keychain and turns it into a `SecIdentity` for TLS client authentication.
///
/// Stored as one generic-password item holding the device ID, the raw P-256 private key and the certificate.
/// The key and certificate are also added to the Keychain as key/certificate items so iOS can pair them into
/// a `SecIdentity`, which is what URLSession needs to answer a client-certificate challenge.
public final class IdentityStore {
    public struct Stored: Codable {
        public var deviceId: String
        public var privateKey: Data
        public var certificate: Data
    }

    private let service: String
    private let label: String

    public init(service: String = "app.bridge.identity", label: String = "Bridge device identity") {
        self.service = service
        self.label = label
    }

    /// Loads the identity, creating and saving a new one on first use.
    public func loadOrCreate() throws -> (identity: DeviceIdentity, certificate: Data) {
        if let stored = try load() {
            let key = try P256.Signing.PrivateKey(rawRepresentation: stored.privateKey)
            return (DeviceIdentity(deviceId: stored.deviceId, privateKey: key), stored.certificate)
        }
        let identity = DeviceIdentity()
        let certificate = try identity.selfSignedCertificate()
        try save(Stored(deviceId: identity.deviceId, privateKey: identity.privateKey.rawRepresentation, certificate: certificate))
        return (identity, certificate)
    }

    /// Returns a SecIdentity for URLSession client authentication, importing key and certificate if needed.
    public func secIdentity(for identity: DeviceIdentity, certificate: Data) throws -> SecIdentity {
        if let existing = try findIdentity(certificate: certificate) { return existing }

        // Private key.
        let keyAttributes: [CFString: Any] = [
            kSecAttrKeyType: kSecAttrKeyTypeECSECPrimeRandom,
            kSecAttrKeyClass: kSecAttrKeyClassPrivate,
            kSecAttrKeySizeInBits: 256,
        ]
        var error: Unmanaged<CFError>?
        // SecKey expects the x963 public point followed by the private scalar.
        let x963 = identity.privateKey.x963Representation
        guard let secKey = SecKeyCreateWithData(x963 as CFData, keyAttributes as CFDictionary, &error) else {
            throw IdentityError.keychain("SecKeyCreateWithData failed: \(String(describing: error?.takeRetainedValue()))")
        }
        let addKey: [CFString: Any] = [
            kSecClass: kSecClassKey,
            kSecValueRef: secKey,
            kSecAttrLabel: label,
            kSecAttrAccessible: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
        ]
        let keyStatus = SecItemAdd(addKey as CFDictionary, nil)
        guard keyStatus == errSecSuccess || keyStatus == errSecDuplicateItem else {
            throw IdentityError.keychain("Adding key failed (\(keyStatus))")
        }

        // Certificate.
        guard let secCertificate = SecCertificateCreateWithData(nil, certificate as CFData) else {
            throw IdentityError.keychain("Certificate is not valid DER")
        }
        let addCertificate: [CFString: Any] = [
            kSecClass: kSecClassCertificate,
            kSecValueRef: secCertificate,
            kSecAttrLabel: label,
        ]
        let certStatus = SecItemAdd(addCertificate as CFDictionary, nil)
        guard certStatus == errSecSuccess || certStatus == errSecDuplicateItem else {
            throw IdentityError.keychain("Adding certificate failed (\(certStatus))")
        }

        guard let created = try findIdentity(certificate: certificate) else {
            throw IdentityError.keychain("Keychain did not pair the key and certificate into an identity")
        }
        return created
    }

    /// Removes everything, for "unpair and reset".
    public func reset() {
        SecItemDelete([kSecClass: kSecClassGenericPassword, kSecAttrService: service] as CFDictionary)
        SecItemDelete([kSecClass: kSecClassKey, kSecAttrLabel: label] as CFDictionary)
        SecItemDelete([kSecClass: kSecClassCertificate, kSecAttrLabel: label] as CFDictionary)
    }

    // MARK: - Private

    private func load() throws -> Stored? {
        let query: [CFString: Any] = [
            kSecClass: kSecClassGenericPassword,
            kSecAttrService: service,
            kSecReturnData: true,
            kSecMatchLimit: kSecMatchLimitOne,
        ]
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let data = result as? Data else {
            throw IdentityError.keychain("Reading identity failed (\(status))")
        }
        return try JSONDecoder().decode(Stored.self, from: data)
    }

    private func save(_ stored: Stored) throws {
        let data = try JSONEncoder().encode(stored)
        SecItemDelete([kSecClass: kSecClassGenericPassword, kSecAttrService: service] as CFDictionary)
        let add: [CFString: Any] = [
            kSecClass: kSecClassGenericPassword,
            kSecAttrService: service,
            kSecAttrAccount: "identity",
            kSecValueData: data,
            kSecAttrAccessible: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
        ]
        let status = SecItemAdd(add as CFDictionary, nil)
        guard status == errSecSuccess else { throw IdentityError.keychain("Saving identity failed (\(status))") }
    }

    private func findIdentity(certificate: Data) throws -> SecIdentity? {
        let query: [CFString: Any] = [
            kSecClass: kSecClassIdentity,
            kSecReturnRef: true,
            kSecMatchLimit: kSecMatchLimitAll,
        ]
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let identities = result as? [SecIdentity] else { return nil }
        for identity in identities {
            var secCertificate: SecCertificate?
            if SecIdentityCopyCertificate(identity, &secCertificate) == errSecSuccess,
               let secCertificate, SecCertificateCopyData(secCertificate) as Data == certificate {
                return identity
            }
        }
        return nil
    }
}

public enum IdentityError: Error, CustomStringConvertible {
    case keychain(String)
    public var description: String {
        switch self {
        case .keychain(let message): return message
        }
    }
}
