import AVFoundation
import Foundation

/// Computes RMS amplitude and dBFS for audio buffers (used for MapleStory room-noise calibration & AEC metrics).
public struct AudioMetrics: Equatable, Sendable {
    public let rms: Float
    public let dbfs: Float
    public let isAllZero: Bool

    public static func measure(samples: [Float]) -> AudioMetrics {
        guard !samples.isEmpty else {
            return AudioMetrics(rms: 0, dbfs: -120, isAllZero: true)
        }
        var sumSq: Double = 0
        var anyNonZero = false
        for s in samples {
            if s != 0 { anyNonZero = true }
            sumSq += Double(s) * Double(s)
        }
        let rms = Float(sqrt(sumSq / Double(samples.count)))
        let dbfs: Float = rms > 1e-6 ? Float(20.0 * log10(Double(rms))) : -120.0
        return AudioMetrics(rms: rms, dbfs: dbfs, isAllZero: !anyNonZero)
    }
}

/// Detects silent-zero capture stalls during screen-locked iOS audio sessions.
public struct ZeroBufferWatchdog: Sendable {
    public let maxConsecutiveZeroBuffers: Int
    public private(set) var consecutiveZeroBuffers: Int = 0
    public private(set) var isStalled: Bool = false

    public init(maxConsecutiveZeroBuffers: Int = 25) {
        self.maxConsecutiveZeroBuffers = max(1, maxConsecutiveZeroBuffers)
    }

    @discardableResult
    public mutating func observe(metrics: AudioMetrics) -> Bool {
        if metrics.isAllZero {
            consecutiveZeroBuffers += 1
            if consecutiveZeroBuffers >= maxConsecutiveZeroBuffers {
                isStalled = true
            }
        } else {
            consecutiveZeroBuffers = 0
            isStalled = false
        }
        return isStalled
    }

    public mutating func reset() {
        consecutiveZeroBuffers = 0
        isStalled = false
    }
}

/// Manages monotonic turn IDs so barge-in immediately silences playback and drops stale audio chunks.
public final class TurnAudioGate: @unchecked Sendable {
    private let lock = NSLock()
    private var currentTurnId: UInt64 = 0

    public init() {}

    public var activeTurnId: UInt64 {
        lock.lock()
        defer { lock.unlock() }
        return currentTurnId
    }

    /// Advances turnId on interrupt/barge-in and returns the new active turnId.
    @discardableResult
    public func interruptAndAdvance() -> UInt64 {
        lock.lock()
        defer { lock.unlock() }
        currentTurnId &+= 1
        return currentTurnId
    }

    /// Returns true only if an incoming TTS chunk belongs to the currently active turn.
    public func shouldPlay(turnId: UInt64) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        return turnId == currentTurnId
    }
}

/// Unified single-owner AVAudioEngine graph supporting hardware AEC (`setVoiceProcessingEnabled(true)`)
/// and deterministic `AVSpeechSynthesizer.write(_:toBufferCallback:)` playback through the same node.
public final class SidekickAudioPipeline {
    private let engine = AVAudioEngine()
    private let playerNode = AVAudioPlayerNode()
    private let turnGate = TurnAudioGate()
    private var watchdog = ZeroBufferWatchdog()
    private var isConfigured = false

    public var onCaptureMetrics: ((AudioMetrics, Bool) -> Void)?
    public var onCapturePCM: ((Data) -> Void)?

    public init() {}

    public func configureAndStart(enableVoiceProcessing: Bool = true) throws {
        if engine.isRunning {
            engine.stop()
        }

        #if os(iOS)
        let session = AVAudioSession.sharedInstance()
        try session.setCategory(
            .playAndRecord,
            mode: .voiceChat,
            options: [.defaultToSpeaker, .allowBluetoothHFP]
        )
        try session.setActive(true)
        #endif

        if !isConfigured {
            engine.attach(playerNode)
            let mixerFormat = engine.mainMixerNode.outputFormat(forBus: 0)
            engine.connect(playerNode, to: engine.mainMixerNode, format: mixerFormat)
            isConfigured = true
        }

        // Apple requires voice processing to be toggled while AVAudioEngine is stopped.
        if enableVoiceProcessing {
            try engine.inputNode.setVoiceProcessingEnabled(true)
        }

        let inputFormat = engine.inputNode.outputFormat(forBus: 0)
        watchdog.reset()
        engine.inputNode.removeTap(onBus: 0)
        engine.inputNode.installTap(onBus: 0, bufferSize: 1024, format: inputFormat) { [weak self] buffer, _ in
            guard let self, let channelData = buffer.floatChannelData else { return }
            let count = Int(buffer.frameLength)
            let samples = Array(UnsafeBufferPointer(start: channelData[0], count: count))
            let metrics = AudioMetrics.measure(samples: samples)
            let stalled = self.watchdog.observe(metrics: metrics)
            self.onCaptureMetrics?(metrics, stalled)

            if let onCapturePCM = self.onCapturePCM {
                var pcm16 = Data(capacity: count * 2)
                for s in samples {
                    let clamped = max(-1.0, min(1.0, s))
                    var int16 = Int16(clamped * Float(Int16.max)).littleEndian
                    withUnsafeBytes(of: &int16) { pcm16.append(contentsOf: $0) }
                }
                onCapturePCM(pcm16)
            }
        }

        engine.prepare()
        try engine.start()
        if !playerNode.isPlaying {
            playerNode.play()
        }
    }

    /// Immediately silences local playback (target <150 ms time-to-silence) and increments turnId.
    @discardableResult
    public func interruptPlayback() -> UInt64 {
        let newTurn = turnGate.interruptAndAdvance()
        playerNode.stop()
        if engine.isRunning {
            playerNode.play()
        }
        return newTurn
    }

    public func schedulePlayback(buffer: AVAudioPCMBuffer, turnId: UInt64) {
        guard turnGate.shouldPlay(turnId: turnId) else { return }
        playerNode.scheduleBuffer(buffer)
    }

    public func stop() {
        engine.inputNode.removeTap(onBus: 0)
        playerNode.stop()
        engine.stop()
    }
}
