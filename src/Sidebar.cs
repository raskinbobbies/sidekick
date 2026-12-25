using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

namespace Sidekick;

internal sealed record ThreadRow(string Title, string Project, string Status, bool Active = false, string? Id = null,
    string? Run = null, string? EnvironmentId = null)
{
    public string Key => Project + "\n" + Title;
    public string Identity => Id == null ? Key : EnvironmentId + "/" + Id;
    public static ThreadRow Parse(string label, bool active)
    {
        int end = label.LastIndexOf(", ", StringComparison.Ordinal);
        var project = end < 0 ? "" : label[(end + 2)..];
        var title = end < 0 ? label : label[..end];
        string state = "No status";
        int index = title.LastIndexOf(", ", StringComparison.Ordinal);
        if (index > 0 && title[(index + 2)..] is "Working" or "Done" or "Failed" or "Waiting" or "Approval" or "Input" or "Pending" or "Setting up" or "Goal" or "Needs you" or "Request" or "Limited" or "Woke")
        {
            state = title[(index + 2)..];
            title = title[..index];
        }
        return new(title, project, state, active);
    }

    public static ThreadRow FromStatus(string title, string project, string status, string id, string? run, string environment, bool waiting)
        => new(title, project, waiting ? "Needs input" : status switch
        {
            "running" => "Working",
            "completed" => "Done",
            "failed" => "Failed",
            "waiting" => "Waiting",
            "queued" => "Queued",
            "idle" => "Idle",
            "interrupted" => "Interrupted",
            "cancelled" => "Cancelled",
            "starting" or "preparing" => "Starting",
            _ => "No status"
        }, false, id, run, environment);

    public bool NeedsAttention => Status is "Approval" or "Input" or "Needs you" or "Request" or "Limited" or "Needs input" or "Failed";
}

internal sealed class FocusChangedException() : InvalidOperationException("Switching paused because T3 took focus.");

internal static class Sidebar
{
    private delegate bool WindowCallback(nint hwnd, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);

    internal static HashSet<int> T3ProcessIds()
    {
        var processes = new HashSet<int>();
        using var self = Process.GetCurrentProcess();
        foreach (var p in Process.GetProcessesByName("T3 Code (Beta)").Concat(Process.GetProcessesByName("T3 Code")))
        {
            using (p)
            {
                try { if (p.SessionId == self.SessionId) processes.Add(p.Id); }
                catch (InvalidOperationException) { }
            }
        }
        return processes;
    }

    // Never open or query the foreground process handle directly (elevated/anti-cheat games
    // like MapleStory can throw Win32Exception/InvalidOperationException). Match against T3's own PIDs.
    internal static bool IsForegroundPid(int foregroundPid, IReadOnlySet<int> t3Pids)
        => foregroundPid > 0 && t3Pids.Contains(foregroundPid);

    public static bool IsForeground()
    {
        GetWindowThreadProcessId(Native.GetForegroundWindow(), out int pid);
        return IsForegroundPid(pid, T3ProcessIds());
    }

    private static nint Desktop()
    {
        var processes = T3ProcessIds();
        nint result = 0;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            GetWindowThreadProcessId(h, out var pid);
            if (!processes.Contains(pid) || !Native.GetWindowRect(h, out var r) || r.Right - r.Left < 360 || r.Bottom - r.Top < 250) return true;
            result = h;
            return false;
        }, 0);
        if (result == 0) throw new InvalidOperationException("Open the T3 Code desktop app.");
        return result;
    }
    private sealed record Item(AutomationElement Element, ThreadRow Row, string Label);

    private static readonly object CacheSync = new();
    private static nint cachedWindow;
    private static AutomationElement? cachedSidebarRoot;
    private static Item[] cachedItems = [];

    private static bool IsActiveClass(string? className)
        => !string.IsNullOrEmpty(className) && className.Split(' ').Contains("bg-sidebar-row-active");

    private static Item[] ReadFromRoot(AutomationElement searchRoot)
    {
        var request = new CacheRequest();
        request.Add(AutomationElement.NameProperty);
        request.Add(AutomationElement.ClassNameProperty);
        using var cache = request.Activate();
        var buttons = searchRoot.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
        var items = new List<Item>();
        foreach (AutomationElement b in buttons)
        {
            string style = b.Cached.ClassName;
            if (!style.StartsWith("group/sidebar-row ", StringComparison.Ordinal)) continue;
            string label = b.Cached.Name;
            if (string.IsNullOrWhiteSpace(label)) continue;
            items.Add(new(b, ThreadRow.Parse(label, IsActiveClass(style)), label));
        }
        return items.ToArray();
    }

    // Walks up from sidebar rows to find the smallest common container (avoiding crawling
    // the entire Electron chat-history DOM on every snapshot).
    private static AutomationElement? TryFindSidebarContainer(nint handle, Item[] items)
    {
        if (items.Length == 0) return null;
        try
        {
            var walker = TreeWalker.RawViewWalker;
            var windowRoot = AutomationElement.FromHandle(handle);
            // Walk up to 6 ancestors from the first row; pick the highest container that
            // still sits below the window root (typically the sidebar <aside>/nav container)
            // and verify it contains all discovered rows.
            var candidates = new List<AutomationElement>();
            var cur = walker.GetParent(items[0].Element);
            for (int depth = 0; depth < 8 && cur != null && !Automation.Compare(cur, windowRoot); depth++)
            {
                candidates.Add(cur);
                cur = walker.GetParent(cur);
            }
            for (int i = candidates.Count - 1; i >= 0; i--)
            {
                var candidate = candidates[i];
                var check = ReadFromRoot(candidate);
                if (check.Length >= items.Length)
                    return candidate;
            }
        }
        catch { }
        return null;
    }

    private static Item[] Read(nint handle)
    {
        AutomationElement? scopedRoot;
        lock (CacheSync)
        {
            scopedRoot = cachedWindow == handle ? cachedSidebarRoot : null;
        }

        if (scopedRoot != null)
        {
            try
            {
                var fastItems = ReadFromRoot(scopedRoot);
                if (fastItems.Length > 0)
                {
                    lock (CacheSync)
                    {
                        cachedWindow = handle;
                        cachedItems = fastItems;
                    }
                    return fastItems;
                }
            }
            catch
            {
                // Scoped sidebar element invalidated (e.g., T3 reloaded); fall back to full window.
            }
        }

        var root = AutomationElement.FromHandle(handle);
        var items = ReadFromRoot(root);
        var container = items.Length > 0 ? TryFindSidebarContainer(handle, items) : null;
        lock (CacheSync)
        {
            cachedWindow = handle;
            cachedSidebarRoot = container;
            cachedItems = items;
        }
        return items;
    }

    // Always run UI Automation off the WPF dispatcher. Chromium can take a moment
    // to expose its tree after the first accessibility query.
    private static Item[] Available(nint h, CancellationToken token)
    {
        var items = Read(h);
        if (items.Length == 0) { Thread.Sleep(320); token.ThrowIfCancellationRequested(); items = Read(h); }
        if (items.Length == 0) throw new InvalidOperationException("Expand T3’s sidebar to show threads.");
        return items;
    }
    public static ThreadRow[] Snapshot(CancellationToken token) => Available(Desktop(), token).Select(x => x.Row).ToArray();

    public static int Choose(ThreadRow[] rows, int delta, string? key, IReadOnlyList<string>? pins)
    {
        var choices = pins == null ? rows : pins.Select(p => rows.FirstOrDefault(x => x.Key == p)).OfType<ThreadRow>().ToArray();
        if (choices.Length == 0) throw new InvalidOperationException("No pinned threads in T3’s sidebar.");
        if (key == null)
        {
            int current = Array.FindIndex(choices, x => x.Active);
            if (current < 0 && pins == null) throw new InvalidOperationException("Choose a thread in Sidekick first.");
            key = choices[current < 0 ? (delta > 0 ? 0 : choices.Length - 1) : (current + delta + choices.Length) % choices.Length].Key;
        }
        int match = Array.FindIndex(rows, r => r.Key == key);
        if (match < 0) throw new InvalidOperationException("Thread is outside T3’s sidebar.");
        if (Array.FindLastIndex(rows, r => r.Key == key) != match) throw new InvalidOperationException("Two threads have the same name.");
        return match;
    }

    private static ThreadRow[]? TryFastSwitch(nint window, int delta, string? key, string[]? pins, CancellationToken token)
    {
        Item[] items;
        lock (CacheSync)
        {
            if (cachedWindow != window || cachedItems.Length == 0) return null;
            items = cachedItems;
        }

        var rows = items.Select(x => x.Row).ToArray();
        int idx;
        try { idx = Choose(rows, delta, key, pins); }
        catch { return null; }

        var pick = items[idx];
        try
        {
            var currentName = pick.Element.Current.Name;
            var currentClass = pick.Element.Current.ClassName;
            if (currentName != pick.Label || !currentClass.StartsWith("group/sidebar-row ", StringComparison.Ordinal))
                return null;
            if (IsActiveClass(currentClass))
                return UpdateCachedActive(window, items, pick.Row.Key);
            if (!pick.Element.TryGetCurrentPattern(InvokePattern.Pattern, out var action))
                return null;

            token.ThrowIfCancellationRequested();
            var before = Native.GetForegroundWindow();
            ((InvokePattern)action).Invoke();

            // Fast single-element confirmation (~15-30 ms) without re-crawling the full DOM.
            for (int i = 0; i < 35; i++)
            {
                Thread.Sleep(15);
                token.ThrowIfCancellationRequested();
                if (before != window && Native.GetForegroundWindow() == window) throw new FocusChangedException();
                if (IsActiveClass(pick.Element.Current.ClassName))
                    return UpdateCachedActive(window, items, pick.Row.Key);
            }
            return null;
        }
        catch (FocusChangedException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null; // Stale cached element; fall back to fresh sidebar read.
        }
    }

    private static ThreadRow[] UpdateCachedActive(nint window, Item[] items, string activeKey)
    {
        var updated = items.Select(x => x with { Row = x.Row with { Active = x.Row.Key == activeKey } }).ToArray();
        lock (CacheSync)
        {
            if (cachedWindow == window) cachedItems = updated;
        }
        return updated.Select(x => x.Row).ToArray();
    }

    public static ThreadRow[] Switch(int delta, string? key, string[]? pins, CancellationToken token)
    {
        nint window = Desktop();
        // Fast path: invoke cached AutomationElement directly and confirm via single property read.
        if (TryFastSwitch(window, delta, key, pins, token) is { } fastRows)
            return fastRows;

        var items = Available(window, token);
        var rows = items.Select(x => x.Row).ToArray();
        var pick = items[Choose(rows, delta, key, pins)];
        if (pick.Row.Active) return rows;
        if (!pick.Element.TryGetCurrentPattern(InvokePattern.Pattern, out var action) ||
            pick.Element.Current.Name != pick.Label ||
            !pick.Element.Current.ClassName.StartsWith("group/sidebar-row ", StringComparison.Ordinal))
            throw new InvalidOperationException("T3 changed. Try again.");
        token.ThrowIfCancellationRequested();
        var before = Native.GetForegroundWindow();
        ((InvokePattern)action).Invoke();
        for (int i = 0; i < 35; i++)
        {
            Thread.Sleep(15);
            token.ThrowIfCancellationRequested();
            if (before != window && Native.GetForegroundWindow() == window) throw new FocusChangedException();
            try
            {
                if (IsActiveClass(pick.Element.Current.ClassName))
                    return UpdateCachedActive(window, items, pick.Row.Key);
            }
            catch
            {
                var after = Read(window);
                if (after.Any(x => x.Row.Active && x.Row.Key == pick.Row.Key))
                    return after.Select(x => x.Row).ToArray();
            }
        }
        throw new InvalidOperationException("T3 selection was not confirmed.");
    }
}
