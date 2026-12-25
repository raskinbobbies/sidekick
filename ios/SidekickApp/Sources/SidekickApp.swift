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

struct VoiceTranscriptEntry: Identifiable, Equatable {
    let id = UUID()
    let speaker: String // "You" | "Sidekick" | "Tool"
    let text: String
}

@MainActor
final class SidekickAppModel: ObservableObject {
    // Windows Bridge state
    @Published var pairedConfig: PairedBridgeConfig?
    @Published var isConnected = false
    @Published var statusText = "Not paired yet."
    @Published var threads: [SidekickThread] = []
    @Published var selectedDetail: SidekickThreadDetail?
    @Published var attentionOnly = false
    @Published var filterText = ""
    @Published var keepScreenAwake = true
    @Published var lastActionBanner: String?

    // Voice Engine state (Local M5 Mac or Cloud OpenAI Realtime via Windows Bridge)
    @Published var pairedVoiceConfig: PairedBridgeConfig?
    @Published var selectedEngineKind: VoiceEngineKind = .cloudRealtime
    @Published var listeningMode: VoiceListeningMode = .tapToTalk
    @Published var voiceState: VoiceEngineState = .disconnected
    @Published var voiceStatusText = "Ready when paired."
    @Published var isTalkingHold = false
    @Published var voiceTranscript: [VoiceTranscriptEntry] = []

    // M0 Spike 2 audio diagnostics
    @Published var audioRunning = false
    @Published var currentDbfs: Float = -120
    @Published var audioStalled = false
    @Published var lastSilenceMs: Double?

    private let bridge = SidekickBridgeClient()
    private let toolBroker: VoiceToolBroker
    private let localVoiceEngine = LocalM5VoiceEngine()
    private let cloudVoiceEngine = CloudRealtimeVoiceEngine()
    private var activeVoiceEngine: any SidekickVoiceEngine {
        selectedEngineKind == .cloudRealtime ? cloudVoiceEngine : localVoiceEngine
    }
    private var voiceEventTask: Task<Void, Never>?

    private let audio = SidekickAudioPipeline()
    private let synthesizer = AVSpeechSynthesizer()
    private var activeTurnId: UInt64 = 0

    init() {
        self.toolBroker = VoiceToolBroker(bridge: bridge)
        pairedConfig = SidekickKeychain.load(slot: .windowsBridge)
        pairedVoiceConfig = SidekickKeychain.load(slot: .localVoiceServer)

        if let cfg = pairedConfig {
            statusText = "Paired with \(cfg.host):\(cfg.port)"
            Task { await connectAndRefresh() }
        }
        if let vcfg = pairedVoiceConfig {
            voiceStatusText = "Paired with \(vcfg.host):\(vcfg.port)"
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
        audio.onCapturePCM16k = { [weak self] pcm16 in
            Task { @MainActor [weak self] in
                guard let self else { return }
                guard self.isVoiceSessionActive, self.selectedEngineKind == .localM5 else { return }
                if self.listeningMode == .tapToTalk && !self.isTalkingHold { return }
                await self.localVoiceEngine.sendAudioPCM16(pcm16)
            }
        }
        audio.onCapturePCM24k = { [weak self] pcm24 in
            Task { @MainActor [weak self] in
                guard let self else { return }
                guard self.isVoiceSessionActive, self.selectedEngineKind == .cloudRealtime else { return }
                if self.listeningMode == .tapToTalk && !self.isTalkingHold { return }
                await self.cloudVoiceEngine.sendAudioPCM16(pcm24)
            }
        }
    }

    var isVoiceSessionActive: Bool {
        switch voiceState {
        case .ready, .speaking: return true
        default: return false
        }
    }

    // MARK: - Pairing (routes role=bridge vs role=voice automatically)

    func pair(uriString: String) async {
        do {
            let payload = try SidekickPairingPayload.parse(urlString: uriString)
            let deviceName = UIDevice.current.name
            if payload.role == .voice {
                voiceStatusText = "Pairing voice server \(payload.host):\(payload.port)…"
                let cfg = try await SidekickBridgeClient.pair(payload: payload, deviceName: deviceName)
                try SidekickKeychain.save(cfg, slot: .localVoiceServer)
                pairedVoiceConfig = cfg
                voiceStatusText = "Voice server paired (\(cfg.host):\(cfg.port))"
            } else {
                statusText = "Pairing with \(payload.host):\(payload.port)…"
                let cfg = try await SidekickBridgeClient.pair(payload: payload, deviceName: deviceName)
                try SidekickKeychain.save(cfg, slot: .windowsBridge)
                pairedConfig = cfg
                statusText = "Paired! Connecting…"
                await connectAndRefresh()
            }
        } catch {
            let msg = "Pairing error: \(error.localizedDescription)"
            statusText = msg
            voiceStatusText = msg
        }
    }

    // MARK: - Windows Bridge Connection

    func connectAndRefresh() async {
        guard var cfg = pairedConfig else {
            statusText = "Pair with Windows Sidekick first."
            return
        }
        await bridge.setRevokedHandler { [weak self] in
            Task { @MainActor [weak self] in
                guard let self else { return }
                if self.selectedEngineKind == .cloudRealtime && self.isVoiceSessionActive {
                    await self.stopVoiceSession()
                }
                SidekickKeychain.delete(slot: .windowsBridge)
                self.pairedConfig = nil
                self.isConnected = false
                self.threads = []
                self.statusText = "Revoked by Windows Sidekick. Scan a new QR code to re-pair."
            }
        }
        do {
            statusText = "Connecting to \(cfg.host):\(cfg.port)…"
            try await bridge.connect(config: cfg)
            isConnected = true
            statusText = "Connected to \(cfg.host):\(cfg.port)"
            await refreshThreads()
        } catch {
            statusText = "Re-resolving bridge on home Wi-Fi…"
            if let found = await SidekickBridgeClient.discoverBridgeHost(bridgeId: cfg.bridgeId) {
                cfg.host = found.host
                cfg.port = found.port
                try? SidekickKeychain.save(cfg, slot: .windowsBridge)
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

    func updateHostManually(_ newHost: String, slot: SidekickKeychain.Slot = .windowsBridge) async {
        let trimmed = newHost.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        if slot == .windowsBridge {
            guard var cfg = pairedConfig else { return }
            cfg.host = trimmed
            try? SidekickKeychain.save(cfg, slot: .windowsBridge)
            pairedConfig = cfg
            await connectAndRefresh()
        } else {
            guard var cfg = pairedVoiceConfig else { return }
            cfg.host = trimmed
            try? SidekickKeychain.save(cfg, slot: .localVoiceServer)
            pairedVoiceConfig = cfg
            voiceStatusText = "Updated voice server host to \(cfg.host):\(cfg.port)"
        }
    }

    func unpair(slot: SidekickKeychain.Slot = .windowsBridge) async {
        if slot == .windowsBridge {
            await bridge.disconnect()
            SidekickKeychain.delete(slot: .windowsBridge)
            pairedConfig = nil
            isConnected = false
            threads = []
            statusText = "Unpaired."
        } else {
            await stopVoiceSession()
            SidekickKeychain.delete(slot: .localVoiceServer)
            pairedVoiceConfig = nil
            voiceStatusText = "Voice server unpaired."
        }
    }

    // MARK: - Voice Session (`SidekickVoiceEngine` + `VoiceToolBroker`)

    func startVoiceSession() async {
        let cfg: PairedBridgeConfig
        if selectedEngineKind == .cloudRealtime {
            guard let winCfg = pairedConfig else {
                voiceStatusText = "Pair your Windows PC Bridge in Connect first."
                return
            }
            cfg = winCfg
        } else {
            guard let macCfg = pairedVoiceConfig else {
                voiceStatusText = "Pair your JK M5 local voice server in Connect first."
                return
            }
            cfg = macCfg
        }

        do {
            if !audioRunning {
                try audio.configureAndStart(enableVoiceProcessing: true)
                audioRunning = true
                audioStalled = false
            }
            await toolBroker.resetTurnGuards()
            startVoiceEventListener()
            voiceStatusText = selectedEngineKind == .cloudRealtime
                ? "Minting 60s OpenAI Realtime token via Windows…"
                : "Connecting to JK M5 voice server…"
            try await activeVoiceEngine.connect(config: cfg, listeningMode: listeningMode)
            voiceStatusText = "Live (\(selectedEngineKind.displayName) · \(listeningMode.displayName))"
        } catch {
            voiceState = .failed(error.localizedDescription)
            voiceStatusText = "Voice connect failed: \(error.localizedDescription)"
        }
    }

    func stopVoiceSession() async {
        isTalkingHold = false
        voiceEventTask?.cancel()
        voiceEventTask = nil
        await localVoiceEngine.disconnect()
        await cloudVoiceEngine.disconnect()
        if audioRunning {
            audio.stop()
            audioRunning = false
        }
        voiceState = .disconnected
        voiceStatusText = "Voice session ended."
    }

    func updateListeningMode(_ mode: VoiceListeningMode) async {
        listeningMode = mode
        isTalkingHold = false
        guard isVoiceSessionActive else { return }
        try? await activeVoiceEngine.setListeningMode(mode)
        voiceStatusText = "Live (\(selectedEngineKind.displayName) · \(mode.displayName))"
    }

    func toggleTapToTalk() async {
        guard isVoiceSessionActive else { return }
        if isTalkingHold {
            isTalkingHold = false
            try? await activeVoiceEngine.commitManualTurn()
        } else {
            // Interrupt assistant playback cleanly before capturing user speech
            _ = audio.interruptPlayback()
            await activeVoiceEngine.interrupt()
            isTalkingHold = true
        }
    }

    func sendVoiceTextPrompt(_ text: String) async {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, isVoiceSessionActive else { return }
        appendTranscript(speaker: "You", text: trimmed)
        try? await activeVoiceEngine.sendTextTurn(trimmed)
    }

    func interruptVoiceTurn() async {
        let start = DispatchTime.now().uptimeNanoseconds
        activeTurnId = audio.interruptPlayback()
        lastSilenceMs = Double(DispatchTime.now().uptimeNanoseconds - start) / 1_000_000.0
        await activeVoiceEngine.interrupt()
    }

    private func startVoiceEventListener() {
        voiceEventTask?.cancel()
        let engine = activeVoiceEngine
        voiceEventTask = Task { [weak self] in
            for await event in engine.events {
                guard let self, !Task.isCancelled else { break }
                await self.handleVoiceEvent(event)
            }
        }
    }

    private func handleVoiceEvent(_ event: VoiceEngineEvent) async {
        switch event {
        case .stateChanged(let state):
            voiceState = state
        case .userTranscript(_, let text):
            appendTranscript(speaker: "You", text: text)
        case .assistantText(_, let text):
            appendTranscript(speaker: "Sidekick", text: text)
        case .assistantAudioStart(let turnId, _):
            activeTurnId = turnId
            audio.acceptAssistantTurn(turnId)
        case .assistantAudioChunk(let turnId, let pcm16, let sampleRate):
            audio.schedulePCM16Playback(pcm16, sampleRate: sampleRate, turnId: turnId)
        case .assistantAudioEnd:
            if case .speaking = voiceState {
                voiceState = .ready(listeningMode)
            }
        case .toolCallRequested(let call):
            audio.playToolDispatchEarcon()
            appendTranscript(speaker: "Tool", text: "\(call.name)(\(call.rawArgumentsJSON))")
            let resultJson = await toolBroker.execute(call: call, consumerMode: activeVoiceEngine.engineKind)
            try? await activeVoiceEngine.submitToolResult(callId: call.callId, jsonPayload: resultJson)
            if call.name == "switch_desktop_thread", let handle = call.arguments["handle"] {
                markActiveLocally(handle: handle)
            }
        case .interrupted(let newTurnId):
            activeTurnId = newTurnId
            _ = audio.interruptPlayback()
        case .revoked:
            SidekickKeychain.delete(slot: .localVoiceServer)
            pairedVoiceConfig = nil
            voiceState = .disconnected
            voiceStatusText = "Revoked by JK M5 voice server. Re-pair to reconnect."
        case .error(let msg):
            voiceStatusText = "Voice error: \(msg)"
        }
    }

    private func appendTranscript(speaker: String, text: String) {
        voiceTranscript.append(VoiceTranscriptEntry(speaker: speaker, text: text))
        if voiceTranscript.count > 40 {
            voiceTranscript.removeFirst(voiceTranscript.count - 40)
        }
    }

    // MARK: - Thread Controls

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
        // Optimistic highlight for instant UI feedback; roll back via refresh if Bridge refuses.
        markActiveLocally(handle: thread.handle)
        do {
            let res = try await bridge.switchDesktopThread(handle: thread.handle)
            if res.ok {
                lastActionBanner = "Switched Windows T3 → \(thread.title)"
            } else {
                lastActionBanner = "Switch blocked (\(res.outcome ?? "error")): \(res.error ?? "try again")"
                await refreshThreads()
            }
        } catch {
            lastActionBanner = "Switch error: \(error.localizedDescription)"
            await refreshThreads()
        }
    }

    private func markActiveLocally(handle: String) {
        threads = threads.map { t in
            SidekickThread(
                handle: t.handle,
                title: t.title,
                project: t.project,
                status: t.status,
                active: t.handle == handle,
                pinned: t.pinned,
                needsAttention: t.needsAttention,
                visibleInSidebar: t.visibleInSidebar
            )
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

    // MARK: - M0 Spike 2: Hardware AEC + Deterministic Readback through AVAudioEngine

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
