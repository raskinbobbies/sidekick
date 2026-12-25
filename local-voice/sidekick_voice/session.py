"""Conversational voice session state machine with iPhone-brokered tool execution & barge-in."""

from __future__ import annotations

import asyncio
import json
import struct
import threading
import uuid
from typing import Any, Awaitable, Callable

from sidekick_voice.pipeline import SingleGpuExecutor, TtsAudioChunk
from sidekick_voice.tools import (
    SYSTEM_PROMPT,
    guard_tool_call,
    parse_model_output,
    wrap_untrusted_thread_content,
)
from sidekick_voice.vad import AdaptiveEndpointVad

MAX_HISTORY_MESSAGES = 20  # Rolling window (~10 user/assistant pairs) to bound KV cache
MAX_TOOL_ROUNDS_PER_TURN = 3


class VoiceSession:
    """Handles one authenticated iPhone voice session.

    Security invariant: JK M5 NEVER holds T3 credentials or connects to Windows directly.
    Tool calls emitted by the local LLM are sent back to the iPhone (`tool.call`), which
    executes them against the Windows Bridge and returns bounded results (`tool.result`).
    """

    def __init__(
        self,
        gpu: SingleGpuExecutor,
        send_json: Callable[[dict[str, Any]], Awaitable[None]],
        send_binary: Callable[[bytes], Awaitable[None]],
        vad: AdaptiveEndpointVad | None = None,
    ) -> None:
        self._gpu = gpu
        self._send_json = send_json
        self._send_binary = send_binary
        self._vad = vad or AdaptiveEndpointVad()

        self.turn_id: int = 0
        self.listening_mode: str = "tap_to_talk"  # "tap_to_talk" | "adaptive_vad"
        self._messages: list[dict[str, Any]] = [{"role": "system", "content": SYSTEM_PROMPT}]
        self._active_task: asyncio.Task[None] | None = None
        self._cancel_event: threading.Event = threading.Event()
        self._pending_tools: dict[str, asyncio.Future[str]] = {}
        self._notice_queue: list[str] = []

    async def handle_control_message(self, payload: dict[str, Any]) -> None:
        msg_type = payload.get("type")

        if msg_type == "session.config":
            mode = payload.get("listeningMode")
            if mode in ("tap_to_talk", "adaptive_vad"):
                self.listening_mode = mode
                self._vad.reset()
            await self._send_json(
                {
                    "type": "session.ready",
                    "listeningMode": self.listening_mode,
                    "turnId": self.turn_id,
                }
            )
            return

        if msg_type == "client.interrupt":
            await self.interrupt()
            return

        if msg_type == "audio.commit":
            # Explicit end of Tap-to-Talk press
            event = self._vad.flush_manual()
            if event is not None:
                await self._start_utterance_turn(event.pcm16, self._vad.sample_rate)
            return

        if msg_type == "text.input":
            # Optional text turn (useful for deterministic testing and quiet environments)
            text = str(payload.get("text", "")).strip()
            if text:
                await self._start_text_turn(text)
            return

        if msg_type == "tool.result":
            call_id = payload.get("callId")
            result_payload = payload.get("payload", "{}")
            if isinstance(call_id, str) and call_id in self._pending_tools:
                fut = self._pending_tools.pop(call_id)
                if not fut.done():
                    fut.set_result(result_payload if isinstance(result_payload, str) else json.dumps(result_payload))
            return

        if msg_type == "system.notice":
            summary = str(payload.get("summary", "")).strip()
            if summary:
                if self._active_task is None or self._active_task.done():
                    await self._start_notice_turn(summary)
                else:
                    self._notice_queue.append(summary)
            return

    async def handle_audio_pcm16(self, pcm16: bytes) -> None:
        manual = self.listening_mode == "tap_to_talk"
        events = self._vad.push_pcm16(pcm16, manual_hold=manual)
        for ev in events:
            if ev.kind == "speech_start":
                # Barge-in if assistant is currently speaking
                if self._active_task is not None and not self._active_task.done():
                    await self.interrupt()
            elif ev.kind == "utterance_ready":
                await self._start_utterance_turn(ev.pcm16, self._vad.sample_rate)

    async def interrupt(self) -> int:
        """Cancel active LLM/TTS turn immediately and bump turn_id so stale audio is dropped."""
        self.turn_id += 1
        self._cancel_event.set()
        for fut in self._pending_tools.values():
            if not fut.done():
                fut.cancel()
        self._pending_tools.clear()
        if self._active_task is not None and not self._active_task.done():
            self._active_task.cancel()
            try:
                await self._active_task
            except (asyncio.CancelledError, Exception):
                pass
        self._active_task = None
        await self._send_json({"type": "turn.interrupted", "turnId": self.turn_id})
        return self.turn_id

    async def close(self) -> None:
        self._cancel_event.set()
        for fut in self._pending_tools.values():
            if not fut.done():
                fut.cancel()
        self._pending_tools.clear()
        if self._active_task is not None and not self._active_task.done():
            self._active_task.cancel()

    async def _start_utterance_turn(self, pcm16: bytes, sample_rate: int) -> None:
        if self._active_task is not None and not self._active_task.done():
            await self.interrupt()
        self.turn_id += 1
        turn_id = self.turn_id
        cancel_event = threading.Event()
        self._cancel_event = cancel_event
        self._active_task = asyncio.create_task(self._run_audio_turn(turn_id, pcm16, sample_rate, cancel_event))

    async def _start_text_turn(self, user_text: str) -> None:
        if self._active_task is not None and not self._active_task.done():
            await self.interrupt()
        self.turn_id += 1
        turn_id = self.turn_id
        cancel_event = threading.Event()
        self._cancel_event = cancel_event
        self._active_task = asyncio.create_task(self._run_conversation_turn(turn_id, user_text, cancel_event))

    async def _start_notice_turn(self, summary: str) -> None:
        self.turn_id += 1
        turn_id = self.turn_id
        cancel_event = threading.Event()
        self._cancel_event = cancel_event
        self._active_task = asyncio.create_task(
            self._run_spoken_reply_only(turn_id, f"Quick update: {summary}", cancel_event)
        )

    async def _run_audio_turn(
        self,
        turn_id: int,
        pcm16: bytes,
        sample_rate: int,
        cancel_event: threading.Event,
    ) -> None:
        try:
            transcript = await self._gpu.transcribe(pcm16, sample_rate)
            if cancel_event.is_set() or turn_id != self.turn_id or not transcript:
                return
            await self._send_json({"type": "transcript.user", "turnId": turn_id, "text": transcript})
            await self._run_conversation_turn(turn_id, transcript, cancel_event)
        except asyncio.CancelledError:
            return
        except Exception as exc:
            await self._send_json({"type": "error", "turnId": turn_id, "error": str(exc)})

    async def _run_conversation_turn(
        self,
        turn_id: int,
        user_text: str,
        cancel_event: threading.Event,
    ) -> None:
        try:
            self._append_message({"role": "user", "content": user_text})
            turn_used_read_thread = False

            for _ in range(MAX_TOOL_ROUNDS_PER_TURN):
                if cancel_event.is_set() or turn_id != self.turn_id:
                    return

                raw = await self._gpu.generate_text(list(self._messages), cancel_event)
                if cancel_event.is_set() or turn_id != self.turn_id:
                    return

                parsed = parse_model_output(raw)
                if parsed.has_think_tokens:
                    await self._send_json({"type": "warning", "turnId": turn_id, "code": "unexpected_think_tokens"})

                if not parsed.tool_calls:
                    reply_text = parsed.spoken_text or "Okay."
                    self._append_message({"role": "assistant", "content": reply_text})
                    await self._run_spoken_reply_only(turn_id, reply_text, cancel_event)
                    return

                call = parsed.tool_calls[0]
                ok, cleaned_args, err = guard_tool_call(call, turn_used_read_thread=turn_used_read_thread)
                self._append_message({"role": "assistant", "content": raw})

                if not ok:
                    tool_result_str = json.dumps({"ok": False, "error": err})
                else:
                    if call.name == "read_thread":
                        turn_used_read_thread = True
                    tool_result_str = await self._request_iphone_tool(turn_id, call.name, cleaned_args)
                    if cancel_event.is_set() or turn_id != self.turn_id:
                        return
                    if call.name == "read_thread" and "<untrusted_thread_content>" not in tool_result_str:
                        tool_result_str = wrap_untrusted_thread_content(tool_result_str)

                self._append_message({"role": "tool", "name": call.name, "content": tool_result_str})

            # Fallback if model exceeded max tool rounds
            fallback = "I checked those threads. Let me know what you'd like to do next."
            self._append_message({"role": "assistant", "content": fallback})
            await self._run_spoken_reply_only(turn_id, fallback, cancel_event)
        except asyncio.CancelledError:
            return
        except Exception as exc:
            await self._send_json({"type": "error", "turnId": turn_id, "error": str(exc)})
        finally:
            if not cancel_event.is_set() and self._notice_queue and turn_id == self.turn_id:
                queued = " ".join(self._notice_queue)
                self._notice_queue.clear()
                asyncio.create_task(self._start_notice_turn(queued))

    async def _request_iphone_tool(self, turn_id: int, name: str, args: dict[str, Any]) -> str:
        call_id = f"call-{uuid.uuid4().hex[:10]}"
        fut: asyncio.Future[str] = asyncio.get_running_loop().create_future()
        self._pending_tools[call_id] = fut
        await self._send_json(
            {
                "type": "tool.call",
                "turnId": turn_id,
                "callId": call_id,
                "name": name,
                "args": args,
            }
        )
        try:
            return await asyncio.wait_for(fut, timeout=10.0)
        except asyncio.TimeoutError:
            self._pending_tools.pop(call_id, None)
            return json.dumps({"ok": False, "error": "iphone_tool_timeout"})

    async def _run_spoken_reply_only(self, turn_id: int, text: str, cancel_event: threading.Event) -> None:
        await self._send_json({"type": "assistant.text", "turnId": turn_id, "text": text})
        await self._send_json({"type": "assistant.audio.start", "turnId": turn_id, "sampleRate": 24000})

        async def _send_chunk(chunk: TtsAudioChunk) -> None:
            if cancel_event.is_set() or turn_id != self.turn_id:
                return
            header = struct.pack("<Q", turn_id)
            await self._send_binary(header + chunk.pcm16)

        await self._gpu.stream_tts(text, cancel_event, _send_chunk)
        if not cancel_event.is_set() and turn_id == self.turn_id:
            await self._send_json({"type": "assistant.audio.end", "turnId": turn_id})

    def _append_message(self, msg: dict[str, Any]) -> None:
        self._messages.append(msg)
        # Keep system prompt + rolling window of recent messages to bound KV cache
        if len(self._messages) > MAX_HISTORY_MESSAGES + 1:
            self._messages = [self._messages[0]] + self._messages[-MAX_HISTORY_MESSAGES:]
