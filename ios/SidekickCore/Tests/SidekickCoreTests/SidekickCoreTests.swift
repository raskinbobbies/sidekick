import Foundation
import Network
import Security
import XCTest
@testable import SidekickCore

final class SidekickCoreTests: XCTestCase {
    private struct PinFixture: Decodable {
        let certDerBase64: String
        let expectedSha256Hex: String
    }

    func testCrossPlatformLeafDerSha256MatchesFixture() throws {
        // Locate shared repo fixture tests/Fixtures/leaf-der-pin.json relative to this test file
        let thisFile = URL(fileURLWithPath: #filePath)
        let repoRoot = thisFile
            .deletingLastPathComponent() // SidekickCoreTests
            .deletingLastPathComponent() // Tests
            .deletingLastPathComponent() // SidekickCore
            .deletingLastPathComponent() // ios
            .deletingLastPathComponent() // repo root
        let fixtureURL = repoRoot.appendingPathComponent("tests/Fixtures/leaf-der-pin.json")
        let data = try Data(contentsOf: fixtureURL)
        let fixture = try JSONDecoder().decode(PinFixture.self, from: data)

        let certDer = try XCTUnwrap(Data(base64Encoded: fixture.certDerBase64))
        let cert = try XCTUnwrap(SecCertificateCreateWithData(nil, certDer as CFData))

        let actual = SidekickCertificatePinning.leafDerSha256Hex(for: cert)
        XCTAssertEqual(actual, fixture.expectedSha256Hex)
        XCTAssertTrue(SidekickCertificatePinning.matches(actualHex: actual, expectedHex: fixture.expectedSha256Hex))
        XCTAssertFalse(
            SidekickCertificatePinning.matches(
                actualHex: actual,
                expectedHex: String(repeating: "0", count: 64)
            )
        )
    }

    func testPairingUriValidAndRejectsInvalidCases() throws {
        let future = Date(timeIntervalSince1970: 2_000_000_000)
        let now = Date(timeIntervalSince1970: 1_999_999_900)
        let validPin = String(repeating: "a", count: 64)

        let uri = "sidekick://pair?v=1&id=win-1&host=192.168.1.42&port=43847&cert=\(validPin)&code=secret123&exp=\(Int(future.timeIntervalSince1970))"
        let parsed = try SidekickPairingPayload.parse(urlString: uri, now: now)
        XCTAssertEqual(parsed.bridgeId, "win-1")
        XCTAssertEqual(parsed.host, "192.168.1.42")
        XCTAssertEqual(parsed.port, 43847)
        XCTAssertEqual(parsed.certLeafDerSha256Hex, validPin)

        // Dynamic/ephemeral port >= 49152 must be rejected per spec
        let badPort = "sidekick://pair?v=1&id=win-1&host=192.168.1.42&port=53847&cert=\(validPin)&code=secret123&exp=\(Int(future.timeIntervalSince1970))"
        XCTAssertThrowsError(try SidekickPairingPayload.parse(urlString: badPort, now: now)) { err in
            XCTAssertEqual(err as? SidekickPairingPayload.ParseError, .invalidPort)
        }

        // Expired QR must be rejected
        let expired = "sidekick://pair?v=1&id=win-1&host=192.168.1.42&port=43847&cert=\(validPin)&code=secret123&exp=\(Int(now.timeIntervalSince1970 - 5))"
        XCTAssertThrowsError(try SidekickPairingPayload.parse(urlString: expired, now: now)) { err in
            XCTAssertEqual(err as? SidekickPairingPayload.ParseError, .expired)
        }

        // Voice server role=voice parses cleanly (while omitted role defaults to .bridge)
        XCTAssertEqual(parsed.role, .bridge)
        let voiceUri = "sidekick://pair?v=1&role=voice&id=mac-1&host=192.168.1.20&port=43848&cert=\(validPin)&code=vsecret&exp=\(Int(future.timeIntervalSince1970))"
        let parsedVoice = try SidekickPairingPayload.parse(urlString: voiceUri, now: now)
        XCTAssertEqual(parsedVoice.role, .voice)
        XCTAssertEqual(parsedVoice.port, 43848)
    }

    func testVoiceToolBrokerEnforcesPerTurnQuietGuardAndConsumerMode() async {
        actor FakeExecutor: SidekickBridgeToolExecutor {
            var lastConsumerMode: String?
            var lastQuietMinutes: Int?

            func listThreads(filter: String?, attentionOnly: Bool) async throws -> [SidekickThread] {
                [
                    SidekickThread(
                        handle: "e1-h2",
                        title: "Storage backend",
                        project: "BrainDump",
                        status: "Needs input",
                        active: false,
                        pinned: true,
                        needsAttention: true,
                        visibleInSidebar: true
                    )
                ]
            }

            func readThread(handle: String, consumerMode: String, maxMessages: Int, maxChars: Int) async throws -> SidekickThreadDetail {
                lastConsumerMode = consumerMode
                return SidekickThreadDetail(
                    handle: handle,
                    title: "Storage backend",
                    project: "BrainDump",
                    status: "Needs input",
                    waitingForInput: true,
                    pendingRequestCount: 1,
                    latestRunId: "run-2",
                    messages: [SidekickThreadMessage(role: "assistant", text: "Store locally or in cloud?")]
                )
            }

            func switchDesktopThread(handle: String) async throws -> SwitchThreadResponse {
                SwitchThreadResponse(ok: true, outcome: "switched", title: "Storage backend", project: "BrainDump", error: nil)
            }

            func setQuietMode(minutes: Int) async throws {
                lastQuietMinutes = minutes
            }
        }

        let exec = FakeExecutor()
        let broker = VoiceToolBroker(bridge: exec)

        // Turn 1: read_thread tags consumerMode="local_voice" and arms per-turn quiet guard
        let readRes = await broker.execute(
            call: VoiceToolCall(turnId: 1, callId: "c1", name: "read_thread", arguments: ["handle": "e1-h2"], rawArgumentsJSON: "{\"handle\":\"e1-h2\"}"),
            consumerMode: .localM5
        )
        XCTAssertTrue(readRes.contains("Storage backend"))
        let mode = await exec.lastConsumerMode
        XCTAssertEqual(mode, "local_voice")

        // Same turnId=1: prompt-injected set_quiet_mode MUST be blocked
        let blocked = await broker.execute(
            call: VoiceToolCall(turnId: 1, callId: "c2", name: "set_quiet_mode", arguments: ["minutes": "60"], rawArgumentsJSON: "{\"minutes\":60}"),
            consumerMode: .localM5
        )
        XCTAssertTrue(blocked.contains("blocked_quiet_mode_after_read_thread"))
        let quietAfterBlock = await exec.lastQuietMinutes
        XCTAssertNil(quietAfterBlock)

        // Fresh turnId=2: user-requested set_quiet_mode succeeds and clamps 120 -> 60
        let allowed = await broker.execute(
            call: VoiceToolCall(turnId: 2, callId: "c3", name: "set_quiet_mode", arguments: ["minutes": "120"], rawArgumentsJSON: "{\"minutes\":120}"),
            consumerMode: .localM5
        )
        XCTAssertTrue(allowed.contains("\"minutes\":60"))
        let quietAfterAllow = await exec.lastQuietMinutes
        XCTAssertEqual(quietAfterAllow, 60)
    }

    func testZeroBufferWatchdogDetectsSilentStallAndRecovers() {
        var watchdog = ZeroBufferWatchdog(maxConsecutiveZeroBuffers: 3)
        let silent = AudioMetrics.measure(samples: [0, 0, 0, 0])
        let voice = AudioMetrics.measure(samples: [0.1, -0.1, 0.2, -0.2])

        XCTAssertTrue(silent.isAllZero)
        XCTAssertFalse(watchdog.observe(metrics: silent))
        XCTAssertFalse(watchdog.observe(metrics: silent))
        XCTAssertTrue(watchdog.observe(metrics: silent))
        XCTAssertTrue(watchdog.isStalled)

        XCTAssertFalse(watchdog.observe(metrics: voice))
        XCTAssertFalse(watchdog.isStalled)
    }

    func testTurnAudioGateDropsStaleTurnsAfterInterrupt() {
        let gate = TurnAudioGate()
        let t0 = gate.activeTurnId
        XCTAssertTrue(gate.shouldPlay(turnId: t0))

        let t1 = gate.interruptAndAdvance()
        XCTAssertNotEqual(t0, t1)
        XCTAssertFalse(gate.shouldPlay(turnId: t0))
        XCTAssertTrue(gate.shouldPlay(turnId: t1))
    }

    #if os(macOS)
    func testNetworkFrameworkPinnedSelfSignedTlsAcceptsMatchAndRejectsMismatch() throws {
        // M0 Spike 1: live NWConnection + sec_protocol_options_set_verify_block against a real
        // self-signed ECDSA P-256 TLS server (matching Windows SChannel/Bridge leaf-DER pinning).
        let tmp = FileManager.default.temporaryDirectory.appendingPathComponent("sidekick-tls-spike-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: tmp, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: tmp) }

        let keyPath = tmp.appendingPathComponent("key.pem").path
        let certPemPath = tmp.appendingPathComponent("cert.pem").path
        let certDerPath = tmp.appendingPathComponent("cert.der").path

        let opensslBin = FileManager.default.isExecutableFile(atPath: "/opt/homebrew/bin/openssl")
            ? "/opt/homebrew/bin/openssl"
            : "/usr/bin/openssl"
        let gen = Process()
        gen.executableURL = URL(fileURLWithPath: opensslBin)
        gen.arguments = [
            "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:prime256v1",
            "-keyout", keyPath, "-out", certPemPath, "-days", "2", "-nodes",
            "-subj", "/CN=127.0.0.1",
            "-addext", "subjectAltName=IP:127.0.0.1"
        ]
        gen.standardError = Pipe()
        try gen.run()
        gen.waitUntilExit()
        XCTAssertEqual(gen.terminationStatus, 0)

        let toDer = Process()
        toDer.executableURL = URL(fileURLWithPath: opensslBin)
        toDer.arguments = ["x509", "-in", certPemPath, "-outform", "DER", "-out", certDerPath]
        toDer.standardError = Pipe()
        try toDer.run()
        toDer.waitUntilExit()
        XCTAssertEqual(toDer.terminationStatus, 0)

        let derData = try Data(contentsOf: URL(fileURLWithPath: certDerPath))
        let secCert = try XCTUnwrap(SecCertificateCreateWithData(nil, derData as CFData))
        let expectedPin = SidekickCertificatePinning.leafDerSha256Hex(for: secCert)

        // Launch a minimal Python TLS loopback server handling 2 connections (1 valid pin, 1 bad pin)
        let serverScript = """
        import socket, ssl, sys
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        if hasattr(ctx, 'set_ecdh_curve'):
            ctx.set_ecdh_curve('prime256v1')
        ctx.load_cert_chain(sys.argv[1], sys.argv[2])
        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        srv.bind(('127.0.0.1', 0))
        port = srv.getsockname()[1]
        srv.listen(4)
        print(port, flush=True)
        for _ in range(2):
            conn, _ = srv.accept()
            try:
                with ctx.wrap_socket(conn, server_side=True) as tls:
                    data = tls.recv(16)
                    if data:
                        tls.sendall(b'PONG')
            except Exception:
                pass
            finally:
                try: conn.close()
                except Exception: pass
        srv.close()
        """
        let pythonBin = FileManager.default.isExecutableFile(atPath: "/opt/homebrew/bin/python3")
            ? "/opt/homebrew/bin/python3"
            : "/usr/bin/python3"
        let srvProc = Process()
        srvProc.executableURL = URL(fileURLWithPath: pythonBin)
        srvProc.arguments = ["-c", serverScript, certPemPath, keyPath]
        let outPipe = Pipe()
        srvProc.standardOutput = outPipe
        srvProc.standardError = Pipe()
        try srvProc.run()
        defer { if srvProc.isRunning { srvProc.terminate() } }

        // Read assigned ephemeral port
        var portLine = Data()
        while let ch = try outPipe.fileHandleForReading.read(upToCount: 1), !ch.isEmpty {
            if ch[0] == 0x0A { break }
            portLine.append(ch)
        }
        let portNum = try XCTUnwrap(UInt16(String(decoding: portLine, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)))
        let nwPort = try XCTUnwrap(NWEndpoint.Port(rawValue: portNum))

        // 1) Matching pin must connect and exchange data
        let okParams = SidekickCertificatePinning.makePinnedTLSParameters(expectedLeafDerSha256Hex: expectedPin)
        let okConn = NWConnection(host: "127.0.0.1", port: nwPort, using: okParams)
        let okExp = expectation(description: "matching leaf-DER pin connects")
        let queue = DispatchQueue(label: "sidekick.test.tls")
        okConn.stateUpdateHandler = { state in
            if case .ready = state {
                okConn.send(content: Data("PING".utf8), completion: .contentProcessed { _ in
                    okConn.receive(minimumIncompleteLength: 4, maximumLength: 16) { data, _, _, _ in
                        if let data, String(decoding: data, as: UTF8.self) == "PONG" {
                            okExp.fulfill()
                        }
                    }
                })
            }
        }
        okConn.start(queue: queue)
        wait(for: [okExp], timeout: 5.0)
        okConn.cancel()

        // 2) Mismatched pin must fail TLS handshake (never reach .ready)
        let badPin = String(repeating: "f", count: 64)
        let badParams = SidekickCertificatePinning.makePinnedTLSParameters(expectedLeafDerSha256Hex: badPin)
        let badConn = NWConnection(host: "127.0.0.1", port: nwPort, using: badParams)
        let badExp = expectation(description: "mismatched leaf-DER pin rejected")
        badConn.stateUpdateHandler = { state in
            switch state {
            case .failed, .waiting:
                badExp.fulfill()
            case .ready:
                XCTFail("Mismatched certificate pin must never reach .ready")
            default:
                break
            }
        }
        badConn.start(queue: queue)
        wait(for: [badExp], timeout: 5.0)
        badConn.cancel()
    }

    func testSwiftLocalM5VoiceEngineEndToEndAgainstPythonLocalVoiceServer() async throws {
        // Cross-language M1b integration test: real Swift Network.framework LocalM5VoiceEngine
        // (leaf-DER pinned TLS + Bearer WSS + binary PCM16 + tool.call/tool.result) talking to
        // real Python sidekick_voice.server.LocalVoiceServer with a deterministic fake backend.
        let thisFile = URL(fileURLWithPath: #filePath)
        let repoRoot = thisFile
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
        let localVoiceDir = repoRoot.appendingPathComponent("local-voice").path
        let venvPython = repoRoot.appendingPathComponent("local-voice/.venv/bin/python").path
        let pythonBin = FileManager.default.isExecutableFile(atPath: venvPython)
            ? venvPython
            : (FileManager.default.isExecutableFile(atPath: "/opt/homebrew/bin/python3") ? "/opt/homebrew/bin/python3" : "/usr/bin/python3")

        let tmp = FileManager.default.temporaryDirectory.appendingPathComponent("sidekick-e2e-voice-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: tmp, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: tmp) }

        let runner = """
        import asyncio, json, struct, sys
        from pathlib import Path
        sys.path.insert(0, sys.argv[1])
        from sidekick_voice.auth import VoiceServerAuth, ensure_tls_certificate
        from sidekick_voice.pipeline import TtsAudioChunk
        from sidekick_voice.server import LocalVoiceServer

        class FakeBackend:
            def __init__(self):
                self.calls = [
                    '<tool_call>\\n{"name": "switch_desktop_thread", "arguments": {"handle": "e1-h2"}}\\n</tool_call>',
                    'Switched to BrainDump.'
                ]
            def transcribe(self, pcm16, sample_rate):
                return 'Switch desktop to BrainDump.'
            def generate_text(self, messages, cancel_event):
                return self.calls.pop(0) if self.calls else 'Done.'
            def synthesize_sentences(self, text, cancel_event):
                pcm = struct.pack('<' + 'h' * 160, *([1200] * 160))
                yield TtsAudioChunk(pcm16=pcm, sample_rate=24000)

        async def main():
            tmp = Path(sys.argv[2])
            cert_pem, key_pem, cert_pin = ensure_tls_certificate(tmp / 'certs', lan_ip='127.0.0.1')
            auth = VoiceServerAuth(tmp / 'devices.json')
            srv = LocalVoiceServer(auth, FakeBackend(), cert_pem, key_pem, host='127.0.0.1', port=0)
            port = await srv.start()
            # Pick a valid safe port in URI only for parsing; pass actual port separately
            pair = auth.create_pairing_session('127.0.0.1', 43848, cert_pin)
            print(json.dumps({'port': port, 'pin': cert_pin, 'code': pair.code, 'serverId': pair.server_id}), flush=True)
            await asyncio.sleep(10)
            await srv.stop()

        asyncio.run(main())
        """

        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: pythonBin)
        proc.arguments = ["-c", runner, localVoiceDir, tmp.path]
        let outPipe = Pipe()
        proc.standardOutput = outPipe
        proc.standardError = Pipe()
        try proc.run()
        defer { if proc.isRunning { proc.terminate() } }

        var infoLine = Data()
        while let ch = try outPipe.fileHandleForReading.read(upToCount: 1), !ch.isEmpty {
            if ch[0] == 0x0A { break }
            infoLine.append(ch)
        }
        struct ServerBoot: Decodable {
            let port: UInt16
            let pin: String
            let code: String
            let serverId: String
        }
        let boot = try JSONDecoder().decode(ServerBoot.self, from: infoLine)

        // 1. Pair using Swift SidekickBridgeClient.pair over pinned TLS
        let payload = SidekickPairingPayload(
            version: 1,
            role: .voice,
            bridgeId: boot.serverId,
            host: "127.0.0.1",
            port: boot.port,
            certLeafDerSha256Hex: boot.pin,
            pairingCode: boot.code,
            expiresAtUnix: Date().timeIntervalSince1970 + 90
        )
        let paired = try await SidekickBridgeClient.pair(payload: payload, deviceName: "Test iPhone")
        XCTAssertEqual(paired.bridgeId, boot.serverId)

        // 2. Connect LocalM5VoiceEngine over pinned WSS and run full tool-call + TTS turn
        final class StubBridge: SidekickBridgeToolExecutor, @unchecked Sendable {
            func listThreads(filter: String?, attentionOnly: Bool) async throws -> [SidekickThread] { [] }
            func readThread(handle: String, consumerMode: String, maxMessages: Int, maxChars: Int) async throws -> SidekickThreadDetail {
                throw SidekickBridgeError.notConnected
            }
            func switchDesktopThread(handle: String) async throws -> SwitchThreadResponse {
                SwitchThreadResponse(ok: true, outcome: "switched", title: "Storage", project: "BrainDump", error: nil)
            }
            func setQuietMode(minutes: Int) async throws {}
        }

        let engine = LocalM5VoiceEngine()
        let broker = VoiceToolBroker(bridge: StubBridge())
        try await engine.connect(config: paired, listeningMode: .tapToTalk)

        // Send 150 ms audio + commit
        var pcm = Data(capacity: 4800)
        for _ in 0..<2400 {
            var s = Int16(4000).littleEndian
            withUnsafeBytes(of: &s) { pcm.append(contentsOf: $0) }
        }
        await engine.sendAudioPCM16(pcm)
        try await engine.commitManualTurn()

        var sawTranscript = false
        var sawToolCall = false
        var sawAudioChunk = false
        var sawAudioEnd = false

        for await event in engine.events {
            switch event {
            case .userTranscript(_, let text):
                XCTAssertEqual(text, "Switch desktop to BrainDump.")
                sawTranscript = true
            case .toolCallRequested(let call):
                XCTAssertEqual(call.name, "switch_desktop_thread")
                sawToolCall = true
                let resultJson = await broker.execute(call: call, consumerMode: .localM5)
                try await engine.submitToolResult(callId: call.callId, jsonPayload: resultJson)
            case .assistantAudioChunk(_, let audioBytes, let sr):
                XCTAssertEqual(sr, 24000)
                XCTAssertEqual(audioBytes.count, 320)
                sawAudioChunk = true
            case .assistantAudioEnd:
                sawAudioEnd = true
            default:
                break
            }
            if sawTranscript && sawToolCall && sawAudioChunk && sawAudioEnd {
                break
            }
        }

        await engine.disconnect()
        XCTAssertTrue(sawTranscript && sawToolCall && sawAudioChunk && sawAudioEnd)
    }

    func testCloudRealtimeVoiceEngineSessionUpdateToolCallAndAudioDelta() async throws {
        // Local loopback mock OpenAI Realtime WS server verifying GA session.update,
        // response.function_call_arguments.done -> tool output -> response.output_audio.delta.
        let thisFile = URL(fileURLWithPath: #filePath)
        let repoRoot = thisFile
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
        let localVoiceDir = repoRoot.appendingPathComponent("local-voice").path
        let venvPython = repoRoot.appendingPathComponent("local-voice/.venv/bin/python").path
        let pythonBin = FileManager.default.isExecutableFile(atPath: venvPython)
            ? venvPython
            : (FileManager.default.isExecutableFile(atPath: "/opt/homebrew/bin/python3") ? "/opt/homebrew/bin/python3" : "/usr/bin/python3")

        let mockScript = """
        import asyncio, base64, json, struct, sys
        sys.path.insert(0, sys.argv[1])
        from sidekick_voice.server import compute_ws_accept_key, encode_ws_frame, read_ws_frame

        async def handle(reader, writer):
            head = (await reader.readuntil(b'\\r\\n\\r\\n')).decode('ascii')
            headers = {}
            for line in head.split('\\r\\n')[1:]:
                if ':' in line:
                    k, v = line.split(':', 1)
                    headers[k.strip().lower()] = v.strip()
            assert headers.get('authorization') == 'Bearer ek_mock_secret'
            accept = compute_ws_accept_key(headers['sec-websocket-key'])
            writer.write(
                f'HTTP/1.1 101 Switching Protocols\\r\\nUpgrade: websocket\\r\\nConnection: Upgrade\\r\\nSec-WebSocket-Accept: {accept}\\r\\n\\r\\n'.encode()
            )
            await writer.drain()

            async def send(obj):
                writer.write(encode_ws_frame(0x1, json.dumps(obj).encode()))
                await writer.drain()

            await send({'type': 'session.created'})
            # Expect session.update with far_field noise reduction & 24kHz audio/pcm
            op, data = await read_ws_frame(reader)
            upd = json.loads(data.decode())
            assert upd['type'] == 'session.update'
            assert upd['session']['audio']['input']['noise_reduction']['type'] == 'far_field'
            assert upd['session']['audio']['input']['format']['rate'] == 24000
            await send({'type': 'session.updated'})

            # Emit a function call, expect function_call_output + response.create, then stream PCM audio
            await send({
                'type': 'response.function_call_arguments.done',
                'call_id': 'fc_1',
                'name': 'switch_desktop_thread',
                'arguments': '{"handle":"e1-h2"}'
            })
            saw_output = False
            for _ in range(4):
                op, data = await read_ws_frame(reader)
                if op == 0x1:
                    ev = json.loads(data.decode())
                    if ev.get('type') == 'conversation.item.create' and ev['item'].get('type') == 'function_call_output':
                        saw_output = True
                    if ev.get('type') == 'response.create' and saw_output:
                        break
            assert saw_output
            pcm = struct.pack('<' + 'h' * 120, *([900] * 120))
            await send({'type': 'response.created'})
            await send({'type': 'response.output_audio.delta', 'delta': base64.b64encode(pcm).decode()})
            await send({'type': 'response.output_audio_transcript.done', 'transcript': 'Switched to BrainDump.'})
            await send({'type': 'response.output_audio.done'})
            await asyncio.sleep(0.5)
            writer.close()

        async def main():
            srv = await asyncio.start_server(handle, '127.0.0.1', 0)
            port = srv.sockets[0].getsockname()[1]
            print(port, flush=True)
            async with srv:
                await asyncio.sleep(6)

        asyncio.run(main())
        """

        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: pythonBin)
        proc.arguments = ["-c", mockScript, localVoiceDir]
        let outPipe = Pipe()
        proc.standardOutput = outPipe
        proc.standardError = Pipe()
        try proc.run()
        defer { if proc.isRunning { proc.terminate() } }

        var portData = Data()
        while let ch = try outPipe.fileHandleForReading.read(upToCount: 1), !ch.isEmpty {
            if ch[0] == 0x0A { break }
            portData.append(ch)
        }
        let port = try XCTUnwrap(UInt16(String(decoding: portData, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)))

        let grant = SidekickBridgeClient.RealtimeSessionGrant(
            clientSecret: "ek_mock_secret",
            expiresAt: Date().timeIntervalSince1970 + 60,
            model: "gpt-realtime-mini",
            voice: "alloy",
            wsUrl: "ws://127.0.0.1:\(port)/v1/realtime?model=gpt-realtime-mini"
        )
        let engine = CloudRealtimeVoiceEngine()
        try await engine.connect(grant: grant, listeningMode: .adaptiveVad)

        var sawTool = false
        var sawAudio = false
        var sawText = false
        var sawEnd = false

        for await event in engine.events {
            switch event {
            case .toolCallRequested(let call):
                XCTAssertEqual(call.name, "switch_desktop_thread")
                sawTool = true
                try await engine.submitToolResult(callId: call.callId, jsonPayload: "{\"ok\":true,\"outcome\":\"switched\"}")
            case .assistantAudioChunk(_, let pcm, let sr):
                XCTAssertEqual(sr, 24000)
                XCTAssertEqual(pcm.count, 240)
                sawAudio = true
            case .assistantText(_, let text):
                XCTAssertEqual(text, "Switched to BrainDump.")
                sawText = true
            case .assistantAudioEnd:
                sawEnd = true
            default:
                break
            }
            if sawTool && sawAudio && sawText && sawEnd { break }
        }
        await engine.disconnect()
        XCTAssertTrue(sawTool && sawAudio && sawText && sawEnd)
    }
    #endif
}
