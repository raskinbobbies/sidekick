import AVFoundation
import SidekickCore
import SwiftUI
import UIKit

@main
struct SidekickApp: App {
    @StateObject private var model = SidekickAppModel()

    var body: some Scene {
        WindowGroup {
            ContentView(model: model)
                .preferredColorScheme(.dark)
                .onAppear {
                    UIApplication.shared.isIdleTimerDisabled = model.keepScreenAwake
                }
                .onChange(of: model.keepScreenAwake) { _, awake in
                    UIApplication.shared.isIdleTimerDisabled = awake
                }
        }
    }
}

@MainActor
final class SidekickAppModel: ObservableObject {
    @Published var pairedConfig: PairedBridgeConfig?
    @Published var isConnected = false
    @Published var statusText = "Not paired yet."
    @Published var threads: [SidekickThread] = []
    @Published var selectedDetail: SidekickThreadDetail?
    @Published var attentionOnly = false
    @Published var filterText = ""
    @Published var keepScreenAwake = true
    @Published var lastActionBanner: String?

    // M0 Spike 2 audio diagnostics
    @Published var audioRunning = false
    @Published var currentDbfs: Float = -120
    @Published var audioStalled = false
    @Published var lastSilenceMs: Double?

    private let bridge = SidekickBridgeClient()
    private let audio = SidekickAudioPipeline()
    private let synthesizer = AVSpeechSynthesizer()
    private var activeTurnId: UInt64 = 0

    init() {
        pairedConfig = SidekickKeychain.load()
        if let cfg = pairedConfig {
            statusText = "Paired with \(cfg.host):\(cfg.port)"
            Task { await connectAndRefresh() }
        }
        setupAudioCallbacks()
    }

    private func setupAudioCallbacks() {
        audio.onCaptureMetrics = { [weak self] metrics, stalled in
            Task { @MainActor [weak self] in
                self?.currentDbfs = metrics.dbfs
                self?.audioStalled = stalled
            }
        }
    }

    func pair(uriString: String) async {
        do {
            let payload = try SidekickPairingPayload.parse(urlString: uriString)
            statusText = "Pairing with \(payload.host):\(payload.port)…"
            let deviceName = UIDevice.current.name
            let cfg = try await SidekickBridgeClient.pair(payload: payload, deviceName: deviceName)
            try SidekickKeychain.save(cfg)
            pairedConfig = cfg
            statusText = "Paired! Connecting…"
            await connectAndRefresh()
        } catch {
            statusText = "Pairing error: \(error.localizedDescription)"
        }
    }

    func connectAndRefresh() async {
        guard var cfg = pairedConfig else {
            statusText = "Pair with Windows Sidekick first."
            return
        }
        await bridge.setRevokedHandler { [weak self] in
            Task { @MainActor [weak self] in
                SidekickKeychain.delete()
                self?.pairedConfig = nil
                self?.isConnected = false
                self?.threads = []
                self?.statusText = "Revoked by Windows Sidekick. Scan a new QR code to re-pair."
            }
        }
        do {
            statusText = "Connecting to \(cfg.host):\(cfg.port)…"
            try await bridge.connect(config: cfg)
            isConnected = true
            statusText = "Connected to \(cfg.host):\(cfg.port)"
            await refreshThreads()
        } catch {
            // Try Bonjour DHCP IP re-resolution while keeping cert pin immutable.
            statusText = "Re-resolving bridge on home Wi-Fi…"
            if let found = await SidekickBridgeClient.discoverBridgeHost(bridgeId: cfg.bridgeId) {
                cfg.host = found.host
                cfg.port = found.port
                try? SidekickKeychain.save(cfg)
                pairedConfig = cfg
                do {
                    try await bridge.connect(config: cfg)
                    isConnected = true
                    statusText = "Reconnected at \(cfg.host):\(cfg.port)"
                    await refreshThreads()
                    return
                } catch {}
            }
            isConnected = false
            statusText = "Connection failed: \(error.localizedDescription)"
        }
    }

    func updateHostManually(_ newHost: String) async {
        guard var cfg = pairedConfig else { return }
        let trimmed = newHost.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        cfg.host = trimmed
        try? SidekickKeychain.save(cfg)
        pairedConfig = cfg
        await connectAndRefresh()
    }

    func unpair() async {
        await bridge.disconnect()
        SidekickKeychain.delete()
        pairedConfig = nil
        isConnected = false
        threads = []
        statusText = "Unpaired."
    }

    func refreshThreads() async {
        guard isConnected else { return }
        do {
            let list = try await bridge.listThreads(
                filter: filterText.isEmpty ? nil : filterText,
                attentionOnly: attentionOnly
            )
            threads = list
        } catch {
            lastActionBanner = "Refresh failed: \(error.localizedDescription)"
        }
    }

    func switchThread(_ thread: SidekickThread) async {
        do {
            let res = try await bridge.switchDesktopThread(handle: thread.handle)
            if res.ok {
                lastActionBanner = "Switched Windows T3 → \(thread.title)"
                await refreshThreads()
            } else {
                lastActionBanner = "Switch blocked (\(res.outcome ?? "error")): \(res.error ?? "try again")"
            }
        } catch {
            lastActionBanner = "Switch error: \(error.localizedDescription)"
        }
    }

    func readThread(_ thread: SidekickThread) async {
        do {
            let detail = try await bridge.readThread(handle: thread.handle, consumerMode: "ui")
            selectedDetail = detail
        } catch {
            lastActionBanner = "Read error: \(error.localizedDescription)"
        }
    }

    func setQuietMode(minutes: Int) async {
        do {
            try await bridge.setQuietMode(minutes: minutes)
            lastActionBanner = minutes == 0 ? "Alerts resumed." : "Quiet mode set for \(minutes) min."
        } catch {
            lastActionBanner = "Quiet mode error: \(error.localizedDescription)"
        }
    }

    // --- M0 Spike 2: Hardware AEC + Deterministic Readback through AVAudioEngine ---

    func toggleAudioSpike() {
        if audioRunning {
            audio.stop()
            audioRunning = false
            return
        }
        do {
            try audio.configureAndStart(enableVoiceProcessing: true)
            audioRunning = true
            audioStalled = false
        } catch {
            lastActionBanner = "Audio error: \(error.localizedDescription)"
        }
    }

    func playDeterministicReadbackSample() {
        guard audioRunning else {
            lastActionBanner = "Start the AEC audio engine first."
            return
        }
        let turn = activeTurnId
        let utterance = AVSpeechUtterance(
            string: "Sidekick AEC test. BrainDump is asking whether to store your recordings locally or in the cloud."
        )
        synthesizer.write(utterance) { [weak self] buffer in
            guard let self, let pcm = buffer as? AVAudioPCMBuffer, pcm.frameLength > 0 else { return }
            self.audio.schedulePlayback(buffer: pcm, turnId: turn)
        }
    }

    func testBargeInSilence() {
        let start = DispatchTime.now().uptimeNanoseconds
        activeTurnId = audio.interruptPlayback()
        let elapsedMs = Double(DispatchTime.now().uptimeNanoseconds - start) / 1_000_000.0
        lastSilenceMs = elapsedMs
    }
}
