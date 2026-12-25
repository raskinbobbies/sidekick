using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Sidekick.Tests;

public sealed class SwitchCoordinatorTests
{
    private static readonly ThreadRow First = new("Voice bridge", "Sidekick", "Working", true);
    private static readonly ThreadRow Second = new("Storage backend", "BrainDump", "Input", false);

    [Fact]
    public void ForegroundPidCheckNeverTouchesForeignElevatedProcesses()
    {
        var t3Pids = new HashSet<int> { 4242, 4343 };
        Assert.True(Sidebar.IsForegroundPid(4242, t3Pids));
        Assert.False(Sidebar.IsForegroundPid(99999, t3Pids)); // Elevated/inaccessible game PID
        Assert.False(Sidebar.IsForegroundPid(0, t3Pids));
        Assert.False(Sidebar.IsForegroundPid(-1, t3Pids));
    }

    [Fact]
    public async Task T3ForegroundBlocksBridgeAndFollowWithZeroInvokeCallsButAllowsOverlay()
    {
        int invokes = 0;
        var coord = new SwitchCoordinator(
            isT3Foreground: () => true,
            snapshotAction: _ => [First, Second],
            switchAction: (_, _, _, _) =>
            {
                Interlocked.Increment(ref invokes);
                return [First with { Active = false }, Second with { Active = true }];
            });

        var bridgeRes = await coord.SwitchAsync(SwitchCaller.Bridge, 0, Second.Key, null, _ => Task.CompletedTask, default);
        Assert.Equal(SwitchOutcome.T3Foreground, bridgeRes.Outcome);

        var followRes = await coord.SwitchAsync(SwitchCaller.Follow, 0, Second.Key, null, _ => Task.CompletedTask, default);
        Assert.Equal(SwitchOutcome.T3Foreground, followRes.Outcome);
        Assert.Equal(0, invokes);

        // Manual overlay F9/F10 still works when T3 is already foreground.
        var overlayRes = await coord.SwitchAsync(SwitchCaller.Overlay, 1, null, null, _ => Task.CompletedTask, default);
        Assert.Equal(SwitchOutcome.Switched, overlayRes.Outcome);
        Assert.Equal(1, invokes);
    }

    [Fact]
    public async Task FocusStealBlocksAllCallersAndCanBeClearedWithoutRestart()
    {
        bool failOnce = true;
        var coord = new SwitchCoordinator(
            isT3Foreground: () => false,
            snapshotAction: _ => [First, Second],
            switchAction: (_, _, _, _) =>
            {
                if (failOnce) { failOnce = false; throw new FocusChangedException(); }
                return [First with { Active = false }, Second with { Active = true }];
            });

        var first = await coord.SwitchAsync(SwitchCaller.Bridge, 0, Second.Key, null, _ => Task.CompletedTask, default);
        Assert.Equal(SwitchOutcome.FocusBlocked, first.Outcome);
        Assert.True(coord.FocusBlocked);

        // Subsequent calls from every caller are blocked until explicitly cleared.
        Assert.Equal(SwitchOutcome.FocusBlocked,
            (await coord.SwitchAsync(SwitchCaller.Overlay, 1, null, null, _ => Task.CompletedTask, default)).Outcome);
        Assert.Equal(SwitchOutcome.FocusBlocked,
            (await coord.SwitchAsync(SwitchCaller.Follow, 0, Second.Key, null, _ => Task.CompletedTask, default)).Outcome);

        coord.ClearFocusBlock();
        Assert.False(coord.FocusBlocked);

        var recovered = await coord.SwitchAsync(SwitchCaller.Bridge, 0, Second.Key, null, _ => Task.CompletedTask, default);
        Assert.Equal(SwitchOutcome.Switched, recovered.Outcome);
    }

    [Fact]
    public async Task ConcurrentSwitchesAndSnapshotsAreStrictlySerialized()
    {
        int active = 0;
        int maxConcurrent = 0;
        var coord = new SwitchCoordinator(
            isT3Foreground: () => false,
            snapshotAction: _ =>
            {
                int now = Interlocked.Increment(ref active);
                maxConcurrent = Math.Max(maxConcurrent, now);
                Thread.Sleep(25);
                Interlocked.Decrement(ref active);
                return [First, Second];
            },
            switchAction: (_, _, _, _) =>
            {
                int now = Interlocked.Increment(ref active);
                maxConcurrent = Math.Max(maxConcurrent, now);
                Thread.Sleep(25);
                Interlocked.Decrement(ref active);
                return [First with { Active = false }, Second with { Active = true }];
            });

        var tasks = new List<Task>();
        for (int i = 0; i < 6; i++)
        {
            tasks.Add(coord.SwitchAsync(SwitchCaller.Bridge, 0, Second.Key, null, _ => Task.CompletedTask, default));
            tasks.Add(coord.SnapshotAsync(_ => Task.CompletedTask, default, nonBlocking: false));
        }
        await Task.WhenAll(tasks);
        Assert.Equal(1, maxConcurrent);
    }

    [Fact]
    public void MergePreservesLiveSidebarStatusOnUnpinnedRowsAndAttachesIds()
    {
        var liveSidebar = new[]
        {
            new ThreadRow("Build UI", "Website", "Done", true),
            new ThreadRow("Storage", "BrainDump", "Working", false)
        };
        var staleCatalog = new[]
        {
            new ThreadRow("Build UI", "Website", "Working", false, "id-1", "run-1", "env-1"),
            new ThreadRow("Storage", "BrainDump", "Input", false, "id-2", "run-2", "env-1")
        };

        // Only BrainDump is pinned.
        var merged = Attention.MergeRows(liveSidebar, staleCatalog, r => r.Project == "BrainDump");

        var website = merged.Single(r => r.Project == "Website");
        Assert.Equal("Done", website.Status); // Live 3s UIA status stays authoritative!
        Assert.Equal("id-1", website.Id);     // Catalog ID still attached for read_thread!

        var brainDump = merged.Single(r => r.Project == "BrainDump");
        Assert.Equal("Input", brainDump.Status); // Pinned row takes active MCP status.
        Assert.Equal("id-2", brainDump.Id);
    }

    [Fact]
    public void AttentionMigratesBaselineAcrossIdentityShiftWithoutDuplicateOrLostAlerts()
    {
        var feed = new Attention();
        var sidebarDone = new ThreadRow("Build UI", "Website", "Done", false);
        Assert.Null(feed.Observe([sidebarDone]));
        Assert.Empty(feed.Inbox);

        // Catalog connects and attaches Id + Run while status stays Done -> must NOT duplicate alert!
        var withCatalogId = sidebarDone with { Id = "id-1", EnvironmentId = "env-1", Run = "run-1" };
        Assert.Null(feed.Observe([withCatalogId]));
        Assert.Empty(feed.Inbox);

        // Real transition to Failed must still alert immediately!
        var failed = withCatalogId with { Status = "Failed", Run = "run-2" };
        Assert.Equal(failed.Identity, feed.Observe([failed])?.Identity);
        Assert.Single(feed.Inbox);
    }
}
