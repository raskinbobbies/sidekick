import SidekickCore
import SwiftUI

struct ContentView: View {
    @ObservedObject var model: SidekickAppModel
    @State private var showScanner = false
    @State private var manualPairUri = ""
    @State private var manualBridgeHost = ""
    @State private var manualVoiceHost = ""
    @State private var voiceTextPrompt = ""

    var body: some View {
        TabView {
            voiceTab
                .tabItem { Label("Voice", systemImage: "mic.fill") }

            threadsTab
                .tabItem { Label("Threads", systemImage: "list.bullet.rectangle") }

            audioSpikeTab
                .tabItem { Label("Audio Test", systemImage: "waveform") }

            connectTab
                .tabItem { Label("Connect", systemImage: "qrcode.viewfinder") }
        }
        .sheet(isPresented: $showScanner) {
            QRScannerView { code in
                showScanner = false
                Task { await model.pair(uriString: code) }
            }
        }
        .sheet(item: Binding(
            get: { model.selectedDetail.map { DetailWrapper(detail: $0) } },
            set: { if $0 == nil { model.selectedDetail = nil } }
        )) { wrapped in
            NavigationStack {
                ScrollView {
                    VStack(alignment: .leading, spacing: 12) {
                        Text("\(wrapped.detail.project) · \(wrapped.detail.status)")
                            .font(.subheadline)
                            .foregroundStyle(.secondary)
                        ForEach(Array(wrapped.detail.messages.enumerated()), id: \.offset) { _, msg in
                            VStack(alignment: .leading, spacing: 4) {
                                Text(msg.role.uppercased())
                                    .font(.caption.bold())
                                    .foregroundStyle(.green)
                                Text(msg.text)
                                    .font(.callout)
                            }
                            .padding(10)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .background(Color(.secondarySystemBackground))
                            .clipShape(RoundedRectangle(cornerRadius: 8))
                        }
                    }
                    .padding()
                }
                .navigationTitle(wrapped.detail.title)
                .toolbar {
                    ToolbarItem(placement: .topBarTrailing) {
                        Button("Done") { model.selectedDetail = nil }
                    }
                }
            }
        }
    }

    private var voiceTab: some View {
        NavigationStack {
            VStack(spacing: 12) {
                VStack(spacing: 8) {
                    HStack {
                        Circle()
                            .fill(model.isVoiceSessionActive ? Color.green : Color.gray)
                            .frame(width: 10, height: 10)
                        Text(model.voiceStatusText)
                            .font(.footnote)
                            .foregroundStyle(.secondary)
                            .lineLimit(2)
                        Spacer()
                        Text(String(format: "%.0f dBFS", model.currentDbfs))
                            .font(.caption.monospacedDigit())
                            .foregroundStyle(.secondary)
                    }

                    Picker("Engine", selection: $model.selectedEngineKind) {
                        ForEach(VoiceEngineKind.allCases, id: \.self) { kind in
                            Text(kind.displayName).tag(kind)
                        }
                    }
                    .pickerStyle(.segmented)

                    Picker("Mode", selection: Binding(
                        get: { model.listeningMode },
                        set: { mode in Task { await model.updateListeningMode(mode) } }
                    )) {
                        ForEach(VoiceListeningMode.allCases, id: \.self) { mode in
                            Text(mode.displayName).tag(mode)
                        }
                    }
                    .pickerStyle(.segmented)
                }
                .padding(.horizontal)

                if model.audioStalled {
                    Text("Zero-buffer mic stall detected — tap Start/Restart session.")
                        .font(.caption)
                        .foregroundStyle(.orange)
                        .padding(.horizontal)
                }

                ScrollView {
                    LazyVStack(alignment: .leading, spacing: 8) {
                        if model.voiceTranscript.isEmpty {
                            Text("Start a voice session to talk to your Windows T3 threads via JK M5.")
                                .font(.callout)
                                .foregroundStyle(.secondary)
                                .padding(.top, 24)
                        }
                        ForEach(model.voiceTranscript) { entry in
                            VStack(alignment: .leading, spacing: 2) {
                                Text(entry.speaker.uppercased())
                                    .font(.caption2.bold())
                                    .foregroundStyle(entry.speaker == "Tool" ? .orange : (entry.speaker == "Sidekick" ? .green : .blue))
                                Text(entry.text)
                                    .font(.callout)
                            }
                            .padding(10)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .background(Color(.secondarySystemBackground))
                            .clipShape(RoundedRectangle(cornerRadius: 10))
                        }
                    }
                    .padding(.horizontal)
                }

                HStack(spacing: 8) {
                    TextField("Or type a turn…", text: $voiceTextPrompt)
                        .textFieldStyle(.roundedBorder)
                    Button("Send") {
                        let text = voiceTextPrompt
                        voiceTextPrompt = ""
                        Task { await model.sendVoiceTextPrompt(text) }
                    }
                    .disabled(!model.isVoiceSessionActive || voiceTextPrompt.isEmpty)
                }
                .padding(.horizontal)

                HStack(spacing: 12) {
                    Button {
                        Task {
                            if model.isVoiceSessionActive {
                                await model.stopVoiceSession()
                            } else {
                                await model.startVoiceSession()
                            }
                        }
                    } label: {
                        Text(model.isVoiceSessionActive ? "End Session" : "Start Voice")
                            .frame(maxWidth: .infinity)
                            .padding(.vertical, 14)
                    }
                    .buttonStyle(.borderedProminent)
                    .tint(model.isVoiceSessionActive ? .red : .green)

                    if model.isVoiceSessionActive && model.listeningMode == .tapToTalk {
                        Button {
                            Task { await model.toggleTapToTalk() }
                        } label: {
                            Label(model.isTalkingHold ? "Send Turn" : "Tap to Talk", systemImage: model.isTalkingHold ? "stop.circle.fill" : "mic.fill")
                                .frame(maxWidth: .infinity)
                                .padding(.vertical, 14)
                        }
                        .buttonStyle(.borderedProminent)
                        .tint(model.isTalkingHold ? .orange : .blue)
                    }

                    if model.isVoiceSessionActive {
                        Button {
                            Task { await model.interruptVoiceTurn() }
                        } label: {
                            Image(systemName: "hand.raised.fill")
                                .padding(.vertical, 14)
                                .padding(.horizontal, 12)
                        }
                        .buttonStyle(.bordered)
                    }
                }
                .padding(.horizontal)
                .padding(.bottom, 10)
            }
            .navigationTitle("Sidekick Voice")
        }
    }

    private var threadsTab: some View {
        NavigationStack {
            VStack(spacing: 8) {
                if let banner = model.lastActionBanner {
                    Text(banner)
                        .font(.footnote)
                        .padding(8)
                        .frame(maxWidth: .infinity)
                        .background(Color.green.opacity(0.18))
                        .clipShape(RoundedRectangle(cornerRadius: 8))
                        .padding(.horizontal)
                }

                List(model.threads) { thread in
                    HStack {
                        Button {
                            Task { await model.switchThread(thread) }
                        } label: {
                            VStack(alignment: .leading, spacing: 3) {
                                HStack {
                                    Text(thread.title)
                                        .font(.headline)
                                        .foregroundStyle(thread.active ? .green : .primary)
                                    if thread.needsAttention {
                                        Image(systemName: "exclamationmark.circle.fill")
                                            .foregroundStyle(.orange)
                                    }
                                }
                                Text("\(thread.project) · \(thread.status)")
                                    .font(.caption)
                                    .foregroundStyle(.secondary)
                            }
                        }
                        Spacer()
                        Button {
                            Task { await model.readThread(thread) }
                        } label: {
                            Image(systemName: "doc.text.magnifyingglass")
                        }
                        .buttonStyle(.borderless)
                    }
                }
                .overlay {
                    if model.threads.isEmpty {
                        ContentUnavailableView(
                            model.isConnected ? "No threads" : "Disconnected",
                            systemImage: "desktopcomputer",
                            description: Text(model.statusText)
                        )
                    }
                }
            }
            .navigationTitle("Threads")
            .searchable(text: $model.filterText, prompt: "Filter threads")
            .onSubmit(of: .search) { Task { await model.refreshThreads() } }
            .toolbar {
                ToolbarItem(placement: .topBarLeading) {
                    Menu("Quiet") {
                        Button("Quiet 10 min") { Task { await model.setQuietMode(minutes: 10) } }
                        Button("Quiet 30 min") { Task { await model.setQuietMode(minutes: 30) } }
                        Button("Resume alerts") { Task { await model.setQuietMode(minutes: 0) } }
                    }
                }
                ToolbarItem(placement: .topBarTrailing) {
                    Button {
                        Task { await model.refreshThreads() }
                    } label: {
                        Image(systemName: "arrow.clockwise")
                    }
                }
            }
        }
    }

    private var audioSpikeTab: some View {
        NavigationStack {
            Form {
                Section("Hardware AEC & Speakerphone (M0 Spike 2)") {
                    Toggle("Keep docked screen awake", isOn: $model.keepScreenAwake)
                    Button(model.audioRunning ? "Stop AEC Audio Engine" : "Start AEC Audio Engine") {
                        model.toggleAudioSpike()
                    }
                    HStack {
                        Text("Mic level")
                        Spacer()
                        Text(String(format: "%.1f dBFS", model.currentDbfs))
                            .monospacedDigit()
                    }
                    if model.audioStalled {
                        Text("Zero-buffer capture stall detected — tap to resume.")
                            .foregroundStyle(.orange)
                    }
                }

                Section("Deterministic Readback & Barge-In") {
                    Button("Play AVSpeechSynthesizer via AVAudioEngine") {
                        model.playDeterministicReadbackSample()
                    }
                    Button("Interrupt / Silence Now") {
                        model.testBargeInSilence()
                    }
                    if let ms = model.lastSilenceMs {
                        Text(String(format: "Time to silence: %.2f ms (target < 150 ms)", ms))
                            .font(.footnote)
                            .foregroundStyle(.green)
                    }
                }
            }
            .navigationTitle("Audio Test")
        }
    }

    private var connectTab: some View {
        NavigationStack {
            Form {
                Section("Windows PC Bridge (TCP 43847)") {
                    Text(model.statusText)
                    if let cfg = model.pairedConfig {
                        Text("Bridge ID: \(cfg.bridgeId)").font(.caption).foregroundStyle(.secondary)
                        Text("Cert Pin: \(cfg.certLeafDerSha256Hex.prefix(16))…").font(.caption).monospaced().foregroundStyle(.secondary)
                        Button("Reconnect / Bonjour Resolve") {
                            Task { await model.connectAndRefresh() }
                        }
                        HStack {
                            TextField("Update Windows LAN IP", text: $manualBridgeHost)
                                .keyboardType(.decimalPad)
                            Button("Save") {
                                Task { await model.updateHostManually(manualBridgeHost, slot: .windowsBridge) }
                            }
                        }
                        Button("Unpair Windows PC", role: .destructive) {
                            Task { await model.unpair(slot: .windowsBridge) }
                        }
                    }
                }

                Section("JK M5 Local Voice Server (TCP 43848)") {
                    Text(model.voiceStatusText)
                    if let vcfg = model.pairedVoiceConfig {
                        Text("Server ID: \(vcfg.bridgeId)").font(.caption).foregroundStyle(.secondary)
                        Text("Cert Pin: \(vcfg.certLeafDerSha256Hex.prefix(16))…").font(.caption).monospaced().foregroundStyle(.secondary)
                        HStack {
                            TextField("Update Mac LAN IP", text: $manualVoiceHost)
                                .keyboardType(.decimalPad)
                            Button("Save") {
                                Task { await model.updateHostManually(manualVoiceHost, slot: .localVoiceServer) }
                            }
                        }
                        Button("Unpair Voice Server", role: .destructive) {
                            Task { await model.unpair(slot: .localVoiceServer) }
                        }
                    }
                }

                Section("Pair Windows PC or JK M5 Voice Server") {
                    Button("Scan Pairing QR Code") {
                        showScanner = true
                    }
                    TextField("Or paste sidekick://pair?v=1…", text: $manualPairUri)
                        .autocorrectionDisabled()
                        .textInputAutocapitalization(.never)
                    Button("Pair via Pasted Link") {
                        Task { await model.pair(uriString: manualPairUri) }
                    }
                    .disabled(manualPairUri.isEmpty)
                }
            }
            .navigationTitle("Connect")
        }
    }
}

private struct DetailWrapper: Identifiable {
    let id = UUID()
    let detail: SidekickThreadDetail
}
