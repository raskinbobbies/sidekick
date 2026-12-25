"""Pure-stdlib asyncio TLS + HTTP/1.1 + RFC 6455 WebSocket server for JK M5 Local Voice AI.

Hardening matches Windows BridgeServer:
- LAN-only peer filter (loopback / RFC1918 / link-local / ULA)
- Max 4 concurrent sockets (max 2 pre-auth), 5 s TLS+HTTP header deadline, 8 KB max header size
- 64 KB max WebSocket frame payload, query-string tokens rejected (Bearer header only)
- Binary WS frames: iPhone->Mac raw 16 kHz PCM16; Mac->iPhone `[8-byte LE uint64 turnId][24 kHz PCM16]`
"""

from __future__ import annotations

import argparse
import asyncio
import base64
import hashlib
import json
import ssl
import struct
from pathlib import Path
from typing import Any

from sidekick_voice.auth import (
    DEFAULT_VOICE_PORT,
    MacWakeLock,
    VoiceServerAuth,
    ensure_tls_certificate,
    find_primary_lan_ipv4,
    is_allowed_lan_peer,
)
from sidekick_voice.pipeline import MlxVoiceBackend, SingleGpuExecutor, VoicePipelineBackend
from sidekick_voice.session import VoiceSession

WS_MAGIC = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
MAX_CONCURRENT_SOCKETS = 4
MAX_PREAUTH_SOCKETS = 2
PREAUTH_TIMEOUT_SEC = 5.0
MAX_HEADER_BYTES = 8 * 1024
MAX_PAIR_BODY_BYTES = 4 * 1024
MAX_WS_FRAME_BYTES = 64 * 1024


def compute_ws_accept_key(sec_ws_key: str) -> str:
    digest = hashlib.sha1((sec_ws_key.strip() + WS_MAGIC).encode("ascii")).digest()
    return base64.b64encode(digest).decode("ascii")


def encode_ws_frame(opcode: int, payload: bytes) -> bytes:
    """Encode an unmasked server->client RFC 6455 WebSocket frame."""
    header = bytearray([0x80 | (opcode & 0x0F)])
    n = len(payload)
    if n < 126:
        header.append(n)
    elif n < 65536:
        header.append(126)
        header.extend(struct.pack("!H", n))
    else:
        header.append(127)
        header.extend(struct.pack("!Q", n))
    return bytes(header) + payload


async def read_ws_frame(reader: asyncio.StreamReader) -> tuple[int, bytes] | None:
    """Read one client->server RFC 6455 WebSocket frame (enforcing 64 KB max payload)."""
    try:
        head = await reader.readexactly(2)
    except (asyncio.IncompleteReadError, ConnectionError):
        return None

    opcode = head[0] & 0x0F
    masked = bool(head[1] & 0x80)
    length = head[1] & 0x7F
    if length == 126:
        length = struct.unpack("!H", await reader.readexactly(2))[0]
    elif length == 127:
        length = struct.unpack("!Q", await reader.readexactly(8))[0]

    if length > MAX_WS_FRAME_BYTES:
        raise ValueError("ws_frame_too_large")

    mask_key = await reader.readexactly(4) if masked else b""
    raw = await reader.readexactly(length) if length > 0 else b""
    if masked and raw:
        data = bytes(b ^ mask_key[i & 3] for i, b in enumerate(raw))
    else:
        data = raw
    return opcode, data


class LocalVoiceServer:
    """Authenticated TLS/WSS local voice server running on JK M5."""

    def __init__(
        self,
        auth: VoiceServerAuth,
        backend: VoicePipelineBackend,
        cert_pem: Path,
        key_pem: Path,
        host: str = "0.0.0.0",
        port: int = DEFAULT_VOICE_PORT,
        enforce_lan_only: bool = True,
    ) -> None:
        self.auth = auth
        self.gpu = SingleGpuExecutor(backend)
        self.cert_pem = cert_pem
        self.key_pem = key_pem
        self.host = host
        self.port = port
        self.enforce_lan_only = enforce_lan_only

        self._server: asyncio.AbstractServer | None = None
        self._bound_port: int = port
        self._total_sem = asyncio.Semaphore(MAX_CONCURRENT_SOCKETS)
        self._preauth_sem = asyncio.Semaphore(MAX_PREAUTH_SOCKETS)
        self._active_writers: dict[str, set[asyncio.StreamWriter]] = {}

    @property
    def bound_port(self) -> int:
        return self._bound_port

    async def start(self) -> int:
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ctx.minimum_version = ssl.TLSVersion.TLSv1_2
        if hasattr(ctx, "set_ecdh_curve"):
            ctx.set_ecdh_curve("prime256v1")
        ctx.load_cert_chain(str(self.cert_pem), str(self.key_pem))

        self._server = await asyncio.start_server(
            self._handle_client,
            host=self.host,
            port=self.port,
            ssl=ctx,
            ssl_handshake_timeout=PREAUTH_TIMEOUT_SEC,
        )
        sockets = self._server.sockets
        if sockets:
            self._bound_port = sockets[0].getsockname()[1]
        return self._bound_port

    async def revoke_device(self, device_id: str) -> None:
        self.auth.revoke_device(device_id)
        writers = self._active_writers.pop(device_id, set())
        revoked_frame = encode_ws_frame(0x1, json.dumps({"type": "bridge.revoked"}).encode("utf-8"))
        close_frame = encode_ws_frame(0x8, struct.pack("!H", 1008))
        for w in list(writers):
            try:
                w.write(revoked_frame + close_frame)
                await w.drain()
                w.close()
            except Exception:
                pass

    async def stop(self) -> None:
        if self._server is not None:
            self._server.close()
            await self._server.wait_closed()
            self._server = None
        for writers in list(self._active_writers.values()):
            for w in list(writers):
                try:
                    w.close()
                except Exception:
                    pass
        self._active_writers.clear()
        self.gpu.shutdown()

    async def _handle_client(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        peer = writer.get_extra_info("peername")
        peer_ip = peer[0] if isinstance(peer, tuple) and peer else None
        if self.enforce_lan_only and not is_allowed_lan_peer(peer_ip):
            writer.close()
            return

        if self._total_sem.locked():
            writer.close()
            return

        await self._total_sem.acquire()
        holding_preauth = False
        try:
            if self._preauth_sem.locked():
                return
            await self._preauth_sem.acquire()
            holding_preauth = True

            head = await asyncio.wait_for(self._read_http_head(reader), timeout=PREAUTH_TIMEOUT_SEC)
            if head is None:
                await self._write_http_json(writer, 400, "Bad Request", {"ok": False, "error": "bad_request"})
                return

            method, raw_target, path, headers, body_prefix = head
            if "token=" in raw_target.lower():
                await self._write_http_json(writer, 400, "Bad Request", {"ok": False, "error": "query_token_forbidden"})
                return

            if method == "POST" and path == "/pair":
                await asyncio.wait_for(self._handle_pair(reader, writer, headers, body_prefix), timeout=PREAUTH_TIMEOUT_SEC)
                return

            if method == "GET" and path == "/ws":
                device_id = self.auth.validate_bearer_header(headers.get("authorization"))
                if device_id is None:
                    await self._write_http_json(writer, 401, "Unauthorized", {"ok": False, "error": "unauthorized"})
                    return
                ws_key = headers.get("sec-websocket-key")
                if not ws_key:
                    await self._write_http_json(writer, 400, "Bad Request", {"ok": False, "error": "missing_ws_key"})
                    return

                self._preauth_sem.release()
                holding_preauth = False

                accept_key = compute_ws_accept_key(ws_key)
                upgrade = (
                    "HTTP/1.1 101 Switching Protocols\r\n"
                    "Upgrade: websocket\r\n"
                    "Connection: Upgrade\r\n"
                    f"Sec-WebSocket-Accept: {accept_key}\r\n\r\n"
                )
                writer.write(upgrade.encode("ascii"))
                await writer.drain()
                await self._run_ws_session(device_id, reader, writer)
                return

            await self._write_http_json(writer, 404, "Not Found", {"ok": False, "error": "not_found"})
        except Exception:
            pass
        finally:
            if holding_preauth:
                self._preauth_sem.release()
            self._total_sem.release()
            try:
                writer.close()
            except Exception:
                pass

    async def _handle_pair(
        self,
        reader: asyncio.StreamReader,
        writer: asyncio.StreamWriter,
        headers: dict[str, str],
        body_prefix: bytes,
    ) -> None:
        try:
            length = int(headers.get("content-length", "0"))
        except ValueError:
            length = 0
        if not (0 < length <= MAX_PAIR_BODY_BYTES):
            await self._write_http_json(writer, 400, "Bad Request", {"ok": False, "error": "invalid_body_length"})
            return

        remaining = length - len(body_prefix)
        body = body_prefix[:length]
        if remaining > 0:
            body += await reader.readexactly(remaining)
        try:
            req = json.loads(body.decode("utf-8"))
        except Exception:
            await self._write_http_json(writer, 400, "Bad Request", {"ok": False, "error": "invalid_json"})
            return

        res = self.auth.exchange_pairing_code(req.get("code"), req.get("deviceName"))
        if not res.ok:
            await self._write_http_json(writer, 403, "Forbidden", {"ok": False, "error": res.error})
            return
        await self._write_http_json(
            writer,
            200,
            "OK",
            {"ok": True, "deviceId": res.device_id, "token": res.token, "bridgeId": res.server_id},
        )

    async def _run_ws_session(
        self,
        device_id: str,
        reader: asyncio.StreamReader,
        writer: asyncio.StreamWriter,
    ) -> None:
        write_lock = asyncio.Lock()
        self._active_writers.setdefault(device_id, set()).add(writer)

        async def send_json(obj: dict[str, Any]) -> None:
            frame = encode_ws_frame(0x1, json.dumps(obj).encode("utf-8"))
            async with write_lock:
                writer.write(frame)
                await writer.drain()

        async def send_binary(data: bytes) -> None:
            frame = encode_ws_frame(0x2, data)
            async with write_lock:
                writer.write(frame)
                await writer.drain()

        session = VoiceSession(self.gpu, send_json=send_json, send_binary=send_binary)
        try:
            await send_json(
                {
                    "type": "session.ready",
                    "listeningMode": session.listening_mode,
                    "turnId": session.turn_id,
                }
            )
            while True:
                frame = await read_ws_frame(reader)
                if frame is None:
                    break
                opcode, data = frame
                if opcode == 0x8:  # Close
                    async with write_lock:
                        writer.write(encode_ws_frame(0x8, b""))
                        await writer.drain()
                    break
                if opcode == 0x9:  # Ping -> Pong
                    async with write_lock:
                        writer.write(encode_ws_frame(0xA, data))
                        await writer.drain()
                    continue
                if opcode == 0x1:  # JSON control text
                    try:
                        payload = json.loads(data.decode("utf-8"))
                    except Exception:
                        continue
                    if isinstance(payload, dict):
                        await session.handle_control_message(payload)
                elif opcode == 0x2:  # Raw 16 kHz PCM16 audio bytes
                    await session.handle_audio_pcm16(data)
        except ValueError:
            try:
                async with write_lock:
                    writer.write(encode_ws_frame(0x8, struct.pack("!H", 1009)))
                    await writer.drain()
            except Exception:
                pass
        finally:
            await session.close()
            bag = self._active_writers.get(device_id)
            if bag is not None:
                bag.discard(writer)
                if not bag:
                    self._active_writers.pop(device_id, None)

    async def _read_http_head(
        self, reader: asyncio.StreamReader
    ) -> tuple[str, str, str, dict[str, str], bytes] | None:
        buf = bytearray()
        while len(buf) < MAX_HEADER_BYTES:
            chunk = await reader.read(min(2048, MAX_HEADER_BYTES - len(buf)))
            if not chunk:
                return None
            buf.extend(chunk)
            idx = buf.find(b"\r\n\r\n")
            if idx >= 0:
                raw_head = bytes(buf[:idx]).decode("ascii", errors="replace")
                prefix = bytes(buf[idx + 4 :])
                lines = raw_head.split("\r\n")
                parts = lines[0].split(" ", 2)
                if len(parts) < 3:
                    return None
                method, raw_target = parts[0], parts[1]
                path = raw_target.split("?", 1)[0]
                headers: dict[str, str] = {}
                for line in lines[1:]:
                    if ":" in line:
                        k, v = line.split(":", 1)
                        headers[k.strip().lower()] = v.strip()
                return method, raw_target, path, headers, prefix
        return None

    async def _write_http_json(
        self,
        writer: asyncio.StreamWriter,
        status: int,
        reason: str,
        payload: dict[str, Any],
    ) -> None:
        body = json.dumps(payload).encode("utf-8")
        head = (
            f"HTTP/1.1 {status} {reason}\r\n"
            "Content-Type: application/json\r\n"
            f"Content-Length: {len(body)}\r\n"
            "Cache-Control: no-store\r\n"
            "Connection: close\r\n\r\n"
        )
        writer.write(head.encode("ascii") + body)
        await writer.drain()


async def _run_cli(args: argparse.Namespace) -> None:
    data_dir = Path(args.data_dir).expanduser()
    lan_ip = args.host if args.host != "0.0.0.0" else find_primary_lan_ipv4()
    cert_pem, key_pem, cert_pin = ensure_tls_certificate(data_dir, lan_ip=lan_ip)
    auth = VoiceServerAuth(store_path=data_dir / "voice-devices.json")
    backend = MlxVoiceBackend()
    server = LocalVoiceServer(auth, backend, cert_pem, key_pem, host=args.host, port=args.port)

    with MacWakeLock():
        port = await server.start()
        print(f"Sidekick Local M5 Voice Server listening on {lan_ip}:{port}", flush=True)
        print(f"Leaf-DER SHA-256: {cert_pin}", flush=True)
        if args.pair:
            session = auth.create_pairing_session(lan_ip, port, cert_pin)
            print(f"\nPairing URI (valid {90}s, single-use):\n{session.pairing_uri}\n", flush=True)
        try:
            await asyncio.Future()
        except (KeyboardInterrupt, asyncio.CancelledError):
            pass
        finally:
            await server.stop()


def main() -> None:
    parser = argparse.ArgumentParser(description="Sidekick Local M5 MLX Voice Server")
    parser.add_argument("--host", default="0.0.0.0")
    parser.add_argument("--port", type=int, default=DEFAULT_VOICE_PORT)
    parser.add_argument("--data-dir", default="~/.local/share/sidekick-voice")
    parser.add_argument("--pair", action="store_true", help="Print a 90-second single-use pairing URI on startup")
    args = parser.parse_args()
    asyncio.run(_run_cli(args))


if __name__ == "__main__":
    main()
