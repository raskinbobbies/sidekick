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
    #endif
}
