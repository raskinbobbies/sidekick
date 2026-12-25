# Sidekick Voice & iPhone Bridge Architecture

## 1. Purpose, Constraints & Target Environment

Sidekick enables hands-free, conversational management of T3 Code threads while gaming on Windows—without Alt-Tabbing, stealing game focus, or running an elevated input-monitoring helper.

### User Setup & Constraints (v1)
- **Gaming PC (Windows 11, x64):** Runs MapleStory (often elevated under Nexon Game Security / BlackCipher), T3 Code desktop on a secondary monitor, and **desktop speakers (no headset)**. Runs `Sidekick.exe` as a **standard unprivileged user** (`net10.0-windows`, requiring no runtime install beyond `.NET 10 Desktop Runtime`).
- **Mac (`JK M5`, Apple M5, 16 GB unified memory):** Used for Xcode 27 / Swift development and hosts the **Local Voice Server** over home Wi-Fi so local AI adds **0% compute load** to the gaming PC.
- **iPhone:** Sits on a desk stand as a live voice terminal (native Swift app, speakerphone + hardware echo cancellation).
  - **iOS Signing Strategy:** Free Personal Team Xcode builds expire after **7 days** (3-app sideload cap). v1 development runs via Xcode direct install on JK M5; for permanent daily use without weekly re-signing, deploy via a paid Apple Developer account ($99/yr personal TestFlight / 1-year provisioning) or an automated local re-signer (e.g., SideStore). This choice does not affect app code.
- **Network:** Home Wi-Fi **Private** LAN only for v1 (no cloud relay; Tailscale/remote access is out of scope for v1).
- **T3 Scope:** Controls the **Windows T3 instance** for v1 (which already exposes linked environments/threads as needed).
- **No elevated runtime helper:** Phone control replaces `helper/Sidekick.Input.csproj` completely. Accepting inbound LAN connections on Windows does require a **one-time elevated Windows Defender Firewall setup step** (Section 3.1); `Sidekick.exe` itself never runs elevated.
- **Dual Voice AI:** Both **Local M5 Voice AI** ($0 API cost, private, on JK M5) and **Cloud Voice AI** (OpenAI Realtime over WebSocket) share the exact same iPhone `AVAudioEngine` capture/AEC graph, UI, tool layer, and safety gate.

---

## 2. System Topology

```text
                       iPhone (Native Swift App, ios/)
  ┌──────────────────────────────────────────────────────────────────────┐
  │  Single AVAudioEngine Graph (setVoiceProcessingEnabled(true) + AEC)  │
  │  Listening Modes: Tap-to-Talk | Adaptive VAD | Wake-Window (M1c)     │
  │  Docked Foreground UI (idle-timer off) + Optional Locked-Screen Mode │
  │  Shared Call UI, Thread View, Alert Queue, Quiet Mode, Safety Gate   │
  ├───────────────────────────────┬──────────────────────────────────────┤
  │  SidekickVoiceEngine protocol │  SidekickBridgeClient (Network.fw)   │
  │  ├─ LocalM5VoiceEngine (WSS)  │  Leaf-DER Cert Pin + mDNS Re-resolve │
  │  └─ CloudRealtimeEngine (WSS) │                  │                   │
  └───────────────┬───────────────┘                  │ LAN TLS (Pinned)  │
                  │                                  ▼                   │
       ┌──────────┴──────────┐       Windows PC (Sidekick Bridge, src/)  │
       ▼                     ▼       • Pure .NET 10 BCL TcpListener/TLS  │
  JK M5 Mac (local-voice/)  OpenAI   • One-time Private Firewall rule    │
  • Pinned TLS WSS (LAN)    Realtime • QR Pairing + Device Token Auth    │
  • Single GPU worker queue (WSS)    • SwitchCoordinator (focus-safe)    │
  • Silero VAD                       • Read-only T3 MCP (explicit auth)  │
  • Parakeet MLX STT                 • Multi-event Attention Stream      │
  • Qwen3-4B-MLX-4bit (no-think)     • Rate-limited Ephemeral Tokens     │
  • Kokoro-82M Streaming TTS         • M3 prepare/commit (off in M1/M2)  │
  • Zero T3 credentials
```

### Key Architectural Invariant: Single Trust Anchor
- Only the **iPhone ↔ Windows Sidekick Bridge** link holds access to T3 tools and desktop view switching.
- Neither **JK M5 (Local Voice Server)** nor **OpenAI Realtime (Cloud)** ever holds T3 credentials or connects directly to the Windows Bridge.
- When either voice engine emits a tool call, the **iPhone** validates it against local policy, forwards allowed calls to the **Windows Bridge**, and returns bounded, untrusted-framed output back to the voice engine.

---

## 3. Windows Sidekick LAN Bridge (`src/Bridge/`)

### 3.1 Unprivileged Runtime, Firewall Prerequisite & Focus-Safe Serialization
- **Pure .NET 10 BCL Transport:** Uses `TcpListener` + `SslStream` + minimal HTTP/1.1 upgrade handler + `WebSocket.CreateFromStream`. Avoids `HttpListener` (`netsh` URLACL/SSLCERT) and avoids `Microsoft.AspNetCore.App` (not bundled in `.NET 10 Desktop Runtime`).
- **Windows Defender Firewall (One-Time Setup):** Binding a fixed TCP port below Windows' dynamic ephemeral range (`49152–65535`, avoiding Hyper-V/WSL2/Docker reserved port blocks)—default **`43847`**, configurable in `1024–49151`—needs no elevation, **but Windows 11 blocks inbound LAN TCP connections by default**, and dismissing or answering the standard-user Windows Security Alert creates persistent block rules.
  - Sidekick therefore provides an explicit **Setup LAN Firewall Rule…** action (run once outside a game, via a short elevated `netsh advfirewall` command scoped strictly to: current `Sidekick.exe` path, TCP port `43847`, **`Private` profile only**, remote address `LocalSubnet`).
  - `Sidekick.exe` itself always runs unelevated.
  - Before starting the listener, Sidekick inspects Windows Firewall rule state, port availability, and active network profile, surfacing specific diagnostics in UI: **`Firewall rule missing`**, **`Block rule exists for Sidekick.exe`**, **`Port unavailable`**, or **`Network profile is Public (switch to Private)`**. The Bridge never auto-starts for the first time while a game is focused.
  - **Defense-in-depth peer check:** Every accepted TCP socket verifies `RemoteEndPoint` is RFC1918 / link-local / loopback (acknowledging that `Private` firewall profile + authenticated pairing—not IP filtering alone—protects on public Wi-Fi).
- **Focus-Safe `SwitchCoordinator` (fixes existing `src/Sidebar.cs` & `src/Threads.cs` gaps):**
  - The Bridge **never** calls `Sidebar.Switch` directly. All UI Automation callers—overlay F9/F10, auto-follow, `ObserveAsync()` snapshots, and the LAN Bridge—go through a single **`SwitchCoordinator`** serialized by `SemaphoreSlim(1, 1)`.
  - `SwitchCoordinator` owns:
    1. **Safe `Sidebar.IsForeground()` rewrite:** Fixes `src/Sidebar.cs:56-62`, which currently calls `Process.GetProcessById(pid)` / `p.ProcessName` on the foreground window (risking uncaught `Win32Exception` or false `true` when elevated/BlackCipher-protected MapleStory is foreground). Instead, compare `GetWindowThreadProcessId(GetForegroundWindow(), out int pid)` against the PID set of unprivileged `T3 Code` / `T3 Code (Beta)` processes—never opening the game process handle.
    2. **Pre-invoke foreground preflight (Bridge & auto-follow only):** Refuses to invoke UIA if T3 is already foreground (`t3_foreground`) for **Bridge and auto-follow** requests before calling `InvokePattern.Invoke()`. Manual overlay F9/F10 and overlay arrows continue working when T3 is already foreground (existing `before != window` behavior in `src/Sidebar.cs:155`).
    3. **Unified `backgroundBlocked` latch & explicit reset:** If `FocusChangedException` detects a post-invoke focus steal, `backgroundBlocked` pauses **all** callers (overlay, follow, and Bridge) and surfaces a clear **Resume switching** button in Sidekick UI so recovery does not require an app restart.
    4. **Dispatcher-confined state commits:** Run UI Automation (`Sidebar.Snapshot` / `Sidebar.Switch`) off-thread under the semaphore, then **commit `sidebar`, `rows`, `revision`, and `FollowPolicy` on the WPF `Dispatcher` before releasing the semaphore** (keeping `FollowPolicy` single-threaded and routing `ObserveAsync()` commits through the same revision check).
    5. **Typed results:** Returns `switched`, `already_active`, `busy`, `t3_foreground`, `focus_blocked`, `ambiguous`, `not_visible`, or `sidebar_offline`.

### 3.2 TLS Certificate Pinning, QR Pairing, Hardening & DHCP Resilience
- **Windows SChannel-Safe Certificate Storage:**
  - On first Bridge setup, generate an ECDSA P-256 self-signed X.509 certificate valid for 2 years, export to PKCS#12 (`%LOCALAPPDATA%\Sidekick\bridge-cert.pfx`) encrypted with a random password stored via Windows DPAPI (`CurrentUser`), and load it via `X509CertificateLoader.LoadPkcs12FromFile(path, pwd, X509KeyStorageFlags.UserKeySet)`. Never pass bare `CreateSelfSigned()` or `EphemeralKeySet` certs to Windows `SslStream` (SChannel rejects ephemeral private keys). Rotating the certificate explicitly deletes the old key container.
- **Cross-Platform Pinning Digest (Leaf X.509 DER SHA-256):**
  - Pin **`SHA-256(leafCert.RawData)`** on .NET ↔ **`SHA-256(SecCertificateCopyData(cert))`** on iOS. Using the full leaf DER avoids the .NET 91-byte P-256 SPKI vs. iOS 65-byte raw EC point mismatch.
- **iOS TLS & Local Network Client:**
  - Use Apple **Network.framework** (`NWConnection` + `NWProtocolTLS` + `sec_protocol_options_set_verify_block`) to enforce exact leaf-DER SHA-256 matching without tripping ATS self-signed restrictions or installing a custom root CA.
  - Declare `NSLocalNetworkUsageDescription` and `NSBonjourServices` (`_sidekick._tcp`) in `Info.plist`, with an explicit denied-permission recovery screen linking to iOS Settings.
- **Pure-Managed QR Pairing:**
  - Uses a pinned, **pure-managed** QR encoder NuGet package (zero native DLLs, fully compatible with `PublishSingleFile=true` in `scripts/package.ps1`).
  - Clicking **Pair iPhone** creates a single-use 256-bit `code` (valid 90 s, max 5 failed attempts across all peers before invalidation) and renders:
    ```text
    sidekick://pair?v=1&id=<bridgeId>&host=<lan-ipv4>&port=<port>&cert=<sha256-der-hex>&code=<base64url>&exp=<unix-sec>
    ```
  - `POST /pair` exchanges `{ code, deviceName }` for `{ deviceId, token }` (256-bit random bearer token).
  - iPhone stores `{ bridgeId, host, port, certPin, deviceId, token }` in **iOS Keychain** (`kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`).
  - Windows stores only `{ deviceId, deviceName, sha256(token), createdAt, lastSeen }` in `%LOCALAPPDATA%\Sidekick\devices.json`. Token verification uses `CryptographicOperations.FixedTimeEquals`.
- **DHCP IP Drift Recovery (Native Windows mDNS):**
  - Windows Bridge advertises `_sidekick._tcp.local` via Windows native **`DnsServiceRegister`** (`dnsapi.dll` P/Invoke), so Windows' built-in DNS Client service (`dnscache`) answers under Windows' existing mDNS rule—requiring no managed UDP `5353` socket inside `Sidekick.exe`, no extra UDP firewall rule, and no Security Alert dialog. Advertisement carries `id=<bridgeId>` and `port=<port>`. If the saved IPv4 fails to connect, iPhone re-resolves the IP via Bonjour (or allows editing the host IP in Settings) while keeping the pinned `certPin` immutable—no re-pairing needed after DHCP changes.
- **Pre-Auth & HTTP/WSS Bounds:**
  - Authentication uses `Authorization: Bearer <token>` on WebSocket upgrade (never query-string tokens).
  - Hard limits enforced before authentication: **5 s** TLS + HTTP header deadline, **8 KB** max HTTP header size, **64 KB** max WebSocket frame payload, **max 4** concurrent sockets (max 2 pre-auth), plus WebSocket **15 s ping / 10 s pong liveness timeout** so half-open Wi-Fi sockets close promptly and never exhaust the socket cap. Slow or oversized unauthenticated sockets are dropped without affecting an already-paired iPhone.
  - Revoking a device in Windows UI deletes its hash, sends a `bridge.revoked` control frame, and closes its WebSocket immediately.

### 3.3 Thread Identity, Read Model & T3 OAuth Boundaries
Fixes current limitations in `src/Sidebar.cs`, `src/Threads.cs`, and `src/T3Monitor.cs`:
- **Non-Reused Opaque Handles:** Rather than exposing fragile newline-delimited `Project + "\n" + Title` keys (`src/Sidebar.cs:13`) to voice LLMs, the Bridge issues opaque handles (`<bridgeEpoch>-h1`, `<bridgeEpoch>-h2`, ...) mapped server-side to `{ environmentId?, threadId?, sidebarKey?, title, project }`. Handles are monotonically issued, **never reused within a Bridge process**, and handles from an earlier `bridgeEpoch` are rejected cleanly (`stale_handle`). Ambiguous sidebar-to-catalog joins are refused (`ambiguous`).
- **Complete Catalog Join, Status Freshness & Off-Poll Refresh:**
  - Update `Merge()` (`src/Threads.cs:144`) to attach `Id`/`EnvironmentId`/`Run` from `catalog` onto **all** uniquely-matched sidebar rows while **keeping live 3 s UIA `s.Status` authoritative on unpinned rows** (`s with { Id = c.Id, EnvironmentId = c.EnvironmentId, Run = c.Run }`). Do not let a catalog-only `Run` change emit a duplicate alert, and migrate `Attention.Observe` baseline keys cleanly when a row gains or loses an `EnvironmentId/Id` identity on MCP connect/disconnect.
  - Run the 30 s MCP catalog refresh on a separate background loop *outside* `ObserveAsync()` (plus on-demand refresh on handle miss) so slow MCP calls never stall 3 s sidebar polling or the ~5 s M2 alert target.
- **Bounded Message Reading:** Add `T3Monitor.ReadThreadAsync(threadId, maxMessages, maxChars, ct)` (replacing the `maxCharsPerItem = 1` status-only check in `src/T3Monitor.cs:128`). Truncates code diffs/logs cleanly before returning.
- **Transient Error vs. OAuth Revocation:**
  - Separate transient timeouts/network glitches (exponential backoff, mark catalog stale, keep OAuth session alive) from auth revocation—classifying both HTTP `401` and `T3Monitor`'s single-shot re-auth callback exception (`InvalidOperationException("Reconnect in settings.")` in `src/T3Monitor.cs:40-44`) as revoked (immediately clear cached thread text, return `t3_read_disconnected`, never trigger a browser OAuth popup from a remote request).
  - **Strict CLI isolation:** `src/Bridge/` has **zero references** to `Probe.Query` or `Discussion`. (The existing user-opted local linked-discussion feature in `src/Attention.cs:88,97` remains strictly separate and is never invoked as a Bridge fallback.)

### 3.4 Cloud OpenAI Realtime Token Minting & Egress Consent
*(All Cloud token minting, rate limits, egress consent, and their acceptance tests ship together with `CloudRealtimeVoiceEngine` in whichever milestone Cloud lands—M1b or M1c.)*
- **Opt-In & DPAPI Scope:** Disabled by default. When enabled, Windows stores the user's OpenAI API key via DPAPI `CurrentUser` (UI warns about same-user DPAPI scope and recommends a spend-capped OpenAI project key).
- **Explicit Cloud Data-Egress Consent:** Separate opt-in toggle (**"Allow sending thread contents to OpenAI"**—off by default, optionally scoped per project). `read_thread` requests declare consumer mode (`ui` | `local_voice` | `cloud_voice`, enforced alongside the Bridge connection's declared engine mode): without consent, only `cloud_voice` reads return `cloud_egress_disabled` (local iPhone UI and Local M5 reads remain unaffected).
- **Token Endpoint Hardening (`POST /realtime/session`):**
  - Realtime model ID is **configurable** (default validated against OpenAI's API in M0 rather than hardcoded blindly).
  - Explicitly passes `expires_after: { anchor: "created_at", seconds: 60 }` (never relying on OpenAI's 600 s default).
  - Enforces per-device mint rate limiting (**max 5 mints / 10 min**) plus a **Bridge-WSS-lifecycle session lease** (replace-prior semantics; automatically released on explicit session end, Bridge WSS disconnect/liveness timeout, or lease TTL so an iPhone crash can never lock out future Cloud sessions).
  - **Revocation behavior:** Because an active OpenAI Realtime session outlives its client secret (and clients can send `session.update`), revoking a device on Windows sends `bridge.revoked`, causing a normal iPhone client to tear down its Cloud session immediately. (Residual risk documented: a compromised phone could continue an already-open Cloud session until OpenAI's max session duration.)

---

## 4. Dual Voice AI Design (`SidekickVoiceEngine`)

### 4.1 Unified iPhone Audio Graph & Engine Protocol
Both `LocalM5VoiceEngine` and `CloudRealtimeVoiceEngine` share **one single `AVAudioEngine` capture/playback graph** on iPhone so there is never a dual-owner microphone conflict:
- Configure `AVAudioSession` (`.playAndRecord`, mode `.voiceChat`, options `[.defaultToSpeaker, .allowBluetoothHFP]`) and explicitly enable **`inputNode.setVoiceProcessingEnabled(true)`** while `AVAudioEngine` is stopped (required for Apple hardware AEC in `AVAudioEngine`).
- Capture 16 kHz / 24 kHz PCM16 frames once, pass through the shared room-noise / Wake-Window gate, and stream outbound PCM16 to the active engine.

```swift
protocol SidekickVoiceEngine: AnyObject {
    var state: AsyncStream<VoiceEngineState> { get }
    var events: AsyncStream<VoiceEngineEvent> { get }

    func connect(config: VoiceSessionConfig) async throws
    func disconnect() async
    func sendAudioPCM(_ buffer: Data) async
    func interrupt() async
    func injectSystemNotice(_ notice: ProactiveNotice) async
    func submitToolResult(callId: String, jsonPayload: String) async
}
```
When a tool call dispatches to Windows, the iPhone immediately plays a subtle **local acoustic earcon** (short soft chime, <150 ms) so multi-hop tool latency never feels like dead air.

### 4.2 Engine A: Local M5 Mac Voice Server (`local-voice/`)
Engineered specifically for **JK M5 (Apple M5, 16 GB unified memory)** on the same home Wi-Fi:
- **Zero Windows gaming load:** Runs entirely on JK M5; holds Mac wake lock (`caffeinate -i` / `IOPMAssertionCreateWithName`) **whenever the local voice server is enabled** (not only after a client connects, so an idle Mac stays reachable before first connect).
- **16 GB Unified Memory Budget (target ≤ 7.5 GB peak physical footprint with Xcode open):**
  | Stage | Default Profile (16 GB M5) | Approx. Footprint | Target Stage Latency |
  |---|---|---|---|
  | VAD & Endpointing | Silero VAD (CPU) | ~20 MB | <10 ms compute (+ 350–500 ms silence tail) |
  | Speech-to-Text | `parakeet-tdt-0.6b-v2` (MLX) | ~0.6–0.9 GB | 60–180 ms |
  | Conversational LLM | `Qwen3-4B-MLX-4bit` (`enable_thinking=False` mandatory) | ~2.5–3.2 GB | 120–250 ms TTFT (+ first-sentence gen w/ ~4k context & tool schemas) |
  | Streaming TTS | `Kokoro-82M` (MLX), sentence-chunked 24 kHz PCM | ~0.3–0.5 GB | 150–250 ms first chunk |
  - Enforces **`mx.set_cache_limit(512 * 1024 * 1024)`** (512 MB–1 GB) to prevent unbounded MLX Metal cache growth; reserves 8B models only as an opt-in profile when Xcode is closed.
  - **`enable_thinking=False` is mandatory** and asserted in unit tests (zero `<think>` tokens emitted).
- **Single-Owner Metal GPU Worker Queue:**
  - Serializes STT, LLM, and Kokoro TTS inference on a single GPU worker loop to avoid Metal command-buffer contention.
  - Every turn has a monotonic `turnId`. On barge-in, **iPhone immediately flushes its local playback node and bumps `turnId` (target <150 ms time-to-silence on iPhone)** while sending `client.interrupt` so JK M5 cancels at the next LLM token / TTS chunk boundary and drops stale queued frames.
- **Context Bounding & Incremental KV Prompt Caching:** Rolling window of last 10 turns + compact summary (capped at ~4k tokens) backed by a **persistent MLX `prompt_cache`** (`make_prompt_cache` / `trim_prompt_cache`, aligning the cached prefix before Qwen3's next-user-turn boundary so prior `<think>`-stripped turns don't invalidate the prefix). M0 Spike 3 confirmed this cuts 2.6k-token TTFT by ~25× (from ~2.15 s uncached to ~87 ms cached).
- **Security:** Uses the **same pinned leaf-DER TLS + QR pairing + bearer token + Bonjour re-resolution** scheme as the Windows Bridge. Holds zero T3 or OpenAI credentials.

### 4.3 Engine B: Cloud OpenAI Realtime (`CloudRealtimeVoiceEngine`)
- **Primary Transport — OpenAI Realtime WebSocket (`wss://api.openai.com/v1/realtime`):**
  - Promoted to primary Cloud transport so it plugs directly into the shared `AVAudioEngine` (`setVoiceProcessingEnabled(true)`) graph, allowing local room-noise gating, shared earcons, and zero idle audio billing outside active listening windows.
  - Streams PCM16 audio frames and tool events over WebSocket using the short-lived ephemeral token minted by the Windows Bridge.
  - *(WebRTC via `stasel/WebRTC` remains an optional future comparison if WebSocket latency/jitter proves insufficient on home Wi-Fi.)*

---

## 5. iPhone Audio, MapleStory Speaker Bleed & Lifecycle

Because MapleStory plays through **PC desktop speakers (no headset)** while Sidekick plays from the **iPhone speakerphone**:

1. **Hardware AEC Scope:** `AVAudioEngine` + `setVoiceProcessingEnabled(true)` cancels the *iPhone's own* TTS playback, **not** external MapleStory audio from PC speakers.
2. **Listening Modes (Phased Safely):**
   - **Tap-to-Talk (M1b default for loud speakers):** Large desk-stand touch target (and optional iPhone Action Button shortcut). Guarantees 0 false triggers during loud boss fights.
   - **Adaptive VAD / Always-On (M1b):** Configurable energy floor + VAD threshold for quieter game audio.
   - **Wake-Window KWS (M1c dedicated acoustic feature):** On-device **Sherpa-ONNX KWS (CoreML)** or **openWakeWord (CoreML)** running on the shared `AVAudioEngine` tap listens for *"Sidekick"* and opens an active turn window for 20 s, **hard-capped at 45 s maximum** regardless of ongoing VAD so MapleStory BGM can never keep the window stuck open indefinitely.
3. **Foreground Docked vs. Locked-Screen Operation:**
   - **v1 Primary Mode:** Docked foreground UI with `UIApplication.shared.isIdleTimerDisabled = true` and a dim OLED desk-stand display—avoids iOS background recording suspension completely.
   - **Locked-Screen Mode (Explicitly Tested Secondary Mode):** Declares `UIBackgroundModes: ["audio"]` + runs a **zero-buffer RMS watchdog** (detects iOS silent-zero capture stalls) and handles `AVAudioSession.interruptionNotification` (phone calls, Siri, alarms). If iOS refuses background recording restart after an interruption, surfaces a clear **`Tap to resume`** local notification / banner instead of failing silently.

---

## 6. Bridge Tool Contracts & Safety Boundaries

### 6.1 M1 & M2 Tool Surface (Read-Only + Focus-Safe Desktop Switch)

| Tool | Windows Requirement | Behavior & Bounds |
|---|---|---|
| `list_threads(filter?, attentionOnly?)` | `SwitchCoordinator` snapshot (+ optional MCP catalog) | Returns up to 25 items: `{ handle, title, project, status, active, pinned, needsAttention, visibleInSidebar }`. Opaque handles (`t1`, `t2`, ...), no message bodies. |
| `read_thread(handle, consumerMode, maxMessages=3, maxChars=1200)` | Explicit Read-Only T3 MCP (+ Cloud consent when `consumerMode == cloud_voice`) | Resolves non-reused handle to `threadId`, calls `T3Monitor.ReadThreadAsync`, strips/truncates large diffs/logs, wraps text in `<untrusted_thread_content>`. |
| `switch_desktop_thread(handle)` | `SwitchCoordinator` | Resolves handle → calls serialized `SwitchCoordinator.SwitchAsync(handle, ct)`. Returns typed status (`switched`, `t3_foreground`, `focus_blocked`, `ambiguous`, `not_visible`, `stale_handle`, etc.). |
| `set_quiet_mode(minutes, turnId)` | Local Bridge + iPhone Voice Gate | Clamped to `0–60` minutes. iPhone voice gate blocks calling `set_quiet_mode` in the same `turnId` as `read_thread` (mitigates prompt-injected alert silencing). Urgent alerts still appear visually on screen. |

### 6.2 Prompt-Injection Isolation
- Every `read_thread` payload is framed inside `<untrusted_thread_content>...</untrusted_thread_content>` with system instructions treating thread text strictly as data.
- In **M1 and M2**, the Bridge exposes **zero write endpoints**, and `set_quiet_mode` cannot be chained inside a `read_thread` turn.

### 6.3 M3 Write Safety Gate (Disabled Until Contract Probe Passes)
M3 write tools (`send_message`, `answer_question`) remain unimplemented/disabled until a live T3 contract probe verifies exact MCP write scopes, queue/question semantics, and revocation. Protocol reserved now:
1. **Bridge-Owned Two-Phase `prepare` / `commit`:**
   - Voice model may only call `prepare_write(handle, kind, draftText <= 240 chars)`—it has **no `commit` tool** and can never confirm its own proposal.
   - Windows Bridge reads current target thread state (`latestRunId`, `waitingForInput`, `pendingRequestId`, `pendingQuestionHash`, `archived`) and returns `{ commitNonce, title, project, draftText }` where the single-use cryptographic `commitNonce` is bound server-side to `{ deviceId, bridgeEpoch, threadId, expectedRunId, pendingRequestId?, pendingQuestionHash?, sha256(draftText) }` (detecting question A replaced by question B even when count stays `1`). Only one prepared action per device may be active at a time.
2. **Deterministic On-Device Readback & Out-of-Band Confirmation:**
   - iPhone renders **both the destination thread (`title` + `project`) and the exact draft text** on screen, and speaks both via **`AVSpeechSynthesizer.write(_:toBufferCallback:)`** fed into the shared `AVAudioEngine` player node (preserving engine AEC and avoiding iOS `AVSpeechSynthesizer.speak()` audio-graph conflicts; never spoken by the voice LLM).
   - Bridge enforces a **hard 60 s server ceiling** on `commitNonce` from `prepare_write`; when readback ends, iPhone sends `readback_complete` to start a **20-second confirmation window** (capped by the 60 s ceiling).
   - **M3a (First Write Release): Tap-to-Confirm only** on the iPhone screen—emitting `commit(commitNonce)` out-of-band from the voice engine.
   - **M3b (Optional Hands-Free Confirmation):** Only added if verified with an **independent on-device recognizer** (completely separate from the voice LLM) listening during a fresh post-readback window for an exact allowlisted confirmation phrase, while keeping tap-only for high-risk tool/shell approvals.
3. **Precondition Re-Check & Crash-Safe Idempotency:**
   - On `commit(commitNonce)`, Bridge validates the nonce, re-reads thread state, and aborts with `precondition_failed` if state drifted. *(Residual check-then-send race is explicitly documented unless T3 exposes a server-side compare-and-send precondition.)*
   - Before dispatch, Bridge passes `operationId` as T3's `clientRequestId` and writes `{ operationId, threadId, timestamp, sha256(draft) }` (no plaintext draft) to `%LOCALAPPDATA%\Sidekick\pending-ops.json` using `FileStream.Flush(flushToDisk: true)` followed by atomic rename. On crash/restart, unresolved markers flag `Delivery uncertain` and block automatic resend until reconciled.

---

## 7. Repository Layout & CI

Existing Windows build & tests remain fast and green; macOS CI is added for Swift and Python tests:

```text
Sidekick/
├── docs/VOICE_ARCHITECTURE.md   # This specification
├── src/                         # Existing Windows WPF app
│   ├── SwitchCoordinator.cs     # New: serialized focus-safe switch & foreground preflight
│   └── Bridge/                  # New: non-admin BCL TLS/WSS Bridge + QR pairing + T3 adapter
├── tests/                       # Existing xUnit tests + Bridge/Coordinator/pin-vector tests
├── helper/                      # Existing optional helper (not used for phone mode)
├── local-voice/                 # New: JK M5 Python/MLX server + unit tests
└── ios/                         # New: Native Swift iPhone app (Xcode project + SwiftPM tests)
```

`.github/workflows/ci.yml`:
- Keep `windows-latest` job (`dotnet test` + `scripts/package.ps1`).
- Add `macos-latest` job for `ios/` SwiftPM unit tests and `local-voice/` Python unit tests (excluding large MLX weights via mocks).

---

## 8. Phased Milestones & Verification Criteria

### Milestone 0 — De-Risking Spikes (Before Full M1 Build)
Four small, throwaway/focused validation spikes to retire every platform unknown first:
1. **Windows Firewall + Native `DnsServiceRegister` + SChannel PFX + iOS Network.framework Pin Spike:** Verify clean Windows 11 standard-user firewall setup on port `43847`, `DnsServiceRegister` Bonjour discovery without UDP `5353` prompts, `LoadPkcs12FromFile(UserKeySet)` TLS handshake, shared leaf-DER SHA-256 test vector, and physical iPhone reconnect across Bridge restart and DHCP IP change.
2. **iOS Audio & MapleStory Speaker Spike:** Verify `AVAudioEngine` with `setVoiceProcessingEnabled(true)` on physical iPhone beside desktop speakers playing recorded MapleStory audio at measured room dB; measure echo return / false barge-in per assistant turn, locked-screen zero-buffer watchdog, and interruption recovery (call/Siri/alarm), and establish concrete numeric pass/fail thresholds (missed wakes, false wakes/hour, false interruptions/turn) for v1 hands-free mode.
3. **JK M5 MLX Benchmark Spike:** Run `parakeet-tdt-0.6b-v2` + `Qwen3-4B-MLX-4bit` (`enable_thinking=False`) + `Kokoro-82M` on JK M5 with Xcode open for 60 minutes using a **full ~4k-token prompt + tool schemas**. Measure peak **physical footprint** (`phys_footprint`) + swap (target ≤ 7.5 GB, zero swap thrashing), 0 `<think>` tokens, ≥95% tool/argument accuracy on a 20-command fixed suite, <150 ms time-to-silence on iPhone interrupt, and p50/p95 latency explicitly reporting both VAD silence tail (350–500 ms) and compute/generation split by no-tool vs. tool turns.
4. **OpenAI Realtime WebSocket Probe:** Verify current model ID, `expires_after.seconds = 60`, PCM16 audio turn, and tool round-trip over `wss://api.openai.com/v1/realtime`.

### Milestone 1a — Windows Bridge + Thin iPhone Control Client
- **Scope:** `SwitchCoordinator` (with Dispatcher-confined state commits & `ObserveAsync` routing), fixed `Sidebar.IsForeground()`, non-reused epoch-scoped handles, `T3Monitor.ReadThreadAsync` + off-poll catalog refresh, pure-managed QR pairing, hardened BCL TLS/WSS Bridge (port `43847` + `DnsServiceRegister` + ping/pong liveness), and a thin Swift iPhone app (QR pair, Bonjour re-resolve, thread list/read, tap-to-switch).
- **Acceptance Criteria:**
  - 100 remote switches interleaved with F9 and auto-follow record **0 `EVENT_SYSTEM_FOREGROUND` steals** via `SetWinEventHook` (with `Sidekick.Input.exe` stopped).
  - Unit tests cover: T3 foreground = 0 UIA `Invoke` calls for Bridge and auto-follow (while F9/F10 still switch when T3 is foreground); `Sidebar.IsForeground()` returns `false` without throwing on inaccessible/elevated PID; `focus_blocked` applies to all callers and clears cleanly; non-reused handles & `stale_handle` rejection; duplicate titles & post-connect threads; transient timeout recovers without OAuth; `401` and single-shot re-auth callback exception clear cache with 0 `Probe.Query` calls.
  - Security tests cover: expired QR, >5 bad pairing attempts, wrong leaf-DER cert rejected, oversized headers / stalled TLS handshake dropped without impacting paired phone, query-string token rejected, revoked device disconnected immediately.
  - Windows CI (`dotnet test` + single-file packaging with scannable QR) passes.

### Milestone 1b — Shared Audio Pipeline + First Voice Engine
- **Scope:** Unified `AVAudioEngine` (`setVoiceProcessingEnabled(true)`), docked foreground call UI + earcons, Tap-to-Talk & Adaptive VAD, and whichever voice engine wins M0 (defaulting to **Local M5** if M0 meets latency/accuracy/memory gates, otherwise **Cloud OpenAI Realtime WS**—with Cloud token minting, rate limits, lease, and egress-consent toggle shipping alongside Cloud in whichever milestone it lands).
- **Acceptance Criteria:**
  - End-to-end latency from end-of-speech (explicitly reporting VAD silence tail + compute separately) to first audio byte: **< 1.5 s p95** (no-tool turns), **< 2.8 s p95** (tool turns, with <150 ms local earcon on dispatch).
  - Physical iPhone test over recorded MapleStory speakers meets M0-calibrated thresholds for false interruptions per assistant turn and missed utterances, with <1% Windows CPU delta.

### Milestone 1c — Second Voice Engine + Hands-Free Wake-Window KWS
- **Scope:** Plug in the second `SidekickVoiceEngine` behind a single Settings toggle for live A/B testing (shipping Cloud token minting, rate limits, lease, and egress consent if Cloud lands here) + on-device Sherpa-ONNX / openWakeWord KWS Wake-Window with 45 s hard cap.
- **Acceptance Criteria:**
  - Without Cloud egress consent, 0 thread bodies leave the LAN in `cloud_voice` mode (while local UI / Local M5 reads still work).
  - Unused Cloud client secret expires after configured TTL; Bridge device revocation tears down normal client's Cloud session.
  - **v1 Hands-Free Exit Gate:** At least one hands-free listening mode (Adaptive VAD or Wake-Window KWS) passes the M0-calibrated numeric thresholds for missed wakes (%), false wakes/hour, false interruptions/turn, and 0 stuck windows over 60 min of MapleStory audio.

### Milestone 2 — Proactive Alerts & Quiet Mode
- **Scope:** Refactor `Attention.Observe` (`src/Attention.cs:40-58`) to return **all** transitions per poll with unique `eventId`s; stream over Bridge WSS; coalesce bursts on iPhone into one non-interrupting spoken digest; enforce clamped `set_quiet_mode` (0–60 min, blocked inside `read_thread` turns).
- **Acceptance Criteria:**
  - Delivery latency matches polling reality: **~5 s** for sidebar rows, **~12 s** for pinned MCP rows; 5 simultaneous transitions produce 5 `eventId`s and 1 concise spoken digest; never interrupts active user speech.

### Milestone 3 — Contract Probe & `prepare`/`commit` Write Gate
- **Scope:** Live T3 write/question contract probe; Bridge-owned `prepare`/`commit` with single-use bound `commitNonce`, `clientRequestId`, and flushed `pending-ops.json`; iPhone deterministic `AVSpeechSynthesizer` readback + Tap-to-Confirm (M3a) and optional independent on-device spoken confirm (M3b).
- **Acceptance Criteria:**
  - Forged voice-engine transcripts, prompt-injected thread text, and speaker audio saying "yes" yield **0 commits**.
  - Altered draft, replayed nonce, expired post-readback window, or pre-dispatch state drift is rejected cleanly.
  - Process kill before receipt yields **0 resends** and surfaces `Delivery uncertain` on restart.
