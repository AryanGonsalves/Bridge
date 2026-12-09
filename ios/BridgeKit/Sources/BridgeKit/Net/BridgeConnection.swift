import Foundation
import Security

/// Events a connection reports to the app.
public enum BridgeEvent: Sendable {
    case connected(pcName: String)
    case disconnected(reason: String)
    /// Clipboard item from the PC, already checksum-verified. `imageData` is set for image clips.
    case clipboard(ClipPushBody, imageData: Data?)
    case openURL(UrlOpenBody)
    case fileOffer(offerId: String, FileOfferBody)
    case error(String)
}

/// One control channel to a paired PC: `wss://<pc>/v1/ws`, pinned TLS, client certificate.
/// Not thread-confined: all mutable state is guarded by an actor.
public final class BridgeConnection: @unchecked Sendable {
    public let pc: PairedPC
    public private(set) var address: String
    public var onEvent: (@Sendable (BridgeEvent) -> Void)?

    private let identity: DeviceIdentity
    private let secIdentity: SecIdentity
    private let hello: HelloBody
    private var client: PinnedClient?
    private var socket: URLSessionWebSocketTask?
    private let waiters = AckWaiters()

    public init(pc: PairedPC, identity: DeviceIdentity, secIdentity: SecIdentity, hello: HelloBody) {
        self.pc = pc
        self.address = pc.addresses.first ?? ""
        self.identity = identity
        self.secIdentity = secIdentity
        self.hello = hello
    }

    // MARK: - Lifecycle

    /// Connects to the first address that answers and exchanges hello. Returns the address that worked.
    @discardableResult
    public func connect(timeout: TimeInterval = 4) async throws -> String {
        disconnect(reason: "reconnecting")
        var lastError: Error = PairingError.unreachable
        for candidate in pc.addresses {
            let client = PinnedClient(host: candidate, port: pc.port, fingerprint: pc.fingerprint, identity: secIdentity, timeout: timeout)
            let wsURL = URL(string: client.baseURL.absoluteString.replacingOccurrences(of: "https://", with: "wss://") + "/v1/ws")!
            let task = client.session.webSocketTask(with: wsURL)
            task.maximumMessageSize = 16 * 1024 * 1024
            task.resume()
            do {
                try await send(Envelope(type: MessageType.hello, from: identity.deviceId, body: hello), on: task)
                let reply = try await receive(on: task, timeout: timeout)
                guard reply.type == MessageType.hello else { throw ProtocolError.missingField("hello") }
                let pcHello = try reply.decodeBody(HelloBody.self)
                self.client = client
                self.socket = task
                self.address = candidate
                onEvent?(.connected(pcName: pcHello.name))
                Task { await self.readLoop(task) }
                return candidate
            } catch {
                lastError = error
                task.cancel(with: .goingAway, reason: nil)
                client.invalidate()
            }
        }
        throw lastError
    }

    public var isConnected: Bool { socket?.state == .running }

    public func disconnect(reason: String = "closed") {
        guard let socket else { return }
        socket.cancel(with: .normalClosure, reason: nil)
        client?.invalidate()
        self.socket = nil
        self.client = nil
        Task { await waiters.failAll() }
        onEvent?(.disconnected(reason: reason))
    }

    // MARK: - Sending

    /// Sends text or a link and waits for the PC to acknowledge it.
    public func sendClipboardText(_ text: String, timeout: TimeInterval = 5) async throws {
        try await sendClip(ClipFactory.text(text), timeout: timeout)
    }

    /// Sends an image. Large images are uploaded as a blob first, as the protocol requires.
    public func sendClipboardImage(_ data: Data, mime: String, timeout: TimeInterval = 15) async throws {
        var blobRef: String?
        if data.count > ClipLimits.inlineImageBytes {
            guard let client else { throw BridgeConnectionError.notConnected }
            let id = ULID.make()
            let (_, response) = try await client.put("/v1/blob/clip/\(id)", data: data, contentType: mime)
            guard response.statusCode == 200 else { throw BridgeConnectionError.http(response.statusCode) }
            blobRef = "clip/\(id)"
        }
        try await sendClip(try ClipFactory.image(data, mime: mime, blobRef: blobRef), timeout: timeout)
    }

    public func openOnPC(_ url: URL, title: String? = nil) async throws {
        try await sendEnvelope(Envelope(type: MessageType.urlOpen, from: identity.deviceId, body: UrlOpenBody(url: url.absoluteString, title: title)))
    }

    private func sendClip(_ clip: ClipPushBody, timeout: TimeInterval) async throws {
        let envelope = try Envelope(type: MessageType.clipPush, from: identity.deviceId, body: clip)
        await waiters.expect(envelope.id)          // register before sending: a LAN ack can beat us back
        do {
            try await sendEnvelope(envelope)
        } catch {
            await waiters.cancel(envelope.id)
            throw error
        }
        try await waiters.wait(for: envelope.id, timeout: timeout)
    }

    public func sendEnvelope(_ envelope: Envelope) async throws {
        guard let socket else { throw BridgeConnectionError.notConnected }
        try await send(envelope, on: socket)
    }

    // MARK: - Receiving

    private func readLoop(_ task: URLSessionWebSocketTask) async {
        while task === socket {
            do {
                let envelope = try await receive(on: task, timeout: nil)
                await handle(envelope)
            } catch {
                if task === socket { disconnect(reason: error.localizedDescription) }
                return
            }
        }
    }

    private func handle(_ envelope: Envelope) async {
        do {
            switch envelope.type {
            case MessageType.clipAck:
                let ack = try envelope.decodeBody(ClipAckBody.self)
                await waiters.resolve(ack.id)

            case MessageType.clipPush:
                let clip = try envelope.decodeBody(ClipPushBody.self)
                var image: Data?
                if clip.kind == .image {
                    image = try await imageBytes(for: clip)
                }
                guard ClipFactory.verify(clip, imageBytes: image) else {
                    onEvent?(.error("A clipboard item from the PC failed its checksum and was ignored."))
                    return
                }
                onEvent?(.clipboard(clip, imageData: image))
                try await sendEnvelope(Envelope(type: MessageType.clipAck, from: identity.deviceId, body: ClipAckBody(id: envelope.id)))

            case MessageType.urlOpen:
                onEvent?(.openURL(try envelope.decodeBody(UrlOpenBody.self)))

            case MessageType.fileOffer:
                onEvent?(.fileOffer(offerId: envelope.id, try envelope.decodeBody(FileOfferBody.self)))

            case MessageType.ping:
                try await sendEnvelope(Envelope(type: MessageType.pong, from: identity.deviceId))

            case MessageType.error:
                let body = try envelope.decodeBody(ErrorBody.self)
                onEvent?(.error("PC: \(body.message)"))

            default:
                break // unknown types are ignored (protocol rule)
            }
        } catch {
            onEvent?(.error(String(describing: error)))
        }
    }

    private func imageBytes(for clip: ClipPushBody) async throws -> Data {
        if let inline = clip.data, let bytes = Data(base64Encoded: inline) { return bytes }
        guard let blobRef = clip.blobRef, let client else { throw BridgeConnectionError.notConnected }
        let (data, response) = try await client.get("/v1/blob/\(blobRef)")
        guard response.statusCode == 200 else { throw BridgeConnectionError.http(response.statusCode) }
        return data
    }

    /// Downloads a file the PC offered (phone as receiver), then reports the result.
    public func acceptOffer(_ offerId: String, _ offer: FileOfferBody, saveTo directory: URL) async throws -> [URL] {
        guard let client else { throw BridgeConnectionError.notConnected }
        try await sendEnvelope(Envelope(type: MessageType.fileAccept, from: identity.deviceId, body: FileAcceptBody(offerId: offerId)))
        var saved: [URL] = []
        var results: [FileResult] = []
        for (index, meta) in offer.files.enumerated() {
            let (data, response) = try await client.get("/v1/blob/out/\(offerId)/\(index)")
            let ok = response.statusCode == 200 && ClipFactory.sha256Hex(data) == meta.sha256.lowercased()
            if ok {
                let target = uniqueURL(in: directory, name: (meta.name as NSString).lastPathComponent)
                try data.write(to: target, options: .atomic)
                saved.append(target)
            }
            results.append(FileResult(name: meta.name, ok: ok, error: ok ? nil : "download_or_checksum"))
        }
        try await sendEnvelope(Envelope(type: MessageType.fileDone, from: identity.deviceId, body: FileDoneBody(offerId: offerId, results: results)))
        return saved
    }

    // MARK: - Helpers

    private func send(_ envelope: Envelope, on task: URLSessionWebSocketTask) async throws {
        try await task.send(.string(try envelope.serialized()))
    }

    private func receive(on task: URLSessionWebSocketTask, timeout: TimeInterval?) async throws -> Envelope {
        // A timeout cancels the socket, which makes the pending receive throw.
        let timer: Task<Void, Never>? = timeout.map { seconds in
            Task {
                try? await Task.sleep(nanoseconds: UInt64(seconds * 1_000_000_000))
                if !Task.isCancelled { task.cancel(with: .goingAway, reason: nil) }
            }
        }
        defer { timer?.cancel() }
        let message = try await task.receive()
        switch message {
        case .string(let text): return try Envelope.parse(text)
        case .data(let data): return try Envelope.parse(String(decoding: data, as: UTF8.self))
        @unknown default: throw ProtocolError.invalidJSON
        }
    }

    private func uniqueURL(in directory: URL, name: String) -> URL {
        let safe = name.isEmpty ? "file" : name
        var candidate = directory.appendingPathComponent(safe)
        let stem = (safe as NSString).deletingPathExtension
        let ext = (safe as NSString).pathExtension
        var counter = 1
        while FileManager.default.fileExists(atPath: candidate.path) {
            candidate = directory.appendingPathComponent(ext.isEmpty ? "\(stem) (\(counter))" : "\(stem) (\(counter)).\(ext)")
            counter += 1
        }
        return candidate
    }
}

public enum BridgeConnectionError: Error, Equatable, CustomStringConvertible {
    case notConnected
    case timedOut
    case http(Int)

    public var description: String {
        switch self {
        case .notConnected: return "Not connected to your PC."
        case .timedOut: return "Your PC didn't answer in time."
        case .http(let status): return "Your PC answered with an error (\(status))."
        }
    }
}

/// Tracks clip.push messages waiting for their clip.ack. An ack that arrives before `wait` is remembered.
actor AckWaiters {
    private enum Slot {
        case expecting
        case acked
        case waiting(CheckedContinuation<Void, Error>)
    }

    private var slots: [String: Slot] = [:]

    func expect(_ id: String) {
        slots[id] = .expecting
    }

    func wait(for id: String, timeout: TimeInterval) async throws {
        if case .acked = slots[id] {
            slots[id] = nil
            return
        }
        let timer = Task {
            try? await Task.sleep(nanoseconds: UInt64(timeout * 1_000_000_000))
            if !Task.isCancelled { self.fail(id, BridgeConnectionError.timedOut) }
        }
        defer { timer.cancel() }
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            if case .acked = slots[id] {
                slots[id] = nil
                continuation.resume()
            } else {
                slots[id] = .waiting(continuation)
            }
        }
    }

    func resolve(_ id: String) {
        switch slots[id] {
        case .waiting(let continuation):
            slots[id] = nil
            continuation.resume()
        case .expecting:
            slots[id] = .acked
        default:
            break // an ack we never asked for, or a duplicate
        }
    }

    func cancel(_ id: String) {
        fail(id, CancellationError())
    }

    func fail(_ id: String, _ error: Error) {
        if case .waiting(let continuation) = slots[id] { continuation.resume(throwing: error) }
        slots[id] = nil
    }

    func failAll() {
        for case .waiting(let continuation) in slots.values {
            continuation.resume(throwing: BridgeConnectionError.notConnected)
        }
        slots.removeAll()
    }
}
