using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Sidekick;

internal sealed record ThreadMessage(string Role, string Text);

internal sealed record ThreadDetail(
    string Id,
    string Title,
    string Status,
    bool WaitingForInput,
    int PendingRequestCount,
    string? LatestRunId,
    ThreadMessage[] Messages);

// Optional, explicitly authorized local read connection. No persistent tokens.
// The desktop sidebar is the source of truth for order and selection.
internal sealed class T3Monitor(McpClient client, string environment) : IAsyncDisposable
{
    public string EnvironmentId => environment;

    // Classifies both HTTP 401/403 and T3Monitor's single-shot OAuth re-auth callback guard
    // as authorization revocation (so transient network timeouts back off instead of disconnecting).
    internal static bool IsAuthRevokedException(Exception ex)
    {
        for (var cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is HttpRequestException hre && hre.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return true;
            if (cur is InvalidOperationException ioe &&
                ioe.Message.Contains("Reconnect in settings.", StringComparison.Ordinal))
                return true;
        }
        return false;
    }
    internal static async Task<T3Monitor> Connect(CancellationToken cancel)
    {
        var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3", "userdata");
        using var runtime = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(home, "server-runtime.json"), cancel));
        int port = runtime.RootElement.GetProperty("port").GetInt32();
        string environment = (await File.ReadAllTextAsync(Path.Combine(home, "environment-id"), cancel)).Trim();
        if (!Guid.TryParse(environment, out _) || port is < 1 or > 65535) throw new InvalidDataException();
        var endpoint = new Uri($"http://localhost:{port}/mcp");
        using var callback = new TcpListener(IPAddress.Loopback, 0);
        callback.Start();
        var redirect = new Uri($"http://127.0.0.1:{((IPEndPoint)callback.LocalEndpoint).Port}/callback");
        const string read = "orchestration:read";
        int authorization = 0;
        var oauth = new ClientOAuthOptions
        {
            RedirectUri = redirect,
            Scopes = [read],
            ScopeSelector = _ => [read],
            DynamicClientRegistration = new() { ClientName = "Sidekick for Windows" },
            AuthServerSelector = servers => servers.Single(s => s.GetLeftPart(UriPartial.Authority) == endpoint.GetLeftPart(UriPartial.Authority)),
            AuthorizationCallbackHandler = async (context, ct) =>
            {
                if (Interlocked.Increment(ref authorization) != 1 || context.AuthorizationUri.GetLeftPart(UriPartial.Authority) != endpoint.GetLeftPart(UriPartial.Authority))
                    throw new InvalidOperationException("Reconnect in settings.");
                Process.Start(new ProcessStartInfo(context.AuthorizationUri.AbsoluteUri) { UseShellExecute = true });
                return await Callback(callback, redirect, ct);
            }
        };
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = endpoint, OAuth = oauth, TransportMode = HttpTransportMode.StreamableHttp, EnableStandaloneGetStream = false });
        var remote = await McpClient.CreateAsync(transport, cancellationToken: cancel);
        try
        {
            var tools = await remote.ListToolsAsync(cancellationToken: cancel);
            if (!tools.Any(t => t.Name == "t3_thread_read")) throw new InvalidOperationException("Thread reads unavailable.");
            return new(remote, environment);
        }
        catch { await remote.DisposeAsync(); throw; }
    }

    // The SDK checks the OAuth state, issuer and PKCE verifier. Only listen on loopback
    // for the duration of the explicit login, with a bounded request line.
    internal static async Task<AuthorizationResult> Callback(TcpListener listener, Uri redirect, CancellationToken ct)
    {
        using var socket = await listener.AcceptTcpClientAsync(ct);
        var stream = socket.GetStream();
        var bytes = new byte[16384];
        int length = 0;
        while (length < bytes.Length)
        {
            int n = await stream.ReadAsync(bytes.AsMemory(length), ct);
            if (n == 0) throw new InvalidDataException();
            length += n;
            if (bytes.AsSpan(0, length).IndexOf("\r\n\r\n"u8) >= 0) break;
        }
        var request = Encoding.ASCII.GetString(bytes, 0, length).Split(' ', 3);
        if (request.Length < 3 || request[0] != "GET" || !request[1].StartsWith("/callback?", StringComparison.Ordinal)) throw new InvalidDataException();
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(redirect, request[1]).Query);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: text/plain\r\nCache-Control: no-store\r\n\r\nReturn to Sidekick to check your connection."u8.ToArray(), ct);
        return new AuthorizationResult { Code = query["code"] ?? throw new InvalidDataException(), State = query["state"] ?? throw new InvalidDataException(), Iss = query["iss"] };
    }
    private async Task<JsonElement> Read(string tool, Dictionary<string, object?> parameters, CancellationToken ct)
    {
        if (tool is not ("t3_thread_read" or "t3_thread_list" or "t3_project_list")) throw new InvalidOperationException();
        var result = await client.CallToolAsync(tool, parameters, cancellationToken: ct);
        if (result.IsError == true) throw new InvalidDataException();
        if (result.StructuredContent is JsonElement json) return json;
        var text = result.Content.OfType<TextContentBlock>().First().Text;
        return JsonSerializer.Deserialize<JsonElement>(text);
    }
    private static string? Str(JsonElement item, string name) => item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    internal static ThreadRow? Decode(JsonElement item, string project, string env)
    {
        if (Str(item, "parentThreadId") != null || item.TryGetProperty("archived", out var a) && a.ValueKind == JsonValueKind.True) return null;
        var id = Str(item, "threadId");
        if (string.IsNullOrEmpty(id)) return null;
        var waiting = item.TryGetProperty("waitingForInput", out var w) && w.ValueKind == JsonValueKind.True ||
            item.TryGetProperty("pendingRequestCount", out var pending) && pending.GetInt32() > 0;
        return ThreadRow.FromStatus(Str(item, "title") ?? "Untitled", project, Str(item, "status") ?? "", id, Str(item, "latestRunId"), env, waiting);
    }
    public async Task<ThreadRow[]> Catalog(CancellationToken token)
    {
        var projects = new Dictionary<string, string>();
        var found = new Dictionary<string, ThreadRow>();
        foreach (var kind in new[] { "projects", "threads" })
        {
            int cursor = 0;
            for (int page = 0; page < 50; page++)
            {
                token.ThrowIfCancellationRequested();
                var args = new Dictionary<string, object?> { { "limit", 50 }, { "cursor", cursor } };
                if (kind == "threads") { args["allProjects"] = true; args["includeSubagents"] = false; }
                var reply = await Read(kind == "threads" ? "t3_thread_list" : "t3_project_list", args, token);
                foreach (var item in reply.GetProperty(kind).EnumerateArray())
                {
                    if (kind == "projects") projects[Str(item, "id")!] = Str(item, "title") ?? "";
                    else if (Decode(item, projects.GetValueOrDefault(Str(item, "projectId") ?? "", ""), environment) is { } row)
                        found[row.Id!] = row;
                }
                if (!reply.TryGetProperty("nextCursor", out var next) || next.ValueKind != JsonValueKind.Number || next.GetInt32() <= cursor) break;
                cursor = next.GetInt32();
            }
        }
        return found.Values.ToArray();
    }
    public async Task<ThreadRow> Check(ThreadRow pin, CancellationToken ct)
    {
        if (pin.EnvironmentId != environment || pin.Id == null) throw new InvalidOperationException();
        var result = await Read("t3_thread_read", new() { { "threadId", pin.Id }, { "limit", 1 }, { "runLimit", 1 }, { "maxCharsPerItem", 1 } }, ct);
        var row = Decode(result.GetProperty("thread"), pin.Project, environment);
        return row?.Id == pin.Id ? row : throw new InvalidDataException();
    }

    public async Task<ThreadDetail> ReadThreadAsync(string threadId, int maxMessages, int maxChars, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(threadId)) throw new ArgumentException("Missing threadId.", nameof(threadId));
        int boundedMessages = Math.Clamp(maxMessages, 1, 5);
        int boundedChars = Math.Clamp(maxChars, 100, 2000);
        var result = await Read("t3_thread_read", new()
        {
            { "threadId", threadId },
            { "limit", boundedMessages },
            { "runLimit", 2 },
            { "maxCharsPerItem", boundedChars }
        }, ct);

        return ParseThreadDetail(result, threadId, boundedMessages, boundedChars);
    }

    internal static ThreadDetail ParseThreadDetail(JsonElement result, string expectedThreadId, int maxMessages, int maxChars)
    {
        var thread = result.GetProperty("thread");
        if (Str(thread, "parentThreadId") != null ||
            (thread.TryGetProperty("archived", out var arch) && arch.ValueKind == JsonValueKind.True))
            throw new InvalidDataException("Thread is archived or a subagent.");

        var id = Str(thread, "threadId") ?? expectedThreadId;
        var title = Str(thread, "title") ?? "Untitled";
        var status = Str(thread, "status") ?? "";
        var latestRunId = Str(thread, "latestRunId");
        int pendingCount = thread.TryGetProperty("pendingRequestCount", out var p) && p.ValueKind == JsonValueKind.Number
            ? p.GetInt32()
            : 0;
        bool waiting = (thread.TryGetProperty("waitingForInput", out var w) && w.ValueKind == JsonValueKind.True) || pendingCount > 0;

        var list = new List<ThreadMessage>();
        JsonElement itemsEl = default;
        bool hasItems = (result.TryGetProperty("messages", out itemsEl) || result.TryGetProperty("items", out itemsEl))
                        && itemsEl.ValueKind == JsonValueKind.Array;
        int remaining = maxChars;
        if (hasItems)
        {
            foreach (var item in itemsEl.EnumerateArray())
            {
                if (list.Count >= maxMessages || remaining <= 0) break;
                var role = Str(item, "role") ?? Str(item, "kind") ?? "message";
                var text = Str(item, "text") ?? Str(item, "content") ?? "";
                if (string.IsNullOrWhiteSpace(text)) continue;
                text = TruncateClean(text, remaining);
                remaining -= text.Length;
                list.Add(new(role, text));
            }
        }
        return new(id, title, status, waiting, pendingCount, latestRunId, list.ToArray());
    }

    internal static string TruncateClean(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        if (maxChars <= 16) return text[..Math.Max(0, maxChars)];
        return text[..(maxChars - 14)] + "...[truncated]";
    }

    public ValueTask DisposeAsync() => client.DisposeAsync();
}
