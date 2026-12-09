import Foundation
import Security

/// A PC this phone is paired with. Saved after pairing; the fingerprint is pinned on every connection.
public struct PairedPC: Codable, Equatable, Sendable {
    public var deviceId: String
    public var name: String
    public var fingerprint: String
    public var addresses: [String]
    public var port: Int
    public var pairedAt: Date

    public init(deviceId: String, name: String, fingerprint: String, addresses: [String], port: Int, pairedAt: Date = Date()) {
        self.deviceId = deviceId
        self.name = name
        self.fingerprint = fingerprint
        self.addresses = addresses
        self.port = port
        self.pairedAt = pairedAt
    }

    /// Moves an address that just worked to the front, so the next connection tries it first.
    public mutating func prefer(_ address: String) {
        guard let index = addresses.firstIndex(of: address), index != 0 else { return }
        addresses.remove(at: index)
        addresses.insert(address, at: 0)
    }
}

/// Runs the pairing exchange described in protocol/README.md.
public struct PairingClient {
    public let identity: DeviceIdentity
    public let secIdentity: SecIdentity
    public let deviceName: String
    public let platform: DevicePlatform

    public init(identity: DeviceIdentity, secIdentity: SecIdentity, deviceName: String, platform: DevicePlatform) {
        self.identity = identity
        self.secIdentity = secIdentity
        self.deviceName = deviceName
        self.platform = platform
    }

    /// The code to show while the PC asks its user to confirm.
    public func confirmationCode(for payload: QRPayload) -> String {
        PairingCrypto.confirmationCode(identity.fingerprint, payload.fingerprint.lowercased())
    }

    /// Tries each advertised address until one answers, then pairs. The PC waits for its user to approve,
    /// so the request is allowed up to 90 seconds.
    public func pair(with payload: QRPayload) async throws -> PairedPC {
        guard !payload.isExpired else { throw PairingError.expired }
        guard let secret = payload.secretBytes else { throw PairingError.notAPairingLink }

        let phoneFingerprint = identity.fingerprint
        let pcFingerprint = payload.fingerprint.lowercased()
        let request = PairRequest(deviceId: identity.deviceId, name: deviceName, platform: platform,
                                  proof: PairingCrypto.clientProof(secret: secret, phoneFingerprint: phoneFingerprint, pcFingerprint: pcFingerprint))

        for address in payload.addresses {
            let client = PinnedClient(host: address, port: payload.port, fingerprint: pcFingerprint, identity: secIdentity, timeout: 90)
            defer { client.invalidate() }

            // Quick reachability check so an unreachable address does not eat the 90-second budget.
            do {
                let (_, info) = try await client.get("/v1/info", timeout: 3)
                guard info.statusCode == 200 else { continue }
            } catch {
                continue
            }

            let (data, response) = try await client.postJSON("/v1/pair", request, timeout: 90)
            guard response.statusCode == 200 else {
                let code = (try? JSONSerialization.jsonObject(with: data) as? [String: Any])?["error"] as? String ?? "http_\(response.statusCode)"
                throw PairingError.rejected(status: response.statusCode, code: code)
            }
            let answer = try ProtocolJSON.decoder().decode(PairResponse.self, from: data)
            let expected = PairingCrypto.serverProof(secret: secret, phoneFingerprint: phoneFingerprint, pcFingerprint: pcFingerprint)
            guard PairingCrypto.proofsMatch(expected, answer.proof) else { throw PairingError.serverProofMismatch }
            guard answer.confirm == confirmationCode(for: payload) else { throw PairingError.codeMismatch }

            var paired = PairedPC(deviceId: answer.deviceId, name: answer.name, fingerprint: pcFingerprint,
                                  addresses: payload.addresses, port: payload.port)
            paired.prefer(address)
            return paired
        }
        throw PairingError.unreachable
    }
}

extension PairingError: CustomStringConvertible {
    public var description: String {
        switch self {
        case .notAPairingLink: return "That isn't a Bridge pairing code."
        case .unsupportedVersion(let v): return "This pairing code is from a newer Bridge (version \(v)). Update the app."
        case .expired: return "This pairing code expired. Click New code on your PC."
        case .serverProofMismatch: return "The PC's answer didn't check out, so pairing stopped. Try a new code."
        case .codeMismatch: return "The confirmation codes didn't match, so pairing stopped."
        case .rejected(_, let code) where code == "pairing_declined": return "Pairing was declined on the PC."
        case .rejected(_, let code) where code == "pairing_closed": return "This code was already used or expired. Click New code on your PC."
        case .rejected(let status, let code): return "The PC refused pairing (\(status) \(code))."
        case .unreachable:
            return "Couldn't reach your PC. Make sure both are on the same Wi-Fi (or the phone is on the PC's hotspot) and Bridge is allowed through the Windows firewall."
        }
    }
}
