import Foundation
import Network

private final class OnceVoidContinuation: @unchecked Sendable {
    private let lock = NSLock()
    private var continuation: CheckedContinuation<Void, Error>?

    init(_ continuation: CheckedContinuation<Void, Error>) {
        self.continuation = continuation
    }

    func finish(_ result: Result<Void, Error>) {
        lock.lock()
        let cont = continuation
        continuation = nil
        lock.unlock()
        cont?.resume(with: result)
    }
}

/// Native Swift Network.framework client for the JK M5 Local MLX Voice Server.
/// Uses leaf-DER SHA-256 certificate pinning + `Authorization: Bearer` over WSS,
/// streams 16 kHz mono PCM16 outbound, and decodes `[8-byte LE turnId][24 kHz PCM16]` inbound.
public final class LocalM5VoiceEngine: SidekickVoiceEngine, @unchecked Sendable {
    public let engineKind: VoiceEngineKind = .localM5
    public let events: AsyncStream<VoiceEngineEvent>

    private let continuation: AsyncStream<VoiceEngineEvent>.Continuation
    private let queue = DispatchQueue(label: "sidekick.voice.localm5")
    private let lock = NSLock()
    private var connection: NWConnection?
    private var activeSampleRate: Int = 24000

    public init() {
        var captured: AsyncStream<VoiceEngineEvent>.Continuation!
        self.events = AsyncStream<VoiceEngineEvent> { cont in
            captured = cont
        }
        self.continuation = captured
    }

    public func connect(config: PairedBridgeConfig, listeningMode: VoiceListeningMode) async throws {
        await disconnect()
        emit(.stateChanged(.connecting))

        guard let url = URL(string: "wss://\(config.host):\(config.port)/ws") else {
            emit(.stateChanged(.failed("Invalid voice server URL.")))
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
        setConnection(conn)

        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
            let once = OnceVoidContinuation(cont)
            conn.stateUpdateHandler = { [weak self] state in
                guard let self else { return }
                switch state {
                case .ready:
                    once.finish(.success(()))
                    self.startReceiveLoop(conn: conn)
                case .failed(let err):
                    once.finish(.failure(err))
                    self.emit(.stateChanged(.failed(err.localizedDescription)))
                case .waiting(let err):
                    once.finish(.failure(err))
                    self.emit(.stateChanged(.failed(err.localizedDescription)))
                case .cancelled:
                    once.finish(.failure(SidekickBridgeError.notConnected))
                    self.emit(.stateChanged(.disconnected))
                default:
                    break
                }
            }
            conn.start(queue: queue)
        }

        try await setListeningMode(listeningMode)
    }

    public func disconnect() async {
        let old = clearConnection()
        old?.cancel()
        emit(.stateChanged(.disconnected))
    }

    public func setListeningMode(_ mode: VoiceListeningMode) async throws {
        try await sendControlJSON([
            "type": "session.config",
            "listeningMode": mode.rawValue,
        ])
    }

    public func sendAudioPCM16(_ pcm16: Data) async {
        guard !pcm16.isEmpty, let conn = getConnection() else { return }
        let meta = NWProtocolWebSocket.Metadata(opcode: .binary)
        let context = NWConnection.ContentContext(identifier: "audio", metadata: [meta])
        conn.send(content: pcm16, contentContext: context, isComplete: true, completion: .contentProcessed { _ in })
    }

    public func commitManualTurn() async throws {
        try await sendControlJSON(["type": "audio.commit"])
    }

    public func sendTextTurn(_ text: String) async throws {
        try await sendControlJSON(["type": "text.input", "text": text])
    }

    public func interrupt() async {
        try? await sendControlJSON(["type": "client.interrupt"])
    }

    public func injectSystemNotice(_ summary: String) async throws {
        try await sendControlJSON(["type": "system.notice", "summary": summary])
    }

    public func submitToolResult(callId: String, jsonPayload: String) async throws {
        try await sendControlJSON([
            "type": "tool.result",
            "callId": callId,
            "payload": jsonPayload,
        ])
    }

    private func sendControlJSON(_ object: [String: Any]) async throws {
        guard let conn = getConnection() else { throw SidekickBridgeError.notConnected }
        let data = try JSONSerialization.data(withJSONObject: object)
        let meta = NWProtocolWebSocket.Metadata(opcode: .text)
        let context = NWConnection.ContentContext(identifier: "ctrl", metadata: [meta])
        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
            conn.send(content: data, contentContext: context, isComplete: true, completion: .contentProcessed { err in
                if let err {
                    cont.resume(throwing: err)
                } else {
                    cont.resume(returning: ())
                }
            })
        }
    }

    private func startReceiveLoop(conn: NWConnection) {
        conn.receiveMessage { [weak self] data, context, _, err in
            guard let self else { return }
            if let err {
                self.emit(.error(err.localizedDescription))
                return
            }
            if let data, !data.isEmpty {
                let wsMeta = context?.protocolMetadata(definition: NWProtocolWebSocket.definition) as? NWProtocolWebSocket.Metadata
                if wsMeta?.opcode == .binary {
                    self.handleBinaryAudioFrame(data)
                } else {
                    self.handleTextControlFrame(data)
                }
            }
            if conn.state == .ready {
                self.startReceiveLoop(conn: conn)
            }
        }
    }

    private func handleBinaryAudioFrame(_ data: Data) {
        guard data.count > 8 else { return }
        var turnId: UInt64 = 0
        _ = withUnsafeMutableBytes(of: &turnId) { dst in
            data.prefix(8).copyBytes(to: dst)
        }
        let decodedTurn = UInt64(littleEndian: turnId)
        let pcm16 = Data(data.dropFirst(8))
        let sr = getSampleRate()
        emit(.assistantAudioChunk(turnId: decodedTurn, pcm16: pcm16, sampleRate: sr))
    }

    private func handleTextControlFrame(_ data: Data) {
        guard let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let type = obj["type"] as? String
        else { return }

        let turnId = (obj["turnId"] as? NSNumber)?.uint64Value ?? 0

        switch type {
        case "session.ready":
            let mode = (obj["listeningMode"] as? String).flatMap(VoiceListeningMode.init(rawValue:)) ?? .tapToTalk
            emit(.stateChanged(.ready(mode)))
        case "transcript.user":
            if let text = obj["text"] as? String {
                emit(.userTranscript(turnId: turnId, text: text))
            }
        case "assistant.text":
            if let text = obj["text"] as? String {
                emit(.assistantText(turnId: turnId, text: text))
            }
        case "assistant.audio.start":
            let sr = (obj["sampleRate"] as? Int) ?? 24000
            setSampleRate(sr)
            emit(.stateChanged(.speaking(turnId)))
            emit(.assistantAudioStart(turnId: turnId, sampleRate: sr))
        case "assistant.audio.end":
            emit(.assistantAudioEnd(turnId: turnId))
        case "turn.interrupted":
            emit(.interrupted(newTurnId: turnId))
        case "tool.call":
            guard let callId = obj["callId"] as? String,
                  let name = obj["name"] as? String
            else { return }
            let rawArgs = (obj["args"] as? [String: Any]) ?? [:]
            var stringArgs: [String: String] = [:]
            for (k, v) in rawArgs {
                stringArgs[k] = "\(v)"
            }
            let rawJsonData = (try? JSONSerialization.data(withJSONObject: rawArgs)) ?? Data("{}".utf8)
            let rawJson = String(decoding: rawJsonData, as: UTF8.self)
            emit(.toolCallRequested(VoiceToolCall(
                turnId: turnId,
                callId: callId,
                name: name,
                arguments: stringArgs,
                rawArgumentsJSON: rawJson
            )))
        case "bridge.revoked":
            let old = clearConnection()
            old?.cancel()
            emit(.revoked)
            emit(.stateChanged(.disconnected))
        case "error":
            emit(.error((obj["error"] as? String) ?? "voice_server_error"))
        default:
            break
        }
    }

    private func emit(_ event: VoiceEngineEvent) {
        continuation.yield(event)
    }

    private func getConnection() -> NWConnection? {
        lock.lock()
        defer { lock.unlock() }
        return connection
    }

    private func setConnection(_ conn: NWConnection) {
        lock.lock()
        connection = conn
        lock.unlock()
    }

    private func clearConnection() -> NWConnection? {
        lock.lock()
        defer { lock.unlock() }
        let old = connection
        connection = nil
        return old
    }

    private func getSampleRate() -> Int {
        lock.lock()
        defer { lock.unlock() }
        return activeSampleRate
    }

    private func setSampleRate(_ sr: Int) {
        lock.lock()
        activeSampleRate = sr
        lock.unlock()
    }
}
