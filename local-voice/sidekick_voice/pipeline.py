"""Single-owner Metal GPU worker queue and MLX voice stack (Parakeet + Qwen3-4B no-think + Kokoro)."""

from __future__ import annotations

import asyncio
import concurrent.futures
import os
import re
import tempfile
import threading
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Callable, Iterator, Protocol

import numpy as np

from sidekick_voice.tools import SIDEKICK_TOOLS

DEFAULT_LLM_MODEL = os.environ.get("SIDEKICK_LLM_MODEL", "Qwen/Qwen3-4B-MLX-4bit")
DEFAULT_STT_MODEL = os.environ.get("SIDEKICK_STT_MODEL", "mlx-community/parakeet-tdt-0.6b-v2")
DEFAULT_TTS_MODEL = os.environ.get("SIDEKICK_TTS_MODEL", "mlx-community/Kokoro-82M-bf16")
DEFAULT_CACHE_LIMIT_BYTES = 512 * 1024 * 1024  # 512 MB MLX Metal cache cap for 16 GB M5

SENTENCE_BOUNDARY_RE = re.compile(r"(?<=[.!?])\s+")


@dataclass(frozen=True)
class TtsAudioChunk:
    pcm16: bytes
    sample_rate: int = 24000


class VoicePipelineBackend(Protocol):
    """Testable backend seam implemented by MlxVoiceBackend and unit-test fakes."""

    def transcribe(self, pcm16: bytes, sample_rate: int) -> str: ...

    def generate_text(
        self,
        messages: list[dict[str, Any]],
        cancel_event: threading.Event,
    ) -> str: ...

    def synthesize_sentences(
        self,
        text: str,
        cancel_event: threading.Event,
    ) -> Iterator[TtsAudioChunk]: ...


def split_into_sentences(text: str) -> list[str]:
    """Split spoken reply into concise chunks for low-latency Kokoro streaming."""
    cleaned = " ".join(text.strip().split())
    if not cleaned:
        return []
    parts = [p.strip() for p in SENTENCE_BOUNDARY_RE.split(cleaned) if p.strip()]
    return parts or [cleaned]


class SingleGpuExecutor:
    """Serializes all MLX Metal inference onto one owner thread to avoid GPU contention."""

    def __init__(self, backend: VoicePipelineBackend) -> None:
        self._backend = backend
        self._pool = concurrent.futures.ThreadPoolExecutor(max_workers=1, thread_name_prefix="sidekick-mlx-gpu")

    async def transcribe(self, pcm16: bytes, sample_rate: int) -> str:
        loop = asyncio.get_running_loop()
        return await loop.run_in_executor(self._pool, self._backend.transcribe, pcm16, sample_rate)

    async def generate_text(self, messages: list[dict[str, Any]], cancel_event: threading.Event) -> str:
        loop = asyncio.get_running_loop()
        return await loop.run_in_executor(self._pool, self._backend.generate_text, messages, cancel_event)

    async def stream_tts(
        self,
        text: str,
        cancel_event: threading.Event,
        on_chunk: Callable[[TtsAudioChunk], Any],
    ) -> None:
        loop = asyncio.get_running_loop()

        def _run() -> None:
            for chunk in self._backend.synthesize_sentences(text, cancel_event):
                if cancel_event.is_set():
                    break
                fut = asyncio.run_coroutine_threadsafe(on_chunk(chunk), loop)
                fut.result(timeout=5.0)

        await loop.run_in_executor(self._pool, _run)

    def shutdown(self) -> None:
        self._pool.shutdown(wait=False, cancel_futures=True)


class MlxVoiceBackend:
    """Real Apple Silicon MLX backend with persistent incremental KV caching and strict no-think mode."""

    def __init__(
        self,
        llm_model_id: str = DEFAULT_LLM_MODEL,
        stt_model_id: str = DEFAULT_STT_MODEL,
        tts_model_id: str = DEFAULT_TTS_MODEL,
        cache_limit_bytes: int = DEFAULT_CACHE_LIMIT_BYTES,
        voice: str = "af_heart",
    ) -> None:
        self.llm_model_id = llm_model_id
        self.stt_model_id = stt_model_id
        self.tts_model_id = tts_model_id
        self.cache_limit_bytes = cache_limit_bytes
        self.voice = voice

        self._loaded = False
        self._llm_model: Any = None
        self._tokenizer: Any = None
        self._stt_model: Any = None
        self._tts_model: Any = None
        self._sampler: Any = None
        self._prompt_cache: Any = None
        self._cached_tokens: list[int] = []

    def ensure_loaded(self) -> None:
        if self._loaded:
            return
        import mlx.core as mx
        import mlx_lm
        from mlx_audio.tts.utils import load_model as load_tts_model
        from mlx_lm.models.cache import make_prompt_cache
        from mlx_lm.sample_utils import make_sampler
        from parakeet_mlx import from_pretrained as load_stt_model

        mx.set_cache_limit(self.cache_limit_bytes)
        self._tts_model = load_tts_model(self.tts_model_id)
        self._stt_model = load_stt_model(self.stt_model_id)
        self._llm_model, self._tokenizer = mlx_lm.load(self.llm_model_id)
        self._sampler = make_sampler(temp=0.0)
        self._prompt_cache = make_prompt_cache(self._llm_model)
        self._cached_tokens = []
        self._loaded = True

    def transcribe(self, pcm16: bytes, sample_rate: int) -> str:
        self.ensure_loaded()
        import soundfile as sf

        samples = np.frombuffer(pcm16[: (len(pcm16) // 2) * 2], dtype=np.int16).astype(np.float32) / 32768.0
        if len(samples) == 0:
            return ""
        with tempfile.TemporaryDirectory() as tmpdir:
            wav_path = Path(tmpdir) / "utterance.wav"
            sf.write(wav_path, samples, sample_rate)
            res = self._stt_model.transcribe(str(wav_path))
            return res.text.strip()

    def generate_text(self, messages: list[dict[str, Any]], cancel_event: threading.Event) -> str:
        self.ensure_loaded()
        import mlx_lm
        from mlx_lm.models.cache import make_prompt_cache, trim_prompt_cache

        full_prompt = self._tokenizer.apply_chat_template(
            messages,
            tools=SIDEKICK_TOOLS,
            tokenize=False,
            add_generation_prompt=True,
            enable_thinking=False,
        )
        full_tokens = self._tokenizer.encode(full_prompt)

        # Compute longest common prefix with persistent KV cache to achieve ~87 ms cached TTFT.
        common = 0
        limit = min(len(self._cached_tokens), len(full_tokens))
        while common < limit and self._cached_tokens[common] == full_tokens[common]:
            common += 1

        if common == 0:
            self._prompt_cache = make_prompt_cache(self._llm_model)
            self._cached_tokens = []
        elif common < len(self._cached_tokens):
            trim_prompt_cache(self._prompt_cache, len(self._cached_tokens) - common)
            self._cached_tokens = self._cached_tokens[:common]

        delta_tokens = full_tokens[common:]
        if not delta_tokens:
            # Ensure at least 1 token enters stream_generate
            trim_prompt_cache(self._prompt_cache, 1)
            self._cached_tokens = self._cached_tokens[:-1]
            delta_tokens = full_tokens[-1:]

        pieces: list[str] = []
        gen_tokens: list[int] = []
        for resp in mlx_lm.stream_generate(
            self._llm_model,
            self._tokenizer,
            prompt=delta_tokens,
            max_tokens=128,
            sampler=self._sampler,
            prompt_cache=self._prompt_cache,
        ):
            if cancel_event.is_set():
                break
            pieces.append(resp.text)
            if hasattr(resp, "token"):
                gen_tokens.append(int(resp.token))

        self._cached_tokens = full_tokens + gen_tokens
        return "".join(pieces)

    def synthesize_sentences(self, text: str, cancel_event: threading.Event) -> Iterator[TtsAudioChunk]:
        self.ensure_loaded()
        for sentence in split_into_sentences(text):
            if cancel_event.is_set():
                break
            for res in self._tts_model.generate(
                text=sentence,
                voice=self.voice,
                speed=1.0,
                lang_code="a",
            ):
                if cancel_event.is_set():
                    break
                audio_f32 = np.clip(np.array(res.audio, dtype=np.float32), -1.0, 1.0)
                pcm16 = (audio_f32 * 32767.0).astype("<i2").tobytes()
                sr = int(getattr(res, "sample_rate", 24000))
                if pcm16:
                    yield TtsAudioChunk(pcm16=pcm16, sample_rate=sr)
