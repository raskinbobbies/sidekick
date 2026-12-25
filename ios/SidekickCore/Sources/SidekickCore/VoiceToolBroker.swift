import Foundation

/// Minimal protocol implemented by `SidekickBridgeClient` (and fakes in unit tests)
/// so `VoiceToolBroker` can execute iPhone-side tool calls cleanly.
public protocol SidekickBridgeToolExecutor: Sendable {
    func listThreads(filter: String?, attentionOnly: Bool) async throws -> [SidekickThread]
    func readThread(handle: String, consumerMode: String, maxMessages: Int, maxChars: Int) async throws -> SidekickThreadDetail
    func switchDesktopThread(handle: String) async throws -> SwitchThreadResponse
    func setQuietMode(minutes: Int) async throws
}

extension SidekickBridgeClient: SidekickBridgeToolExecutor {}

/// Single-Trust-Anchor tool broker running on the iPhone.
/// Receives tool calls from ANY `SidekickVoiceEngine`, enforces per-turn safety guards
/// (e.g., blocking `set_quiet_mode` in the same `turnId` as `read_thread`), executes
/// allowed read/switch calls against the paired Windows Bridge, and returns JSON payloads.
public actor VoiceToolBroker {
    private let bridge: any SidekickBridgeToolExecutor
    private var readThreadTurns: Set<UInt64> = []

    public init(bridge: any SidekickBridgeToolExecutor) {
        self.bridge = bridge
    }

    public func resetTurnGuards() {
        readThreadTurns.removeAll()
    }

    public func execute(call: VoiceToolCall, consumerMode: VoiceEngineKind) async -> String {
        let rawObj = (try? JSONSerialization.jsonObject(with: Data(call.rawArgumentsJSON.utf8)) as? [String: Any]) ?? [:]

        switch call.name {
        case "list_threads":
            let filter = rawObj["filter"] as? String
            let attentionOnly = (rawObj["attentionOnly"] as? Bool) ?? false
            do {
                let threads = try await bridge.listThreads(filter: filter, attentionOnly: attentionOnly)
                return encodeJSON(["ok": true, "threads": threads.map { t in
                    [
                        "handle": t.handle,
                        "title": t.title,
                        "project": t.project,
                        "status": t.status,
                        "active": t.active,
                        "pinned": t.pinned,
                        "needsAttention": t.needsAttention,
                        "visibleInSidebar": t.visibleInSidebar,
                    ] as [String: Any]
                }])
            } catch {
                return encodeJSON(["ok": false, "error": error.localizedDescription])
            }

        case "read_thread":
            guard let handle = rawObj["handle"] as? String, !handle.isEmpty else {
                return encodeJSON(["ok": false, "error": "invalid_handle"])
            }
            readThreadTurns.insert(call.turnId)
            let maxMessages = min(5, max(1, (rawObj["maxMessages"] as? Int) ?? 3))
            do {
                let detail = try await bridge.readThread(
                    handle: handle,
                    consumerMode: consumerMode.rawValue,
                    maxMessages: maxMessages,
                    maxChars: 1200
                )
                return encodeJSON([
                    "ok": true,
                    "handle": detail.handle,
                    "title": detail.title,
                    "project": detail.project,
                    "status": detail.status,
                    "waitingForInput": detail.waitingForInput,
                    "pendingRequestCount": detail.pendingRequestCount,
                    "messages": detail.messages.map { ["role": $0.role, "text": $0.text] },
                ])
            } catch {
                return encodeJSON(["ok": false, "error": error.localizedDescription])
            }

        case "switch_desktop_thread":
            guard let handle = rawObj["handle"] as? String, !handle.isEmpty else {
                return encodeJSON(["ok": false, "error": "invalid_handle"])
            }
            do {
                let res = try await bridge.switchDesktopThread(handle: handle)
                return encodeJSON([
                    "ok": res.ok,
                    "outcome": res.outcome ?? "failed",
                    "title": res.title ?? "",
                    "project": res.project ?? "",
                    "error": res.error ?? "",
                ])
            } catch {
                return encodeJSON(["ok": false, "error": error.localizedDescription])
            }

        case "set_quiet_mode":
            if readThreadTurns.contains(call.turnId) {
                return encodeJSON(["ok": false, "error": "blocked_quiet_mode_after_read_thread"])
            }
            let rawMinutes = (rawObj["minutes"] as? Int) ?? 0
            let clamped = min(60, max(0, rawMinutes))
            do {
                try await bridge.setQuietMode(minutes: clamped)
                return encodeJSON(["ok": true, "minutes": clamped])
            } catch {
                return encodeJSON(["ok": false, "error": error.localizedDescription])
            }

        default:
            return encodeJSON(["ok": false, "error": "unsupported_tool"])
        }
    }

    private func encodeJSON(_ object: [String: Any]) -> String {
        guard let data = try? JSONSerialization.data(withJSONObject: object) else {
            return "{\"ok\":false,\"error\":\"encode_failed\"}"
        }
        return String(decoding: data, as: UTF8.self)
    }
}
