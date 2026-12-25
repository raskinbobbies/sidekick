using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Sidekick.Bridge;

internal sealed record CloudRealtimeSettings(
    bool Enabled = false,
    bool AllowThreadContentEgress = false,
    string Model = "gpt-realtime-mini",
    string Voice = "alloy");

internal sealed record RealtimeSessionMintResult(
    bool Ok,
    int StatusCode = 200,
    string? ClientSecret = null,
    long ExpiresAtUnix = 0,
    string? Model = null,
    string? Voice = null,
    string? WsUrl = null,
    string? Error = null);

// Mints short-lived (60 s) OpenAI Realtime ephemeral client secrets server-side on Windows
// so the long-lived API key never leaves the PC. Enforces per-device mint rate limits
// (5 / 10 min), replace-prior session leases, and explicit Cloud thread-egress consent.
internal sealed class CloudRealtimeService : IDisposable
{
    public const int DefaultSecretTtlSeconds = 60;
    public const int MaxMintsPerWindow = 5;
    public static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(30);

    private readonly object sync = new();
    private readonly string settingsPath;
    private readonly string keyPath;
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly Uri clientSecretsEndpoint;
    private readonly Dictionary<string, Queue<DateTimeOffset>> mintHistory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> activeLeases = new(StringComparer.Ordinal);

    private CloudRealtimeSettings settings = new();

    public CloudRealtimeSettings Settings
    {
        get { lock (sync) return settings; }
    }

    public bool HasApiKey => File.Exists(keyPath);

    public CloudRealtimeService(
        string? directory = null,
        HttpClient? httpClient = null,
        string? clientSecretsUrl = null)
    {
        var dir = directory ?? BridgeCertificate.DefaultDirectory;
        settingsPath = Path.Combine(dir, "cloud.json");
        keyPath = Path.Combine(dir, "openai-key.dpapi");
        ownsHttp = httpClient == null;
        http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        clientSecretsEndpoint = new Uri(clientSecretsUrl ?? "https://api.openai.com/v1/realtime/client_secrets");
        LoadSettings();
    }

    public void UpdateSettings(CloudRealtimeSettings updated)
    {
        var cleanModel = string.IsNullOrWhiteSpace(updated.Model) ? "gpt-realtime-mini" : updated.Model.Trim();
        var cleanVoice = string.IsNullOrWhiteSpace(updated.Voice) ? "alloy" : updated.Voice.Trim();
        var next = updated with { Model = cleanModel, Voice = cleanVoice };
        lock (sync)
        {
            settings = next;
            SaveSettingsLocked();
        }
    }

    public void SaveApiKey(string apiKey)
    {
        var trimmed = apiKey.Trim();
        if (string.IsNullOrEmpty(trimmed)) throw new ArgumentException("API key is empty.", nameof(apiKey));
        Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
        var encrypted = BridgeCertificate.ProtectPassword(trimmed);
        BridgeCertificate.WriteAtomic(keyPath, encrypted);
    }

    public void ClearApiKey()
    {
        try { if (File.Exists(keyPath)) File.Delete(keyPath); } catch { }
    }

    public bool HasActiveLease(string deviceId, DateTimeOffset? now = null)
    {
        var ts = now ?? DateTimeOffset.UtcNow;
        lock (sync)
        {
            if (!activeLeases.TryGetValue(deviceId, out var expires)) return false;
            if (expires <= ts) { activeLeases.Remove(deviceId); return false; }
            return true;
        }
    }

    public void ReleaseLease(string deviceId)
    {
        lock (sync) activeLeases.Remove(deviceId);
    }

    public async Task<RealtimeSessionMintResult> MintSessionAsync(
        string deviceId,
        DateTimeOffset? now = null,
        CancellationToken ct = default)
    {
        var ts = now ?? DateTimeOffset.UtcNow;
        CloudRealtimeSettings current;
        lock (sync)
        {
            current = settings;
            if (!current.Enabled)
                return new(false, 403, Error: "cloud_disabled");

            if (!mintHistory.TryGetValue(deviceId, out var q))
            {
                q = new Queue<DateTimeOffset>();
                mintHistory[deviceId] = q;
            }
            while (q.Count > 0 && ts - q.Peek() >= RateWindow)
                q.Dequeue();

            if (q.Count >= MaxMintsPerWindow)
                return new(false, 429, Error: "rate_limited");
        }

        string? apiKey = ReadApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            return new(false, 400, Error: "openai_key_missing");

        var requestPayload = new
        {
            expires_after = new { anchor = "created_at", seconds = DefaultSecretTtlSeconds },
            session = new
            {
                type = "realtime",
                model = current.Model
            }
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, clientSecretsEndpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(requestPayload), Encoding.UTF8, "application/json");

            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var detail = ExtractOpenAiError(body) ?? $"openai_http_{(int)resp.StatusCode}";
                return new(false, 502, Error: detail);
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            string? secret = null;
            long expiresAt = ts.AddSeconds(DefaultSecretTtlSeconds).ToUnixTimeSeconds();

            if (root.TryGetProperty("value", out var valEl) && valEl.ValueKind == JsonValueKind.String)
                secret = valEl.GetString();
            else if (root.TryGetProperty("client_secret", out var csEl) && csEl.ValueKind == JsonValueKind.Object &&
                     csEl.TryGetProperty("value", out var nestedVal) && nestedVal.ValueKind == JsonValueKind.String)
                secret = nestedVal.GetString();

            if (root.TryGetProperty("expires_at", out var expEl) && expEl.ValueKind == JsonValueKind.Number)
                expiresAt = expEl.GetInt64();
            else if (root.TryGetProperty("client_secret", out var csEl2) && csEl2.ValueKind == JsonValueKind.Object &&
                     csEl2.TryGetProperty("expires_at", out var nestedExp) && nestedExp.ValueKind == JsonValueKind.Number)
                expiresAt = nestedExp.GetInt64();

            if (string.IsNullOrWhiteSpace(secret))
                return new(false, 502, Error: "openai_missing_client_secret");

            lock (sync)
            {
                if (!mintHistory.TryGetValue(deviceId, out var q))
                {
                    q = new Queue<DateTimeOffset>();
                    mintHistory[deviceId] = q;
                }
                q.Enqueue(ts);
                // Replace-prior lease: released on Bridge WSS disconnect, explicit close, or TTL.
                activeLeases[deviceId] = ts.Add(LeaseDuration);
            }

            var wsUrl = $"wss://api.openai.com/v1/realtime?model={Uri.EscapeDataString(current.Model)}";
            return new(true, 200, secret, expiresAt, current.Model, current.Voice, wsUrl);
        }
        catch (OperationCanceledException)
        {
            return new(false, 504, Error: "openai_timeout");
        }
        catch
        {
            return new(false, 502, Error: "openai_network_error");
        }
    }

    private string? ReadApiKey()
    {
        try
        {
            if (!File.Exists(keyPath)) return null;
            return BridgeCertificate.UnprotectPassword(File.ReadAllBytes(keyPath));
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractOpenAiError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.Object &&
                    err.TryGetProperty("message", out var msg) &&
                    msg.ValueKind == JsonValueKind.String)
                    return msg.GetString();
                if (err.ValueKind == JsonValueKind.String)
                    return err.GetString();
            }
        }
        catch { }
        return null;
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(settingsPath)) return;
            var loaded = JsonSerializer.Deserialize<CloudRealtimeSettings>(File.ReadAllText(settingsPath));
            if (loaded != null) settings = loaded;
        }
        catch { }
    }

    private void SaveSettingsLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(settings));
            BridgeCertificate.WriteAtomic(settingsPath, bytes);
        }
        catch { }
    }

    public void Dispose()
    {
        if (ownsHttp) http.Dispose();
    }
}
