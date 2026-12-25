using System;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Sidekick;

internal sealed record WatchPreferences(bool Follow = true, string[]? Pins = null, string? Source = null)
{
    private static readonly string Location = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sidekick", "threads.json");
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static WatchPreferences Read()
    {
        try { return JsonSerializer.Deserialize<WatchPreferences>(File.ReadAllText(Location)) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }
    public bool Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Location)!);
            File.WriteAllText(Location + ".tmp", JsonSerializer.Serialize(this));
            File.Move(Location + ".tmp", Location, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
internal sealed record Notice(ThreadRow Row, DateTime When, long EventId = 0);
internal sealed class Attention
{
    private readonly Dictionary<string, ThreadRow> previous = new();
    private long nextEventId;
    public readonly List<Notice> Inbox = new();

    public static ThreadRow[] MergeRows(ThreadRow[] sidebar, ThreadRow[] catalog, Func<ThreadRow, bool> isPinned)
    {
        var all = catalog.ToLookup(r => r.Key);
        return sidebar.Select(s =>
        {
            if (all[s.Key].Count() != 1) return s;
            var c = all[s.Key].First();
            // Pinned rows receive active MCP refreshes; unpinned rows keep live 3s UIA status
            // authoritative while attaching catalog identity metadata for read_thread.
            return isPinned(s)
                ? c with { Active = s.Active }
                : s with { Id = c.Id, EnvironmentId = c.EnvironmentId, Run = c.Run };
        }).Concat(catalog.Where(c => !sidebar.Any(s => s.Key == c.Key))).ToArray();
    }

    public Notice[] ObserveAll(IEnumerable<ThreadRow> rows)
    {
        var emitted = new List<Notice>();
        foreach (var group in rows.GroupBy(r => r.Identity))
        {
            if (group.Count() != 1) continue;
            var row = group.First();
            ThreadRow? before = null;
            if (!previous.TryGetValue(row.Identity, out before))
            {
                // Migrate baseline cleanly when a row gains or loses an MCP Id on connect/disconnect.
                if (row.Id != null && previous.Remove(row.Key, out var byKey))
                {
                    before = byKey;
                }
                else if (row.Id == null)
                {
                    var match = previous.FirstOrDefault(kv => kv.Value.Key == row.Key && kv.Value.Id != null);
                    if (match.Key != null)
                    {
                        previous.Remove(match.Key);
                        before = match.Value;
                    }
                }
            }

            previous[row.Identity] = row;
            if (row.Status == "No status") continue;
            if (before?.Status == row.Status && (before.Run == row.Run || (before.Run == null && !row.NeedsAttention))) continue;
            if (!row.NeedsAttention && (before == null || row.Status is not ("Done" or "Cancelled" or "Interrupted" or "Stopped"))) continue;

            var notice = new Notice(row, DateTime.Now, ++nextEventId);
            Inbox.Insert(0, notice);
            if (Inbox.Count > 50) Inbox.RemoveAt(50);
            if (before != null) emitted.Add(notice);
        }
        return emitted.ToArray();
    }

    public ThreadRow? Observe(IEnumerable<ThreadRow> rows)
    {
        ThreadRow? lead = null;
        foreach (var notice in ObserveAll(rows))
        {
            var row = notice.Row;
            if (lead == null || (row.NeedsAttention && !lead.NeedsAttention)) lead = row;
        }
        return lead;
    }
    public void Reset() { previous.Clear(); Inbox.Clear(); }
}

internal static class Discussion
{
    private static readonly Regex Link = new(@"(?:https://app\.t3\.codes/threads/|t3code://threads/|t3-thread://v2/)([a-f0-9-]{36})/([a-z0-9:_-]{1,200})(?![a-z0-9:_%-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public static (string Environment, string Thread)? ParseLink(string value)
    {
        var match = Link.Match(value.Trim());
        if (!match.Success || match.Value != value.Trim() || !Guid.TryParse(match.Groups[1].Value, out _)) return null;
        return (match.Groups[1].Value, match.Groups[2].Value);
    }
    public static string? MatchName(string text, ThreadRow[] rows)
    {
        static bool Mention(string text, string term) => term.Length >= 5 &&
            Regex.IsMatch(text, @"(?<![\p{L}\p{N}])" + Regex.Escape(term) + @"(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(75));
        var titles = rows.Where(r => Mention(text, r.Title)).ToArray();
        if (titles.Length > 0) return titles.Length == 1 ? titles[0].Key : null;
        var projects = rows.Where(r => r.Project != "No project" && Mention(text, r.Project)).ToArray();
        return projects.Length == 1 ? projects[0].Key : null;
    }

    public static async Task<string?> Resolve(string message, string env, ThreadRow[] rows, CancellationToken ct)
    {
        var links = Link.Matches(message).Select(m => m.Value).Distinct().ToArray();
        if (links.Length == 0) return MatchName(message, rows);
        if (links.Length != 1 || ParseLink(links[0]) is not { } link || link.Environment != env || !Guid.TryParse(link.Thread, out _)) return null;
        var known = rows.Where(r => r.EnvironmentId == env && r.Id == link.Thread).ToArray();
        if (known.Length == 1) return known[0].Key;
        using var data = await Probe.Query(link.Thread, 0, ct);
        var t = data.RootElement.GetProperty("thread");
        if (t.GetProperty("parentThreadId").ValueKind != JsonValueKind.Null || ParseLink(t.GetProperty("link").GetString() ?? "") != link) return null;
        var matches = rows.Where(r => r.Title == t.GetProperty("title").GetString()).ToArray();
        return matches.Length == 1 ? matches[0].Key : null;
    }
    public static async Task<(string Name, string Fingerprint, string Text)> Latest(string source, CancellationToken ct)
    {
        var link = ParseLink(source) ?? throw new InvalidDataException();
        using var data = await Probe.Query(link.Thread, 1, ct);
        var t = data.RootElement.GetProperty("thread");
        if (t.GetProperty("parentThreadId").ValueKind != JsonValueKind.Null || ParseLink(t.GetProperty("link").GetString() ?? "") != link) throw new InvalidDataException();
        var messages = data.RootElement.GetProperty("messages");
        var name = t.GetProperty("title").GetString() ?? "Discussion";
        if (messages.GetArrayLength() == 0) return (name, "empty", "");
        var message = messages[0];
        var text = message.GetProperty("text").GetString() ?? "";
        var role = message.GetProperty("role").GetString();
        return (name, WatchPreferences.Hash(message.GetRawText()), role is "assistant" or "user" ? text : "");
    }
}
internal sealed class FollowPolicy
{
    private long hold;
    private (string Key, bool Discussion, long Expires)? queued;
    public void Manual(long now) { queued = null; hold = now + 20000; }
    public void Reset() { queued = null; hold = 0; }
    public void Offer(string key, bool discussion, long now)
    {
        if (!discussion && queued is { Discussion: true } q && q.Expires > now) return;
        queued = (key, discussion, now + 90000);
    }
    public (string Key, bool Discussion)? Take(long now, bool safe)
    {
        if (!safe || hold > now || queued is not { } q) return null;
        queued = null;
        if (q.Expires <= now) return null;
        hold = now + (q.Discussion ? 20000 : 12000);
        return (q.Key, q.Discussion);
    }
}
