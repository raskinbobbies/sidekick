import Foundation

public enum VoiceListeningMode: String, Codable, CaseIterable, Sendable {
    case tapToTalk = "tap_to_talk"
    case adaptiveVad = "adaptive_vad"

    public var displayName: String {
        switch self {
        case .tapToTalk: return "Tap-to-Talk"
        case .adaptiveVad: return "Adaptive VAD"
        }
    }
}

public enum VoiceEngineKind: String, Codable, CaseIterable, Sendable {
    case localM5 = "local_voice"
    case cloudRealtime = "cloud_voice"

    public var displayName: String {
        switch self {
        case .localM5: return "Local M5 Mac"
        case .cloudRealtime: return "Cloud Realtime (M1c)"
        }
    }
}

public enum VoiceEngineState: Equatable, Sendable {
    case disconnected
    case connecting
    case ready(VoiceListeningMode)
    case speaking(UInt64)
    case failed(String)
}

public struct VoiceToolCall: Equatable, Sendable {
    public let turnId: UInt64
    public let callId: String
    public let name: String
    public let arguments: [String: String]
    public let rawArgumentsJSON: String

    public init(
        turnId: UInt64,
        callId: String,
        name: String,
        arguments: [String: String],
        rawArgumentsJSON: String
    ) {
        self.turnId = turnId
        self.callId = callId
        self.name = name
        self.arguments = arguments
        self.rawArgumentsJSON = rawArgumentsJSON
    }
}

public enum VoiceEngineEvent: Equatable, Sendable {
    case stateChanged(VoiceEngineState)
    case userTranscript(turnId: UInt64, text: String)
    case assistantText(turnId: UInt64, text: String)
    case assistantAudioStart(turnId: UInt64, sampleRate: Int)
    case assistantAudioChunk(turnId: UInt64, pcm16: Data, sampleRate: Int)
    case assistantAudioEnd(turnId: UInt64)
    case toolCallRequested(VoiceToolCall)
    case interrupted(newTurnId: UInt64)
    case revoked
    case error(String)
}

/// Shared voice engine abstraction implemented by `LocalM5VoiceEngine` (M1b)
/// and future `CloudRealtimeVoiceEngine` (M1c).
public protocol SidekickVoiceEngine: AnyObject, Sendable {
    var engineKind: VoiceEngineKind { get }
    var events: AsyncStream<VoiceEngineEvent> { get }

    func connect(config: PairedBridgeConfig, listeningMode: VoiceListeningMode) async throws
    func disconnect() async
    func setListeningMode(_ mode: VoiceListeningMode) async throws
    func sendAudioPCM16(_ pcm16: Data) async
    func commitManualTurn() async throws
    func sendTextTurn(_ text: String) async throws
    func interrupt() async
    func injectSystemNotice(_ summary: String) async throws
    func submitToolResult(callId: String, jsonPayload: String) async throws
}
