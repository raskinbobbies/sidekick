"""Adaptive room-noise VAD and utterance endpointing for MapleStory speaker environments."""

from __future__ import annotations

import math
from dataclasses import dataclass

import numpy as np


@dataclass(frozen=True)
class VadEvent:
    kind: str  # "speech_start" | "utterance_ready"
    pcm16: bytes = b""
    duration_ms: float = 0.0
    dbfs: float = -120.0


class AdaptiveEndpointVad:
    """Lightweight adaptive noise-floor VAD operating on 16 kHz mono PCM16 frames.

    Tracks ambient room noise (e.g., MapleStory BGM from desktop speakers) using a slow EMA
    while idle, triggers speech onset when frame energy rises above `max(min_speech_dbfs, noise_floor + speech_margin_db)`,
    and emits `utterance_ready` after `silence_tail_ms` of trailing silence (or at `max_utterance_ms`).
    """

    def __init__(
        self,
        sample_rate: int = 16000,
        min_speech_dbfs: float = -34.0,
        speech_margin_db: float = 9.0,
        onset_ms: float = 120.0,
        silence_tail_ms: float = 400.0,
        min_utterance_ms: float = 250.0,
        max_utterance_ms: float = 15000.0,
    ) -> None:
        self.sample_rate = sample_rate
        self.min_speech_dbfs = min_speech_dbfs
        self.speech_margin_db = speech_margin_db
        self.onset_ms = onset_ms
        self.silence_tail_ms = silence_tail_ms
        self.min_utterance_ms = min_utterance_ms
        self.max_utterance_ms = max_utterance_ms

        self.noise_floor_dbfs: float = -52.0
        self._in_speech = False
        self._candidate_speech_ms = 0.0
        self._silence_ms = 0.0
        self._speech_ms = 0.0
        self._buffer = bytearray()

    @property
    def in_speech(self) -> bool:
        return self._in_speech

    @property
    def threshold_dbfs(self) -> float:
        return max(self.min_speech_dbfs, self.noise_floor_dbfs + self.speech_margin_db)

    @staticmethod
    def measure_dbfs(pcm16: bytes) -> float:
        if len(pcm16) < 2:
            return -120.0
        samples = np.frombuffer(pcm16[: (len(pcm16) // 2) * 2], dtype=np.int16).astype(np.float32) / 32768.0
        rms = float(np.sqrt(np.mean(samples * samples)))
        return 20.0 * math.log10(rms) if rms > 1e-6 else -120.0

    def reset(self) -> None:
        self._in_speech = False
        self._candidate_speech_ms = 0.0
        self._silence_ms = 0.0
        self._speech_ms = 0.0
        self._buffer.clear()

    def push_pcm16(self, pcm16: bytes, *, manual_hold: bool = False) -> list[VadEvent]:
        """Ingest PCM16 bytes. If `manual_hold=True` (Tap-to-Talk), buffers until `flush_manual()`."""
        if not pcm16:
            return []
        frame_ms = (len(pcm16) / 2.0) / self.sample_rate * 1000.0
        dbfs = self.measure_dbfs(pcm16)

        if manual_hold:
            events: list[VadEvent] = []
            if not self._in_speech:
                self._in_speech = True
                events.append(VadEvent("speech_start", dbfs=dbfs))
            self._buffer.extend(pcm16)
            self._speech_ms += frame_ms
            if self._speech_ms >= self.max_utterance_ms:
                events.append(self._emit_utterance(dbfs))
            return events

        events = []
        is_voiced = dbfs >= self.threshold_dbfs

        if not self._in_speech:
            if is_voiced:
                self._buffer.extend(pcm16)
                self._candidate_speech_ms += frame_ms
                if self._candidate_speech_ms >= self.onset_ms:
                    self._in_speech = True
                    self._speech_ms = self._candidate_speech_ms
                    self._silence_ms = 0.0
                    events.append(VadEvent("speech_start", dbfs=dbfs))
            else:
                # Slowly adapt ambient noise floor (clamped so loud bursts don't deafen VAD)
                clamped_floor = min(dbfs, -32.0)
                self.noise_floor_dbfs = 0.94 * self.noise_floor_dbfs + 0.06 * clamped_floor
                self._candidate_speech_ms = 0.0
                self._buffer.clear()
        else:
            self._buffer.extend(pcm16)
            self._speech_ms += frame_ms
            if is_voiced:
                self._silence_ms = 0.0
            else:
                self._silence_ms += frame_ms

            if self._silence_ms >= self.silence_tail_ms or self._speech_ms >= self.max_utterance_ms:
                if self._speech_ms >= self.min_utterance_ms:
                    events.append(self._emit_utterance(dbfs))
                else:
                    self.reset()

        return events

    def flush_manual(self) -> VadEvent | None:
        """Commit buffered Tap-to-Talk audio immediately."""
        if not self._buffer or self._speech_ms < 80.0:
            self.reset()
            return None
        dbfs = self.measure_dbfs(bytes(self._buffer))
        return self._emit_utterance(dbfs)

    def _emit_utterance(self, dbfs: float) -> VadEvent:
        data = bytes(self._buffer)
        dur = self._speech_ms
        self.reset()
        return VadEvent("utterance_ready", pcm16=data, duration_ms=dur, dbfs=dbfs)
