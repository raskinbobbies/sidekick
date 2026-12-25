using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Sidekick.Bridge;

internal sealed record HandleTarget(
    string Handle,
    string SidebarKey,
    string Title,
    string Project,
    string Status,
    bool Active,
    bool Pinned,
    bool NeedsAttention,
    bool VisibleInSidebar,
    string? EnvironmentId,
    string? ThreadId);

internal enum HandleLookupStatus { Found, StaleEpoch, Unknown }

internal sealed record HandleLookupResult(HandleLookupStatus Status, HandleTarget? Target = null);

// Issues non-reused, monotonically increasing opaque handles (`e<epoch>-h<n>`) scoped to the
// current Bridge process epoch so voice LLMs never handle fragile newline-delimited keys and
// never accidentally hit a recycled handle after reconnect or Bridge restart.
internal sealed class BridgeHandles
{
    private static readonly Regex HandlePattern = new(@"^e(\d+)-h(\d+)$", RegexOptions.CultureInvariant);

    private readonly object sync = new();
    private readonly long epoch;
    private long nextNumber;
    private readonly Dictionary<string, string> identityToHandle = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HandleTarget> handleToTarget = new(StringComparer.Ordinal);

    public long Epoch => epoch;

    public BridgeHandles(long? epoch = null)
    {
        this.epoch = epoch ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    public HandleTarget[] SyncRows(
        IEnumerable<ThreadRow> rows,
        Func<ThreadRow, bool> isPinned,
        Func<ThreadRow, bool> isVisibleInSidebar)
    {
        lock (sync)
        {
            var result = new List<HandleTarget>();
            foreach (var row in rows)
            {
                var identity = row.Identity;
                if (!identityToHandle.TryGetValue(identity, out var handle))
                {
                    // Also check if this row just gained/lost an MCP Id for the same SidebarKey.
                    if (row.Id != null && identityToHandle.Remove(row.Key, out var existingByKey))
                    {
                        handle = existingByKey;
                        identityToHandle[identity] = handle;
                    }
                    else
                    {
                        handle = $"e{epoch}-h{++nextNumber}";
                        identityToHandle[identity] = handle;
                    }
                }

                var target = new HandleTarget(
                    Handle: handle,
                    SidebarKey: row.Key,
                    Title: row.Title,
                    Project: row.Project,
                    Status: row.Status,
                    Active: row.Active,
                    Pinned: isPinned(row),
                    NeedsAttention: row.NeedsAttention,
                    VisibleInSidebar: isVisibleInSidebar(row),
                    EnvironmentId: row.EnvironmentId,
                    ThreadId: row.Id);

                handleToTarget[handle] = target;
                result.Add(target);
            }
            return result.ToArray();
        }
    }

    public HandleLookupResult Resolve(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
            return new(HandleLookupStatus.Unknown);

        var match = HandlePattern.Match(handle.Trim());
        if (!match.Success)
            return new(HandleLookupStatus.Unknown);

        if (!long.TryParse(match.Groups[1].Value, out var parsedEpoch) || parsedEpoch != epoch)
            return new(HandleLookupStatus.StaleEpoch);

        lock (sync)
        {
            return handleToTarget.TryGetValue(match.Value, out var target)
                ? new(HandleLookupStatus.Found, target)
                : new(HandleLookupStatus.Unknown);
        }
    }
}
