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

    /// Accepts an engine-originated turnId if it is newer than any locally interrupted turn.
    public func acceptTurn(_ turnId: UInt64) {
        lock.lock()
        if turnId > currentTurnId {
            currentTurnId = turnId
        }
        lock.unlock()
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
    public var onCapturePCM16k: ((Data) -> Void)?
    public var onCapturePCM24k: ((Data) -> Void)?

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

            if self.onCapturePCM != nil || self.onCapturePCM16k != nil || self.onCapturePCM24k != nil {
                if let onCapturePCM = self.onCapturePCM {
                    onCapturePCM(Self.encodeFloatToPCM16(samples))
                }
                if let onCapturePCM16k = self.onCapturePCM16k {
                    let resampled = Self.downsampleLinear(samples, fromRate: inputFormat.sampleRate, toRate: 16000.0)
                    if !resampled.isEmpty {
                        onCapturePCM16k(Self.encodeFloatToPCM16(resampled))
                    }
                }
                if let onCapturePCM24k = self.onCapturePCM24k {
                    let resampled24 = Self.downsampleLinear(samples, fromRate: inputFormat.sampleRate, toRate: 24000.0)
                    if !resampled24.isEmpty {
                        onCapturePCM24k(Self.encodeFloatToPCM16(resampled24))
                    }
                }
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

    /// Synchronizes the local turn gate with an engine-assigned turn ID when assistant playback starts.
    public func acceptAssistantTurn(_ turnId: UInt64) {
        turnGate.acceptTurn(turnId)
    }

    public func schedulePlayback(buffer: AVAudioPCMBuffer, turnId: UInt64) {
        guard turnGate.shouldPlay(turnId: turnId) else { return }
        playerNode.scheduleBuffer(buffer)
    }

    /// Converts mono PCM16 bytes (e.g., 24 kHz from Kokoro or OpenAI Realtime) into the engine mixer format
    /// and schedules playback if `turnId` has not been superseded by barge-in.
    public func schedulePCM16Playback(_ pcm16: Data, sampleRate: Int, turnId: UInt64) {
        guard turnGate.shouldPlay(turnId: turnId), pcm16.count >= 2 else { return }
        let targetFormat = engine.mainMixerNode.outputFormat(forBus: 0)
        let floats = Self.decodePCM16ToFloat(pcm16)
        let resampled = Self.downsampleLinear(floats, fromRate: Double(sampleRate), toRate: targetFormat.sampleRate)
        guard !resampled.isEmpty,
              let buf = AVAudioPCMBuffer(pcmFormat: targetFormat, frameCapacity: AVAudioFrameCount(resampled.count))
        else { return }
        buf.frameLength = AVAudioFrameCount(resampled.count)
        if let channels = buf.floatChannelData {
            let chCount = Int(targetFormat.channelCount)
            for ch in 0..<chCount {
                resampled.withUnsafeBufferPointer { src in
                    channels[ch].update(from: src.baseAddress!, count: resampled.count)
                }
            }
        }
        if engine.isRunning && !playerNode.isPlaying {
            playerNode.play()
        }
        playerNode.scheduleBuffer(buf)
    }

    /// Plays a subtle ~85 ms dual-tone local earcon immediately when a tool call dispatches to Windows,
    /// preventing dead air during multi-hop tool turns (<150 ms feedback target).
    public func playToolDispatchEarcon() {
        guard engine.isRunning else { return }
        let targetFormat = engine.mainMixerNode.outputFormat(forBus: 0)
        let sr = targetFormat.sampleRate
        let frames = Int(sr * 0.085)
        guard frames > 0,
              let buf = AVAudioPCMBuffer(pcmFormat: targetFormat, frameCapacity: AVAudioFrameCount(frames)),
              let channels = buf.floatChannelData
        else { return }
        buf.frameLength = AVAudioFrameCount(frames)
        let chCount = Int(targetFormat.channelCount)
        for i in 0..<frames {
            let t = Double(i) / sr
            let env = Float(sin(.pi * Double(i) / Double(frames))) // smooth Hann fade-in/out
            let sample = 0.09 * env * (Float(sin(2.0 * .pi * 660.0 * t)) + 0.6 * Float(sin(2.0 * .pi * 880.0 * t)))
            for ch in 0..<chCount {
                channels[ch][i] = sample
            }
        }
        if !playerNode.isPlaying { playerNode.play() }
        playerNode.scheduleBuffer(buf)
    }

    public func stop() {
        engine.inputNode.removeTap(onBus: 0)
        playerNode.stop()
        engine.stop()
    }

    internal static func encodeFloatToPCM16(_ samples: [Float]) -> Data {
        var pcm16 = Data(capacity: samples.count * 2)
        for s in samples {
            let clamped = max(-1.0, min(1.0, s))
            var int16 = Int16(clamped * Float(Int16.max)).littleEndian
            withUnsafeBytes(of: &int16) { pcm16.append(contentsOf: $0) }
        }
        return pcm16
    }

    internal static func decodePCM16ToFloat(_ pcm16: Data) -> [Float] {
        let count = pcm16.count / 2
        var result = [Float](repeating: 0, count: count)
        pcm16.withUnsafeBytes { raw in
            let ptr = raw.bindMemory(to: Int16.self)
            for i in 0..<count {
                result[i] = Float(Int16(littleEndian: ptr[i])) / 32768.0
            }
        }
        return result
    }

    internal static func downsampleLinear(_ samples: [Float], fromRate: Double, toRate: Double) -> [Float] {
        guard !samples.isEmpty, fromRate > 0, toRate > 0 else { return [] }
        if abs(fromRate - toRate) < 1.0 { return samples }
        let ratio = fromRate / toRate
        let outCount = max(1, Int(Double(samples.count) / ratio))
        var out = [Float](repeating: 0, count: outCount)
        let last = samples.count - 1
        for i in 0..<outCount {
            let pos = Double(i) * ratio
            let idx = min(last, Int(pos))
            let next = min(last, idx + 1)
            let frac = Float(pos - Double(idx))
            out[i] = samples[idx] * (1.0 - frac) + samples[next] * frac
        }
        return out
    }
}
