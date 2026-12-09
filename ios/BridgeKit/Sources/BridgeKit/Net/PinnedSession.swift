import CryptoKit
import Foundation
import Security

/// URLSession delegate that trusts exactly one server key (the fingerprint from pairing) and answers client
/// certificate challenges with the phone's identity. Used for HTTPS requests and the WebSocket alike.
public final class PinnedSessionDelegate: NSObject, URLSessionDelegate, URLSessionTaskDelegate {
    public let expectedFingerprint: String
    private let clientIdentity: SecIdentity

    public init(expectedFingerprint: String, clientIdentity: SecIdentity) {
        self.expectedFingerprint = expectedFingerprint.lowercased()
        self.clientIdentity = clientIdentity
    }

    public func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge,
                           completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        handle(challenge, completionHandler)
    }

    public func urlSession(_ session: URLSession, task: URLSessionTask, didReceive challenge: URLAuthenticationChallenge,
                           completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        handle(challenge, completionHandler)
    }

    private func handle(_ challenge: URLAuthenticationChallenge,
                        _ completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        switch challenge.protectionSpace.authenticationMethod {
        case NSURLAuthenticationMethodServerTrust:
            guard let trust = challenge.protectionSpace.serverTrust,
                  let fingerprint = PinnedSessionDelegate.leafFingerprint(trust),
                  fingerprint == expectedFingerprint else {
                completionHandler(.cancelAuthenticationChallenge, nil)
                return
            }
            // The PC's certificate is self-signed; the pinned key is the trust decision.
            completionHandler(.useCredential, URLCredential(trust: trust))

        case NSURLAuthenticationMethodClientCertificate:
            completionHandler(.useCredential, URLCredential(identity: clientIdentity, certificates: nil, persistence: .forSession))

        default:
            completionHandler(.performDefaultHandling, nil)
        }
    }

    /// SHA-256 of the leaf certificate's SubjectPublicKeyInfo, lowercase hex (same as the PC's fingerprint).
    static func leafFingerprint(_ trust: SecTrust) -> String? {
        guard let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate], let leaf = chain.first,
              let key = SecCertificateCopyKey(leaf),
              let x963 = SecKeyCopyExternalRepresentation(key, nil) as Data?,
              let publicKey = try? P256.Signing.PublicKey(x963Representation: x963) else {
            return nil
        }
        return Fingerprint.of(subjectPublicKeyInfo: publicKey.derRepresentation)
    }
}

/// A URLSession bound to one PC, plus small JSON helpers.
public final class PinnedClient {
    public let session: URLSession
    public let baseURL: URL
    private let delegate: PinnedSessionDelegate

    public init(host: String, port: Int, fingerprint: String, identity: SecIdentity, timeout: TimeInterval = 15) {
        delegate = PinnedSessionDelegate(expectedFingerprint: fingerprint, clientIdentity: identity)
        let configuration = URLSessionConfiguration.ephemeral
        configuration.timeoutIntervalForRequest = timeout
        configuration.waitsForConnectivity = false
        session = URLSession(configuration: configuration, delegate: delegate, delegateQueue: nil)
        let bracketed = host.contains(":") ? "[\(host)]" : host
        baseURL = URL(string: "https://\(bracketed):\(port)")!
    }

    public func url(_ path: String) -> URL { URL(string: path, relativeTo: baseURL)!.absoluteURL }

    public func get(_ path: String, timeout: TimeInterval? = nil) async throws -> (Data, HTTPURLResponse) {
        var request = URLRequest(url: url(path))
        if let timeout { request.timeoutInterval = timeout }
        return try await send(request)
    }

    public func postJSON<Body: Encodable>(_ path: String, _ body: Body, timeout: TimeInterval? = nil) async throws -> (Data, HTTPURLResponse) {
        var request = URLRequest(url: url(path))
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = try ProtocolJSON.encoder().encode(body)
        if let timeout { request.timeoutInterval = timeout }
        return try await send(request)
    }

    public func put(_ path: String, data: Data, contentType: String, headers: [String: String] = [:]) async throws -> (Data, HTTPURLResponse) {
        var request = URLRequest(url: url(path))
        request.httpMethod = "PUT"
        request.setValue(contentType, forHTTPHeaderField: "Content-Type")
        for (name, value) in headers { request.setValue(value, forHTTPHeaderField: name) }
        request.httpBody = data
        return try await send(request)
    }

    private func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        let (data, response) = try await session.data(for: request)
        guard let http = response as? HTTPURLResponse else { throw URLError(.badServerResponse) }
        return (data, http)
    }

    public func invalidate() { session.invalidateAndCancel() }
}
