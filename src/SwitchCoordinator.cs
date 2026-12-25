using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sidekick;

internal enum SwitchCaller { Overlay, Follow, Bridge }

internal enum SwitchOutcome
{
    Switched,
    AlreadyActive,
    Busy,
    T3Foreground,
    FocusBlocked,
    Ambiguous,
    NotVisible,
    SidebarOffline,
    Failed
}

internal sealed record SwitchResult(
    SwitchOutcome Outcome,
    ThreadRow[]? Rows = null,
    ThreadRow? Active = null,
    string? Error = null);

// Serializes all Windows UI Automation calls (overlay, auto-follow, ObserveAsync snapshots,
// and LAN Bridge) under one SemaphoreSlim, keeping UI state commits on the caller's Dispatcher
// before releasing the lock.
internal sealed class SwitchCoordinator
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Func<bool> isT3Foreground;
    private readonly Func<CancellationToken, ThreadRow[]> snapshotAction;
    private readonly Func<int, string?, string[]?, CancellationToken, ThreadRow[]> switchAction;
    private volatile bool focusBlocked;

    public bool FocusBlocked => focusBlocked;

    public SwitchCoordinator(
        Func<bool>? isT3Foreground = null,
        Func<CancellationToken, ThreadRow[]>? snapshotAction = null,
        Func<int, string?, string[]?, CancellationToken, ThreadRow[]>? switchAction = null)
    {
        this.isT3Foreground = isT3Foreground ?? Sidebar.IsForeground;
        this.snapshotAction = snapshotAction ?? Sidebar.Snapshot;
        this.switchAction = switchAction ?? Sidebar.Switch;
    }

    public void ClearFocusBlock() => focusBlocked = false;

    public async Task<ThreadRow[]?> SnapshotAsync(
        Func<ThreadRow[], Task> commitOnUi,
        CancellationToken ct,
        bool nonBlocking = true)
    {
        bool entered = nonBlocking
            ? await gate.WaitAsync(0, ct).ConfigureAwait(false)
            : await gate.WaitAsync(Timeout.Infinite, ct).ConfigureAwait(false);
        if (!entered) return null;
        try
        {
            var rows = await Task.Run(() => snapshotAction(ct), ct).ConfigureAwait(false);
            await commitOnUi(rows).ConfigureAwait(false);
            return rows;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<SwitchResult> SwitchAsync(
        SwitchCaller caller,
        int delta,
        string? key,
        string[]? pins,
        Func<ThreadRow[], Task> commitOnUi,
        CancellationToken ct,
        bool waitIfBusy = true)
    {
        if (focusBlocked)
            return new(SwitchOutcome.FocusBlocked, Error: "Switching paused after T3 took focus. Use Resume switching in Sidekick.");

        // Pre-invoke foreground preflight applies to Bridge and auto-follow only;
        // manual overlay F9/F10 still work when T3 is already foreground.
        if (caller is SwitchCaller.Bridge or SwitchCaller.Follow && isT3Foreground())
            return new(SwitchOutcome.T3Foreground, Error: "T3 Code is currently in the foreground.");

        bool entered = waitIfBusy
            ? await gate.WaitAsync(TimeSpan.FromMilliseconds(4500), ct).ConfigureAwait(false)
            : await gate.WaitAsync(0, ct).ConfigureAwait(false);
        if (!entered)
            return new(SwitchOutcome.Busy, Error: "Another thread switch is already in progress.");

        try
        {
            if (focusBlocked)
                return new(SwitchOutcome.FocusBlocked, Error: "Switching paused after T3 took focus. Use Resume switching in Sidekick.");
            if (caller is SwitchCaller.Bridge or SwitchCaller.Follow && isT3Foreground())
                return new(SwitchOutcome.T3Foreground, Error: "T3 Code is currently in the foreground.");

            var after = await Task.Run(() => switchAction(delta, key, pins, ct), ct).ConfigureAwait(false);
            await commitOnUi(after).ConfigureAwait(false);
            var active = after.FirstOrDefault(r => r.Active);
            return new(SwitchOutcome.Switched, after, active);
        }
        catch (FocusChangedException ex)
        {
            focusBlocked = true;
            return new(SwitchOutcome.FocusBlocked, Error: ex.Message);
        }
        catch (OperationCanceledException)
        {
            return new(SwitchOutcome.Failed, Error: "Switch timed out.");
        }
        catch (InvalidOperationException ex)
        {
            var outcome = ClassifyError(ex.Message);
            return new(outcome, Error: ex.Message);
        }
        catch (Exception)
        {
            return new(SwitchOutcome.Failed, Error: "T3 sidebar changed. Try again.");
        }
        finally
        {
            gate.Release();
        }
    }

    private static SwitchOutcome ClassifyError(string message)
    {
        if (message.Contains("same name", StringComparison.OrdinalIgnoreCase)) return SwitchOutcome.Ambiguous;
        if (message.Contains("outside", StringComparison.OrdinalIgnoreCase)) return SwitchOutcome.NotVisible;
        if (message.Contains("Open the T3 Code", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Expand T3", StringComparison.OrdinalIgnoreCase)) return SwitchOutcome.SidebarOffline;
        return SwitchOutcome.Failed;
    }
}
