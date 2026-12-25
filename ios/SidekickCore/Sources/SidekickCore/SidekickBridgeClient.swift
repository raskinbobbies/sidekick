import Foundation
import Network

public enum SidekickBridgeError: Error, LocalizedError, Sendable {
    case invalidEndpoint
    case pairingFailed(String)
    case notConnected
    case revoked
    case timeout
    case rpcFailed(String)

    public var errorDescription: String? {
        switch self {
        case .invalidEndpoint: return "Invalid Bridge host or port."
        case .pairingFailed(let msg): return "Pairing failed: \(msg)"
        case .notConnected: return "Not connected to Windows Sidekick Bridge."
        case .revoked: return "This iPhone was revoked in Windows Sidekick."
        case .timeout: return "Windows Sidekick Bridge request timed out."
        case .rpcFailed(let msg): return msg
        }
    }
}

private final class OnceContinuation<T: Sendable>: @unchecked Sendable {
    private let lock = NSLock()
    private var continuation: CheckedContinuation<T, Error>?
    private let onFinish: (@Sendable () -> Void)?

    init(_ continuation: CheckedContinuation<T, Error>, onFinish: (@Sendable () -> Void)? = nil) {
        self.continuation = continuation
        self.onFinish = onFinish
    }

    func finish(_ result: Result<T, Error>) {
        lock.lock()
        let cont = continuation
        continuation = nil
        lock.unlock()
        guard let cont else { return }
        onFinish?()
        cont.resume(with: result)
    }
}

private final class OnceValueContinuation<T: Sendable>: @unchecked Sendable {
    private let lock = NSLock()
    private var continuation: CheckedContinuation<T, Never>?
    private let onFinish: (@Sendable () -> Void)?

    init(_ continuation: CheckedContinuation<T, Never>, onFinish: (@Sendable () -> Void)? = nil) {
        self.continuation = continuation
        self.onFinish = onFinish
    }

    func finish(_ value: T) {
        lock.lock()
        let cont = continuation
        continuation = nil
        lock.unlock()
        guard let cont else { return }
        onFinish?()
        cont.resume(returning: value)
    }
}

private final class MutableDataBox: @unchecked Sendable {
    private let lock = NSLock()
    private var data = Data()

    func append(_ chunk: Data) {
        lock.lock()
        data.append(chunk)
        lock.unlock()
    }

    func snapshot() -> Data {
        lock.lock()
        defer { lock.unlock() }
        return data
    }
}

/// Network.framework leaf-DER pinned client for Windows Sidekick LAN Bridge.
/// Handles one-time QR pairing (`POST /pair`), Bearer-authenticated WSS RPCs,
/// revocation push handling, and Bonjour `_sidekick._tcp` DHCP IP re-resolution.
public actor SidekickBridgeClient {
    private var connection: NWConnection?
    private let queue = DispatchQueue(label: "sidekick.bridge.client")
    private var pending: [String: CheckedContinuation<Data, Error>] = [:]
    private var revokedHandler: (@Sendable () -> Void)?

    public init() {}

    public func setRevokedHandler(_ handler: (@Sendable () -> Void)?) {
        revokedHandler = handler
    }

    /// Exchanges a scanned QR pairing payload over leaf-DER pinned TLS (`POST /pair`).
    public static func pair(
        payload: SidekickPairingPayload,
        deviceName: String
    ) async throws -> PairedBridgeConfig {
        guard let nwPort = NWEndpoint.Port(rawValue: payload.port) else {
            throw SidekickBridgeError.invalidEndpoint
        }
        let params = SidekickCertificatePinning.makePinnedTLSParameters(
            expectedLeafDerSha256Hex: payload.certLeafDerSha256Hex
        )
        let conn = NWConnection(host: NWEndpoint.Host(payload.host), port: nwPort, using: params)
        let q = DispatchQueue(label: "sidekick.bridge.pair")

        let bodyObj: [String: String] = ["code": payload.pairingCode, "deviceName": deviceName]
        let bodyData = try JSONSerialization.data(withJSONObject: bodyObj)
        let requestHead =
            "POST /pair HTTP/1.1\r\n" +
            "Host: \(payload.host):\(payload.port)\r\n" +
            "Content-Type: application/json\r\n" +
            "Content-Length: \(bodyData.count)\r\n" +
            "Connection: close\r\n\r\n"
        var reqBuf = Data(requestHead.utf8)
        reqBuf.append(bodyData)
        let rawReq = reqBuf

        let rawResponse: Data = try await withCheckedThrowingContinuation { cont in
            let once = OnceContinuation(cont, onFinish: { conn.cancel() })
            let acc = MutableDataBox()

            @Sendable func readMore() {
                conn.receive(minimumIncompleteLength: 1, maximumLength: 8192) { data, _, isComplete, recvErr in
                    if let data { acc.append(data) }
                    if let recvErr {
                        once.finish(.failure(recvErr))
                    } else if isComplete {
                        once.finish(.success(acc.snapshot()))
                    } else {
                        readMore()
                    }
                }
            }

            conn.stateUpdateHandler = { state in
                switch state {
                case .ready:
                    conn.send(content: rawReq, completion: .contentProcessed { sendErr in
                        if let sendErr {
                            once.finish(.failure(sendErr))
                            return
                        }
                        readMore()
                    })
                case .failed(let err):
                    once.finish(.failure(err))
                case .waiting(let err):
                    once.finish(.failure(err))
                default:
                    break
                }
            }
            conn.start(queue: q)
        }

        guard let splitRange = rawResponse.range(of: Data("\r\n\r\n".utf8)) else {
            throw SidekickBridgeError.pairingFailed("Malformed HTTP response.")
        }
        let jsonBody = rawResponse[splitRange.upperBound...]
        struct PairReply: Decodable {
            let ok: Bool
            let deviceId: String?
            let token: String?
            let bridgeId: String?
            let error: String?
        }
        let reply = try JSONDecoder().decode(PairReply.self, from: jsonBody)
        guard reply.ok, let deviceId = reply.deviceId, let token = reply.token else {
            throw SidekickBridgeError.pairingFailed(reply.error ?? "rejected")
        }

        return PairedBridgeConfig(
            bridgeId: reply.bridgeId ?? payload.bridgeId,
            host: payload.host,
            port: payload.port,
            certLeafDerSha256Hex: payload.certLeafDerSha256Hex,
            deviceId: deviceId,
            token: token
        )
    }

    public struct RealtimeSessionGrant: Codable, Equatable, Sendable {
        public let clientSecret: String
        public let expiresAt: TimeInterval
        public let model: String
        public let voice: String
        public let wsUrl: String

        public init(clientSecret: String, expiresAt: TimeInterval, model: String, voice: String, wsUrl: String) {
            self.clientSecret = clientSecret
            self.expiresAt = expiresAt
            self.model = model
            self.voice = voice
            self.wsUrl = wsUrl
        }
    }

    /// Requests a short-lived (60 s) OpenAI Realtime ephemeral client secret from the paired
    /// Windows Sidekick Bridge (`POST /realtime/session` over leaf-DER pinned TLS).
    public static func mintRealtimeSession(config: PairedBridgeConfig) async throws -> RealtimeSessionGrant {
        guard let nwPort = NWEndpoint.Port(rawValue: config.port) else {
            throw SidekickBridgeError.invalidEndpoint
        }
        let params = SidekickCertificatePinning.makePinnedTLSParameters(
            expectedLeafDerSha256Hex: config.certLeafDerSha256Hex
        )
        let conn = NWConnection(host: NWEndpoint.Host(config.host), port: nwPort, using: params)
        let q = DispatchQueue(label: "sidekick.bridge.mint")

        let requestHead =
            "POST /realtime/session HTTP/1.1\r\n" +
            "Host: \(config.host):\(config.port)\r\n" +
            "Authorization: Bearer \(config.token)\r\n" +
            "Content-Length: 0\r\n" +
            "Connection: close\r\n\r\n"
        let rawReq = Data(requestHead.utf8)

        let rawResponse: Data = try await withCheckedThrowingContinuation { cont in
            let once = OnceContinuation(cont, onFinish: { conn.cancel() })
            let acc = MutableDataBox()

            @Sendable func readMore() {
                conn.receive(minimumIncompleteLength: 1, maximumLength: 8192) { data, _, isComplete, recvErr in
                    if let data { acc.append(data) }
                    if let recvErr {
                        once.finish(.failure(recvErr))
                    } else if isComplete {
                        once.finish(.success(acc.snapshot()))
                    } else {
                        readMore()
                    }
                }
            }

            conn.stateUpdateHandler = { state in
                switch state {
                case .ready:
                    conn.send(content: rawReq, completion: .contentProcessed { sendErr in
                        if let sendErr {
                            once.finish(.failure(sendErr))
                            return
                        }
                        readMore()
                    })
                case .failed(let err):
                    once.finish(.failure(err))
                case .waiting(let err):
                    once.finish(.failure(err))
                default:
                    break
                }
            }
            conn.start(queue: q)
        }

        guard let splitRange = rawResponse.range(of: Data("\r\n\r\n".utf8)) else {
            throw SidekickBridgeError.rpcFailed("Malformed response from Bridge /realtime/session.")
        }
        let jsonBody = rawResponse[splitRange.upperBound...]
        struct MintReply: Decodable {
            let ok: Bool
            let clientSecret: String?
            let expiresAt: TimeInterval?
            let model: String?
            let voice: String?
            let wsUrl: String?
            let error: String?
        }
        let reply = try JSONDecoder().decode(MintReply.self, from: jsonBody)
        guard reply.ok,
              let secret = reply.clientSecret,
              let model = reply.model,
              let wsUrl = reply.wsUrl
        else {
            throw SidekickBridgeError.rpcFailed(reply.error ?? "mint_failed")
        }
        return RealtimeSessionGrant(
            clientSecret: secret,
            expiresAt: reply.expiresAt ?? (Date().timeIntervalSince1970 + 60),
            model: model,
            voice: reply.voice ?? "alloy",
            wsUrl: wsUrl
        )
    }

    /// Connects a persistent leaf-DER pinned WebSocket authenticated via `Authorization: Bearer`.
    public func connect(config: PairedBridgeConfig) async throws {
        disconnect()
        guard let url = URL(string: "wss://\(config.host):\(config.port)/ws") else {
            throw SidekickBridgeError.invalidEndpoint
        }
        let params = SidekickCertificatePinning.makePinnedTLSParameters(
            expectedLeafDerSha256Hex: config.certLeafDerSha256Hex
        )
        let wsOptions = NWProtocolWebSocket.Options()
        wsOptions.autoReplyPing = true
        wsOptions.setAdditionalHeaders([("Authorization", "Bearer \(config.token)")])
        params.defaultProtocolStack.applicationProtocols.insert(wsOptions, at: 0)

        let conn = NWConnection(to: .url(url), using: params)
        self.connection = conn

        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
            let once = OnceContinuation(cont)
            conn.stateUpdateHandler = { [weak self] state in
                switch state {
                case .ready:
                    once.finish(.success(()))
                    Task { await self?.startReceiveLoop(conn: conn) }
                case .failed(let err):
                    once.finish(.failure(err))
                    Task { await self?.failAllPending(err) }
                case .waiting(let err):
                    once.finish(.failure(err))
                case .cancelled:
                    once.finish(.failure(SidekickBridgeError.notConnected))
                default:
                    break
                }
            }
            conn.start(queue: queue)
        }
    }

    public func disconnect() {
        connection?.cancel()
        connection = nil
        failAllPending(SidekickBridgeError.notConnected)
    }

    public func listThreads(filter: String? = nil, attentionOnly: Bool = false) async throws -> [SidekickThread] {
        var args: [String: Any] = ["attentionOnly": attentionOnly]
        if let filter, !filter.isEmpty { args["filter"] = filter }
        let data = try await sendRpc(action: "list_threads", args: args)
        struct ListReply: Decodable {
            let ok: Bool
            let threads: [SidekickThread]?
            let error: String?
        }
        let reply = try JSONDecoder().decode(ListReply.self, from: data)
        guard reply.ok else { throw SidekickBridgeError.rpcFailed(reply.error ?? "list_failed") }
        return reply.threads ?? []
    }

    public func readThread(
        handle: String,
        consumerMode: String = "ui",
        maxMessages: Int = 3,
        maxChars: Int = 1200
    ) async throws -> SidekickThreadDetail {
        let data = try await sendRpc(
            action: "read_thread",
            args: [
                "handle": handle,
                "consumerMode": consumerMode,
                "maxMessages": maxMessages,
                "maxChars": maxChars,
            ]
        )
        struct ReadReply: Decodable {
            let ok: Bool
            let handle: String?
            let title: String?
            let project: String?
            let status: String?
            let waitingForInput: Bool?
            let pendingRequestCount: Int?
            let latestRunId: String?
            let messages: [SidekickThreadMessage]?
            let error: String?
        }
        let reply = try JSONDecoder().decode(ReadReply.self, from: data)
        guard reply.ok, let h = reply.handle, let title = reply.title else {
            throw SidekickBridgeError.rpcFailed(reply.error ?? "read_failed")
        }
        return SidekickThreadDetail(
            handle: h,
            title: title,
            project: reply.project ?? "",
            status: reply.status ?? "",
            waitingForInput: reply.waitingForInput ?? false,
            pendingRequestCount: reply.pendingRequestCount ?? 0,
            latestRunId: reply.latestRunId,
            messages: reply.messages ?? []
        )
    }

    public func switchDesktopThread(handle: String) async throws -> SwitchThreadResponse {
        let data = try await sendRpc(action: "switch_desktop_thread", args: ["handle": handle])
        return try JSONDecoder().decode(SwitchThreadResponse.self, from: data)
    }

    public func setQuietMode(minutes: Int) async throws {
        let clamped = max(0, min(60, minutes))
        _ = try await sendRpc(action: "set_quiet_mode", args: ["minutes": clamped])
    }

    public struct DiscoveredHost: Equatable, Sendable {
        public let host: String
        public let port: UInt16
    }

    /// Re-resolves a paired Bridge's IPv4 via Bonjour (`_sidekick._tcp`) after a DHCP change,
    /// without altering the pinned leaf-DER certificate fingerprint.
    public static func discoverBridgeHost(bridgeId: String, timeoutSeconds: TimeInterval = 4.0) async -> DiscoveredHost? {
        await withCheckedContinuation { cont in
            let browser = NWBrowser(for: .bonjourWithTXTRecord(type: "_sidekick._tcp", domain: "local."), using: .tcp)
            let q = DispatchQueue(label: "sidekick.bridge.bonjour")
            let once = OnceValueContinuation<DiscoveredHost?>(cont, onFinish: { browser.cancel() })

            browser.browseResultsChangedHandler = { results, _ in
                for result in results {
                    if case .bonjour(let txt) = result.metadata,
                       txt.dictionary["id"] == bridgeId,
                       let portStr = txt.dictionary["port"],
                       let port = UInt16(portStr),
                       case .service(let name, let type, let domain, _) = result.endpoint {
                        let resolver = NWConnection(to: .service(name: name, type: type, domain: domain, interface: nil), using: .tcp)
                        resolver.stateUpdateHandler = { state in
                            if case .ready = state,
                               let path = resolver.currentPath,
                               case .hostPort(let host, _) = path.remoteEndpoint {
                                resolver.cancel()
                                let hostStr = "\(host)".split(separator: "%").first.map(String.init) ?? "\(host)"
                                once.finish(DiscoveredHost(host: hostStr, port: port))
                            } else if case .failed = state {
                                resolver.cancel()
                            }
                        }
                        resolver.start(queue: q)
                    }
                }
            }
            browser.start(queue: q)
            q.asyncAfter(deadline: .now() + timeoutSeconds) {
                once.finish(nil)
            }
        }
    }

    private func sendRpc(action: String, args: [String: Any]) async throws -> Data {
        guard let conn = connection else { throw SidekickBridgeError.notConnected }
        let id = UUID().uuidString
        let payload: [String: Any] = ["id": id, "action": action, "args": args]
        let raw = try JSONSerialization.data(withJSONObject: payload)
        let metadata = NWProtocolWebSocket.Metadata(opcode: .text)
        let context = NWConnection.ContentContext(identifier: "rpc", metadata: [metadata])

        return try await withCheckedThrowingContinuation { cont in
            pending[id] = cont
            conn.send(content: raw, contentContext: context, isComplete: true, completion: .contentProcessed { [weak self] err in
                if let err {
                    Task { await self?.failPending(id: id, error: err) }
                }
            })
        }
    }

    private func startReceiveLoop(conn: NWConnection) {
        conn.receiveMessage { [weak self] data, _, _, err in
            guard let self else { return }
            if let err {
                Task { await self.failAllPending(err) }
                return
            }
            if let data, !data.isEmpty {
                Task { await self.handleIncoming(data: data) }
            }
            if conn.state == .ready {
                Task { await self.startReceiveLoop(conn: conn) }
            }
        }
    }

    private func handleIncoming(data: Data) {
        struct Envelope: Decodable {
            let id: String?
            let type: String?
        }
        guard let env = try? JSONDecoder().decode(Envelope.self, from: data) else { return }
        if env.type == "bridge.revoked" {
            disconnect()
            revokedHandler?()
            return
        }
        if let id = env.id, let cont = pending.removeValue(forKey: id) {
            cont.resume(returning: data)
        }
    }

    private func failPending(id: String, error: Error) {
        if let cont = pending.removeValue(forKey: id) {
            cont.resume(throwing: error)
        }
    }

    private func failAllPending(_ error: Error) {
        let all = pending
        pending.removeAll()
        for (_, cont) in all {
            cont.resume(throwing: error)
        }
    }
}
