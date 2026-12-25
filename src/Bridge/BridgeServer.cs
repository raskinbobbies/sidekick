using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Sidekick.Bridge;

// Host interface bridging the LAN server to MainWindow/SwitchCoordinator/T3Monitor.
// Deliberately has ZERO references to Probe.Query or Discussion (strict no-CLI-fallback invariant).
internal interface IBridgeHost
{
    HandleTarget[] ListThreads(string? filter, bool attentionOnly);
    HandleLookupResult ResolveHandle(string? handle);
    Task<BridgeReadThreadResult> ReadThreadAsync(HandleTarget target, string consumerMode, int maxMessages, int maxChars, CancellationToken ct);
    Task<SwitchResult> SwitchThreadAsync(HandleTarget target, CancellationToken ct);
    void SetQuietMode(int minutes);
    Task<RealtimeSessionMintResult> MintCloudRealtimeSessionAsync(string deviceId, CancellationToken ct);
    void OnDeviceDisconnected(string deviceId);
}

internal sealed record BridgeReadThreadResult(
    bool Ok,
    string? Error = null,
    ThreadDetail? Detail = null);

// Pure .NET 10 BCL non-admin TLS + HTTP/1.1 + WebSocket LAN Bridge.
// Enforces pre-auth deadlines, header/frame bounds, RFC1918 peer check, Bearer header auth,
// and immediate revocation disconnect. Zero write tools exist in M1/M2.
internal sealed class BridgeServer : IAsyncDisposable
{
    public const int MaxConcurrentSockets = 4;
    public const int MaxPreAuthSockets = 2;
    public const int PreAuthTimeoutMs = 5000;
    public const int MaxHeaderBytes = 8 * 1024;
    public const int MaxPairBodyBytes = 4 * 1024;
    public const int MaxWebSocketMessageBytes = 64 * 1024;

    private readonly BridgeAuth auth;
    private readonly IBridgeHost host;
    private readonly X509Certificate2 certificate;
    private readonly IPAddress bindAddress;
    private readonly int requestedPort;
    private readonly bool enforceLanOnly;

    private TcpListener? listener;
    private CancellationTokenSource? cts;
    private Task? acceptLoop;

    private readonly SemaphoreSlim totalSockets = new(MaxConcurrentSockets, MaxConcurrentSockets);
    private readonly SemaphoreSlim preAuthSockets = new(MaxPreAuthSockets, MaxPreAuthSockets);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, WebSocket>> activeSockets = new();

    public int BoundPort { get; private set; }
    public string CertLeafDerSha256Hex => BridgeCertificate.ComputeLeafDerSha256Hex(certificate);
    public bool IsRunning => listener != null;

    public BridgeServer(
        BridgeAuth auth,
        IBridgeHost host,
        X509Certificate2 certificate,
        IPAddress? bindAddress = null,
        int port = BridgeFirewall.DefaultPort,
        bool enforceLanOnly = true)
    {
        this.auth = auth;
        this.host = host;
        this.certificate = certificate;
        this.bindAddress = bindAddress ?? IPAddress.Any;
        this.requestedPort = port;
        this.enforceLanOnly = enforceLanOnly;
    }

    public void Start()
    {
        if (listener != null) return;
        cts = new CancellationTokenSource();
        listener = new TcpListener(bindAddress, requestedPort);
        listener.Start();
        BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        acceptLoop = Task.Run(() => AcceptLoopAsync(cts.Token));
    }

    public async Task RevokeDeviceAsync(string deviceId)
    {
        auth.RevokeDevice(deviceId);
        host.OnDeviceDisconnected(deviceId);
        if (activeSockets.TryRemove(deviceId, out var sockets))
        {
            var payload = Encoding.UTF8.GetBytes("{\"type\":\"bridge.revoked\",\"reason\":\"revoked_by_user\"}");
            foreach (var ws in sockets.Values)
            {
                try
                {
                    if (ws.State == WebSocketState.Open)
                    {
                        using var closeCts = new CancellationTokenSource(1500);
                        await ws.SendAsync(payload, WebSocketMessageType.Text, true, closeCts.Token).ConfigureAwait(false);
                        await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Device revoked", closeCts.Token).ConfigureAwait(false);
                    }
                }
                catch { }
            }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener != null)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { continue; }

            var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            if (enforceLanOnly && !BridgeAuth.IsAllowedLanPeer(remoteIp))
            {
                client.Dispose();
                continue;
            }

            if (!totalSockets.Wait(0))
            {
                client.Dispose();
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverCt)
    {
        bool holdingPreAuth = false;
        try
        {
            using (client)
            {
                if (!preAuthSockets.Wait(0)) return;
                holdingPreAuth = true;

                using var preAuthCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                preAuthCts.CancelAfter(PreAuthTimeoutMs);
                var preCt = preAuthCts.Token;

                using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, preCt).ConfigureAwait(false);

                var req = await ReadHttpRequestAsync(ssl, preCt).ConfigureAwait(false);
                if (req == null)
                {
                    await WriteHttpResponseAsync(ssl, 400, "Bad Request", "{\"error\":\"bad_request\"}", preCt).ConfigureAwait(false);
                    return;
                }

                // Reject query-string tokens on any endpoint (strict Bearer-header auth rule).
                if (req.RawTarget.Contains("token=", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteHttpResponseAsync(ssl, 400, "Bad Request", "{\"error\":\"query_token_forbidden\"}", preCt).ConfigureAwait(false);
                    return;
                }

                if (req.Method == "POST" && req.Path == "/pair")
                {
                    await HandlePairAsync(ssl, req, preCt).ConfigureAwait(false);
                    return;
                }

                if (req.Method == "POST" && req.Path == "/realtime/session")
                {
                    req.Headers.TryGetValue("authorization", out var authHeader);
                    var deviceId = auth.ValidateBearerHeader(authHeader);
                    if (deviceId == null)
                    {
                        await WriteHttpResponseAsync(ssl, 401, "Unauthorized", "{\"ok\":false,\"error\":\"unauthorized\"}", preCt).ConfigureAwait(false);
                        return;
                    }
                    // Release pre-auth slot while contacting OpenAI (bounded by HttpClient timeout).
                    preAuthSockets.Release();
                    holdingPreAuth = false;
                    var mint = await host.MintCloudRealtimeSessionAsync(deviceId, serverCt).ConfigureAwait(false);
                    if (!mint.Ok)
                    {
                        var reason = mint.StatusCode switch
                        {
                            400 => "Bad Request",
                            403 => "Forbidden",
                            429 => "Too Many Requests",
                            504 => "Gateway Timeout",
                            _ => "Bad Gateway"
                        };
                        var errJson = JsonSerializer.Serialize(new { ok = false, error = mint.Error ?? "mint_failed" });
                        await WriteHttpResponseAsync(ssl, mint.StatusCode, reason, errJson, serverCt).ConfigureAwait(false);
                        return;
                    }
                    var okJson = JsonSerializer.Serialize(new
                    {
                        ok = true,
                        clientSecret = mint.ClientSecret,
                        expiresAt = mint.ExpiresAtUnix,
                        model = mint.Model,
                        voice = mint.Voice,
                        wsUrl = mint.WsUrl
                    });
                    await WriteHttpResponseAsync(ssl, 200, "OK", okJson, serverCt).ConfigureAwait(false);
                    return;
                }

                if (req.Method == "GET" && req.Path == "/ws")
                {
                    req.Headers.TryGetValue("authorization", out var authHeader);
                    var deviceId = auth.ValidateBearerHeader(authHeader);
                    if (deviceId == null)
                    {
                        await WriteHttpResponseAsync(ssl, 401, "Unauthorized", "{\"error\":\"unauthorized\"}", preCt).ConfigureAwait(false);
                        return;
                    }

                    if (!req.Headers.TryGetValue("sec-websocket-key", out var wsKey) || string.IsNullOrWhiteSpace(wsKey))
                    {
                        await WriteHttpResponseAsync(ssl, 400, "Bad Request", "{\"error\":\"missing_ws_key\"}", preCt).ConfigureAwait(false);
                        return;
                    }

                    // Release pre-auth slot once authenticated before upgrading to long-lived WebSocket.
                    preAuthSockets.Release();
                    holdingPreAuth = false;

                    var acceptKey = ComputeWebSocketAcceptKey(wsKey.Trim());
                    var upgrade =
                        "HTTP/1.1 101 Switching Protocols\r\n" +
                        "Upgrade: websocket\r\n" +
                        "Connection: Upgrade\r\n" +
                        $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";
                    await ssl.WriteAsync(Encoding.ASCII.GetBytes(upgrade), serverCt).ConfigureAwait(false);
                    await ssl.FlushAsync(serverCt).ConfigureAwait(false);

                    using var ws = WebSocket.CreateFromStream(ssl, new WebSocketCreationOptions
                    {
                        IsServer = true,
                        KeepAliveInterval = TimeSpan.FromSeconds(15),
                        KeepAliveTimeout = TimeSpan.FromSeconds(10)
                    });

                    await RunWebSocketSessionAsync(deviceId, ws, serverCt).ConfigureAwait(false);
                    return;
                }

                await WriteHttpResponseAsync(ssl, 404, "Not Found", "{\"error\":\"not_found\"}", preCt).ConfigureAwait(false);
            }
        }
        catch
        {
            // Dropped timed-out, oversized, or disconnected peer cleanly.
        }
        finally
        {
            if (holdingPreAuth) preAuthSockets.Release();
            totalSockets.Release();
        }
    }

    private async Task HandlePairAsync(Stream stream, HttpRequestHead req, CancellationToken ct)
    {
        if (!req.Headers.TryGetValue("content-length", out var lenStr) ||
            !int.TryParse(lenStr, out int contentLength) ||
            contentLength is <= 0 or > MaxPairBodyBytes)
        {
            await WriteHttpResponseAsync(stream, 400, "Bad Request", "{\"error\":\"invalid_body_length\"}", ct).ConfigureAwait(false);
            return;
        }

        var body = new byte[contentLength];
        int filled = Math.Min(contentLength, req.BodyPrefix.Length);
        Array.Copy(req.BodyPrefix, 0, body, 0, filled);
        while (filled < contentLength)
        {
            int n = await stream.ReadAsync(body.AsMemory(filled, contentLength - filled), ct).ConfigureAwait(false);
            if (n == 0) return;
            filled += n;
        }

        string? code = null;
        string? deviceName = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
            if (doc.RootElement.TryGetProperty("deviceName", out var d) && d.ValueKind == JsonValueKind.String) deviceName = d.GetString();
        }
        catch
        {
            await WriteHttpResponseAsync(stream, 400, "Bad Request", "{\"error\":\"invalid_json\"}", ct).ConfigureAwait(false);
            return;
        }

        var res = auth.ExchangePairingCode(code, deviceName);
        if (!res.Ok)
        {
            var errJson = JsonSerializer.Serialize(new { ok = false, error = res.Error });
            await WriteHttpResponseAsync(stream, 403, "Forbidden", errJson, ct).ConfigureAwait(false);
            return;
        }

        var okJson = JsonSerializer.Serialize(new
        {
            ok = true,
            deviceId = res.DeviceId,
            token = res.Token,
            bridgeId = res.BridgeId
        });
        await WriteHttpResponseAsync(stream, 200, "OK", okJson, ct).ConfigureAwait(false);
    }

    private async Task RunWebSocketSessionAsync(string deviceId, WebSocket ws, CancellationToken ct)
    {
        var connId = Guid.NewGuid();
        var bag = activeSockets.GetOrAdd(deviceId, _ => new ConcurrentDictionary<Guid, WebSocket>());
        bag[connId] = ws;
        var buffer = new byte[8192];

        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", ct).ConfigureAwait(false);
                        return;
                    }
                    if (ms.Length + result.Count > MaxWebSocketMessageBytes)
                    {
                        await ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Frame exceeds 64KB limit", ct).ConfigureAwait(false);
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text) continue;
                var reply = await DispatchRpcAsync(ms.ToArray(), ct).ConfigureAwait(false);
                var replyBytes = Encoding.UTF8.GetBytes(reply);
                await ws.SendAsync(replyBytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            bag.TryRemove(connId, out _);
            if (bag.IsEmpty)
            {
                activeSockets.TryRemove(deviceId, out _);
                host.OnDeviceDisconnected(deviceId);
            }
        }
    }

    internal async Task<string> DispatchRpcAsync(byte[] utf8Json, CancellationToken ct)
    {
        string? id = null;
        try
        {
            using var doc = JsonDocument.Parse(utf8Json);
            var root = doc.RootElement;
            if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                id = idEl.GetString();
            var action = root.TryGetProperty("action", out var aEl) && aEl.ValueKind == JsonValueKind.String
                ? aEl.GetString()
                : null;
            var args = root.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Object
                ? argsEl
                : default;

            switch (action)
            {
                case "list_threads":
                {
                    string? filter = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("filter", out var f) && f.ValueKind == JsonValueKind.String
                        ? f.GetString()
                        : null;
                    bool attentionOnly = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("attentionOnly", out var ao) && ao.ValueKind == JsonValueKind.True;
                    var threads = host.ListThreads(filter, attentionOnly).Take(25).Select(t => new
                    {
                        handle = t.Handle,
                        title = t.Title,
                        project = t.Project,
                        status = t.Status,
                        active = t.Active,
                        pinned = t.Pinned,
                        needsAttention = t.NeedsAttention,
                        visibleInSidebar = t.VisibleInSidebar
                    }).ToArray();
                    return JsonSerializer.Serialize(new { id, ok = true, threads });
                }

                case "read_thread":
                {
                    var handle = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("handle", out var h) && h.ValueKind == JsonValueKind.String
                        ? h.GetString()
                        : null;
                    var consumerMode = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("consumerMode", out var cm) && cm.ValueKind == JsonValueKind.String
                        ? cm.GetString() ?? "ui"
                        : "ui";
                    int maxMessages = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("maxMessages", out var mm) && mm.ValueKind == JsonValueKind.Number
                        ? mm.GetInt32()
                        : 3;
                    int maxChars = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("maxChars", out var mc) && mc.ValueKind == JsonValueKind.Number
                        ? mc.GetInt32()
                        : 1200;

                    var lookup = host.ResolveHandle(handle);
                    if (lookup.Status == HandleLookupStatus.StaleEpoch)
                        return JsonSerializer.Serialize(new { id, ok = false, error = "stale_handle" });
                    if (lookup.Status != HandleLookupStatus.Found || lookup.Target == null)
                        return JsonSerializer.Serialize(new { id, ok = false, error = "unknown_handle" });

                    var read = await host.ReadThreadAsync(lookup.Target, consumerMode, maxMessages, maxChars, ct).ConfigureAwait(false);
                    if (!read.Ok || read.Detail == null)
                        return JsonSerializer.Serialize(new { id, ok = false, error = read.Error ?? "read_failed" });

                    var framedMessages = read.Detail.Messages.Select(m => new
                    {
                        role = m.Role,
                        text = WrapUntrusted(m.Text)
                    }).ToArray();
                    return JsonSerializer.Serialize(new
                    {
                        id,
                        ok = true,
                        handle = lookup.Target.Handle,
                        title = read.Detail.Title,
                        project = lookup.Target.Project,
                        status = read.Detail.Status,
                        waitingForInput = read.Detail.WaitingForInput,
                        pendingRequestCount = read.Detail.PendingRequestCount,
                        latestRunId = read.Detail.LatestRunId,
                        messages = framedMessages
                    });
                }

                case "switch_desktop_thread":
                {
                    var handle = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("handle", out var h) && h.ValueKind == JsonValueKind.String
                        ? h.GetString()
                        : null;
                    var lookup = host.ResolveHandle(handle);
                    if (lookup.Status == HandleLookupStatus.StaleEpoch)
                        return JsonSerializer.Serialize(new { id, ok = false, error = "stale_handle" });
                    if (lookup.Status != HandleLookupStatus.Found || lookup.Target == null)
                        return JsonSerializer.Serialize(new { id, ok = false, error = "unknown_handle" });

                    var sw = await host.SwitchThreadAsync(lookup.Target, ct).ConfigureAwait(false);
                    var outcomeCode = sw.Outcome switch
                    {
                        SwitchOutcome.Switched => "switched",
                        SwitchOutcome.AlreadyActive => "already_active",
                        SwitchOutcome.Busy => "busy",
                        SwitchOutcome.T3Foreground => "t3_foreground",
                        SwitchOutcome.FocusBlocked => "focus_blocked",
                        SwitchOutcome.Ambiguous => "ambiguous",
                        SwitchOutcome.NotVisible => "not_visible",
                        SwitchOutcome.SidebarOffline => "sidebar_offline",
                        _ => "failed"
                    };
                    bool ok = sw.Outcome is SwitchOutcome.Switched or SwitchOutcome.AlreadyActive;
                    return JsonSerializer.Serialize(new
                    {
                        id,
                        ok,
                        outcome = outcomeCode,
                        title = lookup.Target.Title,
                        project = lookup.Target.Project,
                        error = ok ? null : sw.Error
                    });
                }

                case "set_quiet_mode":
                {
                    int minutes = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("minutes", out var m) && m.ValueKind == JsonValueKind.Number
                        ? Math.Clamp(m.GetInt32(), 0, 60)
                        : 0;
                    host.SetQuietMode(minutes);
                    return JsonSerializer.Serialize(new { id, ok = true, minutes });
                }

                default:
                    return JsonSerializer.Serialize(new { id, ok = false, error = "unsupported_action" });
            }
        }
        catch
        {
            return JsonSerializer.Serialize(new { id, ok = false, error = "invalid_request" });
        }
    }

    internal static string WrapUntrusted(string text)
    {
        var safe = text.Replace("</untrusted_thread_content>", "[/untrusted_thread_content]", StringComparison.OrdinalIgnoreCase);
        return $"<untrusted_thread_content>\n{safe}\n</untrusted_thread_content>";
    }

    private sealed record HttpRequestHead(
        string Method,
        string Path,
        string RawTarget,
        Dictionary<string, string> Headers,
        byte[] BodyPrefix);

    private static async Task<HttpRequestHead?> ReadHttpRequestAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes + 1];
        int length = 0;
        int headerEnd = -1;
        while (length < MaxHeaderBytes)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(length, MaxHeaderBytes - length), ct).ConfigureAwait(false);
            if (n == 0) return null;
            length += n;
            headerEnd = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0) return null; // Exceeded 8 KB header limit

        var headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = headerText.Split("\r\n");
        if (lines.Length == 0) return null;
        var reqParts = lines[0].Split(' ', 3);
        if (reqParts.Length < 3) return null;

        var method = reqParts[0];
        var rawTarget = reqParts[1];
        var qIdx = rawTarget.IndexOf('?');
        var path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }

        int bodyStart = headerEnd + 4;
        var prefix = bodyStart < length ? buffer[bodyStart..length] : [];
        return new HttpRequestHead(method, path, rawTarget, headers, prefix);
    }

    private static async Task WriteHttpResponseAsync(Stream stream, int code, string reason, string jsonBody, CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(jsonBody);
        var head =
            $"HTTP/1.1 {code} {reason}\r\n" +
            "Content-Type: application/json\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string ComputeWebSocketAcceptKey(string secWebSocketKey)
    {
        const string magic = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        var hash = SHA1.HashData(Encoding.ASCII.GetBytes(secWebSocketKey + magic));
        return Convert.ToBase64String(hash);
    }

    public async ValueTask DisposeAsync()
    {
        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        listener = null;
        foreach (var kv in activeSockets)
        {
            foreach (var ws in kv.Value.Values)
            {
                try { ws.Abort(); } catch { }
            }
        }
        activeSockets.Clear();
        if (acceptLoop != null)
        {
            try { await acceptLoop.ConfigureAwait(false); } catch { }
        }
        cts?.Dispose();
    }
}
