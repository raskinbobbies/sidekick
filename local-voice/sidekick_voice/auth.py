"""LAN authentication, leaf-DER TLS cert generation, pairing, and wake-lock for JK M5 voice server."""

from __future__ import annotations

import base64
import hashlib
import hmac
import ipaddress
import json
import os
import secrets
import shutil
import socket
import subprocess
import time
from dataclasses import dataclass
from pathlib import Path
from typing import Any
from urllib.parse import quote

DEFAULT_VOICE_PORT = 43848
MIN_SAFE_PORT = 1024
MAX_SAFE_PORT = 49151
PAIRING_TTL_SECONDS = 90
MAX_PAIRING_ATTEMPTS = 5


@dataclass(frozen=True)
class VoicePairingSession:
    server_id: str
    code: str
    pairing_uri: str
    expires_at: float


@dataclass(frozen=True)
class VoicePairExchangeResult:
    ok: bool
    device_id: str | None = None
    token: str | None = None
    server_id: str | None = None
    error: str | None = None


def is_allowed_lan_peer(ip_str: str | None) -> bool:
    """Accept only loopback, RFC1918 private, link-local, or ULA LAN peers."""
    if not ip_str:
        return False
    try:
        ip = ipaddress.ip_address(ip_str.split("%")[0])
    except ValueError:
        return False
    if isinstance(ip, ipaddress.IPv6Address) and ip.ipv4_mapped is not None:
        ip = ip.ipv4_mapped
    return bool(ip.is_loopback or ip.is_private or ip.is_link_local)


def find_primary_lan_ipv4() -> str:
    """Best-effort detection of the Mac's primary LAN IPv4 without sending external packets."""
    try:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
            s.connect(("192.0.2.1", 80))
            ip = s.getsockname()[0]
            if is_allowed_lan_peer(ip) and not ip.startswith("127."):
                return ip
    except OSError:
        pass
    return "127.0.0.1"


def compute_leaf_der_sha256_hex(cert_pem_path: Path) -> str:
    """Compute lowercase 64-char hex SHA-256 of leaf X.509 DER bytes (matching Swift & .NET)."""
    pem = cert_pem_path.read_text(encoding="ascii")
    lines = [
        line.strip()
        for line in pem.splitlines()
        if line.strip() and not line.strip().startswith("-----")
    ]
    der = base64.b64decode("".join(lines))
    return hashlib.sha256(der).hexdigest()


def ensure_tls_certificate(cert_dir: Path, lan_ip: str = "127.0.0.1") -> tuple[Path, Path, str]:
    """Load or generate a local ECDSA P-256 self-signed cert in cert_dir and return (cert_pem, key_pem, sha256_der_hex)."""
    cert_dir.mkdir(parents=True, exist_ok=True)
    cert_pem = cert_dir / "voice-cert.pem"
    key_pem = cert_dir / "voice-key.pem"

    if cert_pem.exists() and key_pem.exists():
        return cert_pem, key_pem, compute_leaf_der_sha256_hex(cert_pem)

    openssl_bin = "/opt/homebrew/bin/openssl" if os.access("/opt/homebrew/bin/openssl", os.X_OK) else (shutil.which("openssl") or "/usr/bin/openssl")
    san_entries = ["DNS:localhost", "IP:127.0.0.1"]
    if lan_ip and lan_ip != "127.0.0.1":
        san_entries.append(f"IP:{lan_ip}")

    subprocess.run(
        [
            openssl_bin,
            "req",
            "-x509",
            "-newkey",
            "ec",
            "-pkeyopt",
            "ec_paramgen_curve:prime256v1",
            "-keyout",
            str(key_pem),
            "-out",
            str(cert_pem),
            "-days",
            "730",
            "-nodes",
            "-subj",
            "/CN=Sidekick Local Voice",
            "-addext",
            f"subjectAltName={','.join(san_entries)}",
        ],
        check=True,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.PIPE,
    )
    os.chmod(key_pem, 0o600)
    return cert_pem, key_pem, compute_leaf_der_sha256_hex(cert_pem)


class VoiceServerAuth:
    """Single-use QR pairing + hashed Bearer token store (mirrors Windows BridgeAuth)."""

    def __init__(self, store_path: Path | None = None) -> None:
        self._store_path = store_path
        self.server_id = "mac-" + secrets.token_hex(6)
        self._devices: list[dict[str, Any]] = []
        self._active_code: str | None = None
        self._active_expires: float = 0.0
        self._failed_attempts: int = 0
        if store_path is not None:
            self._load()

    def list_devices(self) -> list[dict[str, Any]]:
        return [dict(d) for d in self._devices]

    def create_pairing_session(
        self,
        host: str,
        port: int,
        cert_leaf_der_sha256_hex: str,
        now: float | None = None,
    ) -> VoicePairingSession:
        if not (MIN_SAFE_PORT <= port <= MAX_SAFE_PORT):
            raise ValueError(f"Voice server port must be in {MIN_SAFE_PORT}-{MAX_SAFE_PORT}")
        pin = cert_leaf_der_sha256_hex.lower()
        if len(pin) != 64:
            raise ValueError("Invalid leaf DER SHA-256 hex digest")

        ts = time.time() if now is None else now
        expires = ts + PAIRING_TTL_SECONDS
        code = base64.urlsafe_b64encode(secrets.token_bytes(32)).decode("ascii").rstrip("=")
        self._active_code = code
        self._active_expires = expires
        self._failed_attempts = 0
        uri = (
            f"sidekick://pair?v=1&role=voice&id={quote(self.server_id)}"
            f"&host={quote(host)}&port={port}&cert={pin}"
            f"&code={quote(code)}&exp={int(expires)}"
        )
        return VoicePairingSession(self.server_id, code, uri, expires)

    def exchange_pairing_code(
        self,
        code: str | None,
        device_name: str | None,
        now: float | None = None,
    ) -> VoicePairExchangeResult:
        ts = time.time() if now is None else now
        if self._active_code is None:
            return VoicePairExchangeResult(ok=False, error="pairing_inactive")
        if ts >= self._active_expires:
            self._active_code = None
            return VoicePairExchangeResult(ok=False, error="pairing_expired")

        if not code or not hmac.compare_digest(code.encode("utf-8"), self._active_code.encode("utf-8")):
            self._failed_attempts += 1
            if self._failed_attempts >= MAX_PAIRING_ATTEMPTS:
                self._active_code = None
                return VoicePairExchangeResult(ok=False, error="pairing_locked_out")
            return VoicePairExchangeResult(ok=False, error="invalid_pairing_code")

        self._active_code = None
        self._failed_attempts = 0

        clean_name = (device_name or "iPhone").strip()[:48] or "iPhone"
        device_id = "vdev-" + secrets.token_hex(8)
        token = base64.urlsafe_b64encode(secrets.token_bytes(32)).decode("ascii").rstrip("=")
        token_hash = hashlib.sha256(token.encode("utf-8")).hexdigest()
        self._devices.append(
            {
                "deviceId": device_id,
                "deviceName": clean_name,
                "tokenSha256Hex": token_hash,
                "createdAt": int(ts),
                "lastSeenAt": int(ts),
            }
        )
        self._save()
        return VoicePairExchangeResult(ok=True, device_id=device_id, token=token, server_id=self.server_id)

    def validate_bearer_header(self, auth_header: str | None, now: float | None = None) -> str | None:
        if not auth_header or not auth_header.startswith("Bearer "):
            return None
        token = auth_header[len("Bearer ") :].strip()
        if len(token) < 16:
            return None
        candidate = hashlib.sha256(token.encode("utf-8")).digest()
        ts = int(time.time() if now is None else now)
        for dev in self._devices:
            stored = bytes.fromhex(dev["tokenSha256Hex"])
            if len(stored) == len(candidate) and hmac.compare_digest(stored, candidate):
                dev["lastSeenAt"] = ts
                return dev["deviceId"]
        return None

    def revoke_device(self, device_id: str) -> bool:
        before = len(self._devices)
        self._devices = [d for d in self._devices if d["deviceId"] != device_id]
        if len(self._devices) != before:
            self._save()
            return True
        return False

    def _load(self) -> None:
        if self._store_path is None or not self._store_path.exists():
            return
        try:
            data = json.loads(self._store_path.read_text(encoding="utf-8"))
            if isinstance(data.get("serverId"), str) and data["serverId"]:
                self.server_id = data["serverId"]
            if isinstance(data.get("devices"), list):
                self._devices = data["devices"]
        except Exception:
            pass

    def _save(self) -> None:
        if self._store_path is None:
            return
        self._store_path.parent.mkdir(parents=True, exist_ok=True)
        tmp = self._store_path.with_suffix(".tmp")
        payload = json.dumps({"serverId": self.server_id, "devices": self._devices}, indent=2)
        fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
        try:
            os.write(fd, payload.encode("utf-8"))
            os.fsync(fd)
        finally:
            os.close(fd)
        os.replace(tmp, self._store_path)


class MacWakeLock:
    """Holds a macOS idle-sleep assertion (`caffeinate -i`) while the local voice server is enabled."""

    def __init__(self) -> None:
        self._proc: subprocess.Popen[bytes] | None = None

    def start(self) -> bool:
        if self._proc is not None and self._proc.poll() is None:
            return True
        caffeinate = shutil.which("caffeinate")
        if not caffeinate:
            return False
        try:
            self._proc = subprocess.Popen(
                [caffeinate, "-i", "-w", str(os.getpid())],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
            )
            return True
        except OSError:
            self._proc = None
            return False

    def stop(self) -> None:
        if self._proc is not None:
            try:
                self._proc.terminate()
                self._proc.wait(timeout=1.0)
            except Exception:
                try:
                    self._proc.kill()
                except Exception:
                    pass
            self._proc = None

    def __enter__(self) -> MacWakeLock:
        self.start()
        return self

    def __exit__(self, *_: object) -> None:
        self.stop()
