using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Sidekick;

public partial class MainWindow
{
    private readonly DispatcherTimer watchTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer catalogTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly CancellationTokenSource lifetime = new();
    private readonly SwitchCoordinator coordinator = new();
    private readonly Attention feed = new();
    private readonly FollowPolicy policy = new();
    private readonly HashSet<string> pins = new();
    private WatchPreferences prefs = new();
    private ThreadRow[] sidebar = [], catalog = [];
    private ThreadRow[] rows = [];
    private ThreadRow? Selected => sidebar.FirstOrDefault(r => r.Active);
    private bool observing, switching, refreshingCatalog, stale = true, catalogStale, designer;
    private long revision, nextServer, nextDiscussion, noticeUntil, quietUntil;
    private string? threadMessage, notice, detail, latest, sourceTitle;
    private CancellationTokenSource? switchToken, connection;
    private T3Monitor? server;
    private int pendingSteps;
    internal void DemoThreads()
    {
        if (!designer) return;
        sidebar = [new("Review the search experience","Notes","Working",true),
                 new("Update keyboard shortcuts","Sidekick","Input"),
                 new("Test the settings panel","Sidekick","Done"),
                 new("Fix export formatting","Notes","No status")];
        stale = false;
        Merge(); RenderRows(); PaintCaption();
    }

    private void InitializeThreads(bool check)
    {
        designer = check;
        prefs = check ? new() : WatchPreferences.Read();
        foreach (var p in (prefs.Pins ?? []).Take(5)) pins.Add(p);
        Follow.IsChecked = prefs.Follow;
        PreviousButton.Content = Art.Arrow(false);
        NextButton.Content = Art.Arrow(true);
        ShowTab(ThreadsTab);
        InitializeBridge(check);
        if (check) return;
        watchTimer.Tick += (_, _) => _ = ObserveAsync();
        watchTimer.Start();
        catalogTimer.Tick += (_, _) => _ = RefreshCatalogAsync();
        catalogTimer.Start();
        Dispatcher.InvokeAsync(() => _ = ObserveAsync(), DispatcherPriority.Background);
    }
    private void CloseThreads()
    {
        watchTimer.Stop();
        catalogTimer.Stop();
        CloseBridge();
        lifetime.Cancel(); CancelSwitch();
        connection?.Cancel();
        if (server != null) _ = server.DisposeAsync();
    }
    private void ShowTab(object sender)
    {
        foreach (var (tab, panel) in new (Button, FrameworkElement)[] { (ThreadsTab, ThreadsPanel), (InboxTab, InboxPanel), (PhoneTab, PhonePanel), (ControlsTab, SettingsPanel), (TestTab, TestsPanel) })
        {
            panel.Visibility = sender == tab ? Visibility.Visible : Visibility.Collapsed;
            tab.Foreground = sender == tab ? Art.Lime : Art.Muted;
        }
        Counts.Visibility = sender == TestTab ? Visibility.Visible : Visibility.Collapsed;
        WatchStatus.Visibility = sender != TestTab ? Visibility.Visible : Visibility.Collapsed;
        if (sender == InboxTab) InboxTab.Content = "Inbox";
        if (sender == PhoneTab) RefreshBridgeUi();
        RenderRows();
    }
    private void SaveWatch()
    {
        prefs = prefs with { Pins = pins.ToArray(), Follow = Follow.IsChecked == true };
        if (!designer && !prefs.Save()) threadMessage = "Could not save thread preferences.";
    }
    private void FollowClick(object sender, RoutedEventArgs e)
    {
        policy.Reset(); latest = null; nextDiscussion = 0;
        CancelSwitch(); SaveWatch(); RenderRows();
    }
    private void SourceClick(object sender, RoutedEventArgs e)
    {
        if (prefs.Source != null) prefs = prefs with { Source = null };
        else
        {
            string value;
            try { value = Clipboard.GetText().Trim(); } catch { value = ""; }
            if (Discussion.ParseLink(value) == null) { Status.Text = "Copy a local T3 thread link, then paste it here."; return; }
            prefs = prefs with { Source = value }; Follow.IsChecked = true;
        }
        sourceTitle = null;
        FollowClick(sender, e);
        _ = ObserveAsync();
    }
    private void FilterChanged(object sender, TextChangedEventArgs e)
    {
        if (!updating) RenderRows();
    }
    private bool Pinned(ThreadRow row) => pins.Contains(WatchPreferences.Hash(row.Key));
    private void Pin(ThreadRow row)
    {
        string key = WatchPreferences.Hash(row.Key);
        if (!pins.Remove(key))
        {
            if (pins.Count >= 5) { Status.Text = "Unpin one of the five threads first."; return; }
            pins.Add(key);
        }
        SaveWatch(); nextServer = 0; RenderRows();
    }
    private void ClearInbox(object sender, RoutedEventArgs e) { feed.Inbox.Clear(); RenderRows(); }
    private void PreviousClick(object sender, RoutedEventArgs e) => Navigate(-1);
    private void NextClick(object sender, RoutedEventArgs e) => Navigate(1);
    private void CancelSwitch()
    {
        revision++; pendingSteps = 0; policy.Reset(); switchToken?.Cancel();
    }
    private void Announce(string title, string message, int duration = 5000)
    {
        notice = title; detail = message; noticeUntil = Now + duration;
    }
    private (string, string, Brush) ThreadCaption()
    {
        if (noticeUntil > Now && notice != null) return (notice, detail ?? "", Art.Amber);
        if (stale) return ("T3 sidebar unavailable", "Open T3 and show threads", Art.Muted);
        if (Selected is not { } selected) return ("Choose a thread", "Open Sidekick · Threads", Art.Muted);
        var row = rows.FirstOrDefault(r => r.Key == selected.Key) ?? selected;
        var state = row.Status == "No status" ? "" : row.Status + "  ·  ";
        return (row.Title, state + row.Project, row.NeedsAttention ? Art.Amber : Art.Lime);
    }
    private void PaintCaption()
    {
        if (test != null || moving || run.State is not (Phase.Ready or Phase.Off)) return;
        var (title, sub, color) = ThreadCaption();
        Preview.Update(title, sub, color); overlay.Badge.Update(title, sub, color);
        Status.Text = threadMessage ?? (warning.Length > 0 ? warning : run.Active ?
            (gameWindow != 0 && AssistEnabled ? "Game helper on. F9 next, F10 previous." : "Overlay on. F9 next, F10 previous.") : "Start the overlay for in-game switching.");
    }
    private void Merge()
    {
        rows = Attention.MergeRows(sidebar, catalog, Pinned);
    }

    private void ResumeSwitchClick(object sender, RoutedEventArgs e)
    {
        coordinator.ClearFocusBlock();
        threadMessage = "Background switching resumed.";
        RenderRows();
        PaintCaption();
    }

    private async void Navigate(int delta, string? key = null, bool automatic = false)
    {
        if (closed || test != null || moving) return;
        if (run.Listening) { Status.Text = "Finish the mic test before switching."; return; }
        if (coordinator.FocusBlocked) { Status.Text = "Switching paused after T3 took focus."; RenderRows(); return; }
        if (!automatic) policy.Manual(Now);
        if (switching)
        {
            if (!automatic && key == null) pendingSteps = Math.Clamp(pendingSteps + delta, -10, 10);
            return;
        }
        switching = true;
        revision++;
        switchToken = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        switchToken.CancelAfter(4500);
        var token = switchToken.Token;
        try
        {
            var caller = automatic ? SwitchCaller.Follow : SwitchCaller.Overlay;
            var res = await coordinator.SwitchAsync(
                caller,
                delta,
                key,
                null,
                after => Dispatcher.InvokeAsync(() =>
                {
                    if (closed) return;
                    sidebar = after;
                    stale = false;
                    revision++;
                    Merge();
                }).Task,
                token);

            if (closed || token.IsCancellationRequested) return;
            if (res.Outcome is SwitchOutcome.Switched or SwitchOutcome.AlreadyActive)
            {
                threadMessage = null;
                if (Selected is { } current)
                {
                    int index = Array.IndexOf(sidebar, current);
                    Announce(current.Title, $"{index + 1} of {sidebar.Length}  ·  {current.Project}", 2400);
                    AssistProtocol.SetPropW(Native.Handle(this), "Sidekick.Thread.Index", index + 1);
                }
                RenderRows(); PaintCaption();
            }
            else if (res.Outcome != SwitchOutcome.T3Foreground)
            {
                threadMessage = res.Error ?? "T3 sidebar changed. Try again.";
                Announce("Couldn’t switch", threadMessage);
                RenderRows(); PaintCaption();
            }
        }
        finally
        {
            switching = false;
            switchToken.Dispose(); switchToken = null;
            if (!closed && pendingSteps != 0)
            {
                int step = Math.Sign(pendingSteps); pendingSteps -= step;
                Navigate(step);
            }
        }
    }

    private async Task RefreshCatalogAsync()
    {
        if (closed || refreshingCatalog || server is not { } remote || connection == null) return;
        refreshingCatalog = true;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
            deadline.CancelAfter(8500);
            var latestCatalog = await remote.Catalog(deadline.Token);
            if (closed || server != remote) return;
            catalog = latestCatalog;
            catalogStale = false;
            Merge();
            RenderRows();
        }
        catch (OperationCanceledException) when (closed || connection == null) { }
        catch (Exception ex)
        {
            if (server != remote) return;
            if (T3Monitor.IsAuthRevokedException(ex))
            {
                Disconnect("Read authorization revoked. Reconnect in Threads.");
            }
            else
            {
                catalogStale = true;
            }
        }
        finally
        {
            refreshingCatalog = false;
        }
    }

    private async Task ObserveAsync()
    {
        if (closed || observing || switching || test != null || moving) return;
        observing = true;
        try
        {
            long start = revision;
            var ct = lifetime.Token;
            try
            {
                await coordinator.SnapshotAsync(
                    snapshot => Dispatcher.InvokeAsync(() =>
                    {
                        if (closed || revision != start) return;
                        var before = Selected?.Key;
                        sidebar = snapshot;
                        stale = false;
                        if (before != null && before != Selected?.Key) policy.Manual(Now);
                    }).Task,
                    ct,
                    nonBlocking: true);
                if (closed || revision != start) return;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception) { if (revision != start) return; stale = true; sidebar = []; }
            if (server is { } remote && connection != null && Now >= nextServer)
            {
                nextServer = Now + 10000;
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
                    deadline.CancelAfter(8500);
                    var updated = catalog.ToArray();
                    using var slots = new SemaphoreSlim(2);
                    await Task.WhenAll(updated.Select(async (r, i) =>
                    {
                        if (!Pinned(r)) return;
                        await slots.WaitAsync(deadline.Token);
                        try { updated[i] = await remote.Check(r, deadline.Token); } finally { slots.Release(); }
                    }));
                    if (server == remote) { catalog = updated; catalogStale = false; }
                }
                catch (Exception ex)
                {
                    if (server == remote)
                    {
                        if (T3Monitor.IsAuthRevokedException(ex))
                            Disconnect("Read authorization revoked. Reconnect in Threads.");
                        else
                            catalogStale = true;
                    }
                }
            }
            if (closed || revision != start) return;
            Merge();
            bool quiet = quietUntil > Now;
            var important = feed.Observe(rows.Where(r => pins.Count == 0 ? sidebar.Any(s => s.Key == r.Key) : Pinned(r)));
            if (important != null)
            {
                if (!InboxPanel.IsVisible) InboxTab.Content = "Inbox •";
                if (!quiet && run.Active && !run.Listening) Announce(important.Title, important.Status + "  ·  " + important.Project);
                if (!quiet && important.NeedsAttention && prefs.Follow && run.Active) policy.Offer(important.Key, false, Now);
            }
            if (!quiet && prefs.Follow && run.Active && prefs.Source is string source && Now >= nextDiscussion)
            {
                nextDiscussion = Now + 9000;
                try
                {
                    var message = await Discussion.Latest(source, ct);
                    if (closed || prefs.Source != source || !prefs.Follow || !run.Active) return;
                    sourceTitle = message.Name;
                    var prior = latest;
                    latest = message.Fingerprint;
                    if (prior != null && prior != latest && message.Text.Length > 0)
                    {
                        string env = Discussion.ParseLink(source)!.Value.Environment;
                        var match = await Discussion.Resolve(message.Text, env, sidebar, ct);
                        if (match != null && start == revision && run.Active && prefs.Follow && prefs.Source == source)
                            policy.Offer(match, true, Now);
                    }
                }
                catch (Exception) { sourceTitle = "Source unavailable"; latest = null; }
            }
            if (closed || revision != start) return;
            RenderRows();
            PaintCaption();
            var follow = policy.Take(Now, !quiet && prefs.Follow && run.Active && !run.Listening && !stale && !switching && !IsActive && !Sidebar.IsForeground());
            if (follow is { } target && target.Key != Selected?.Key &&
                sidebar.Any(r => r.Key == target.Key) && (target.Discussion || rows.Any(r => r.Key == target.Key && r.NeedsAttention)))
                Navigate(0, target.Key, true);
        }
        finally { observing = false; }
    }
    private async void ConnectClick(object sender, RoutedEventArgs e)
    {
        if (connection != null) { Disconnect("Read connection closed."); return; }
        var current = connection = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        current.CancelAfter(TimeSpan.FromMinutes(3));
        ConnectButton.Content = "Cancel sign-in";
        threadMessage = "Choose Read only in T3. No messages will be sent.";
        PaintCaption();
        try
        {
            var remote = await T3Monitor.Connect(current.Token);
            if (connection != current) { await remote.DisposeAsync(); return; }
            server = remote;
            var results = await remote.Catalog(current.Token);
            if (connection != current) return;
            current.CancelAfter(Timeout.Infinite);
            catalog = results;
            nextServer = 0;
            ConnectButton.Content = "Disconnect";
            threadMessage = "Read-only session connected.";
            Merge(); RenderRows(); PaintCaption();
        }
        catch (Exception) { if (connection == current && !closed) Disconnect("Couldn’t connect. Check T3 and try again."); }
    }
    private void Disconnect(string message)
    {
        connection?.Cancel(); connection?.Dispose(); connection = null;
        var old = server;
        server = null;
        if (old != null) _ = old.DisposeAsync();
        catalog = []; feed.Reset(); policy.Reset(); notice = null;
        ConnectButton.Content = "Connect read-only";
        threadMessage = message;
        Merge(); RenderRows(); PaintCaption();
    }

    private void RenderRows()
    {
        if (closed) return;
        ResumeSwitchButton.Visibility = coordinator.FocusBlocked ? Visibility.Visible : Visibility.Collapsed;
        WatchStatus.Text = stale ? "Sidebar offline" : $"{sidebar.Length} in T3   ·   {pins.Count}/5 pinned" + (catalogStale ? "   ·   Catalog stale" : "");
        SearchHint.Visibility = Filter.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        SourceName.Text = prefs.Source == null ? "" : sourceTitle ?? "Linked discussion";
        SourceName.ToolTip = sourceTitle;
        SourceButton.Content = prefs.Source == null ? "Paste discussion link" : "Unlink";
        SourceButton.ToolTip = "Follow a local T3 conversation. Reads its latest message in memory while the overlay is active.";
        ThreadHint.Text = stale ? "Show the T3 desktop sidebar to switch threads." : pins.Count == 0 ?
            "Watching sidebar threads. Pin up to five to narrow alerts." : "Only pinned threads alert you. Arrows still cycle the whole sidebar.";
        Digest.Text = $"{rows.Count(r => r.NeedsAttention)} need attention   ·   {rows.Count(r => r.Status == "Working")} working   ·   {feed.Inbox.Count} updates";
        if (ThreadsPanel.Visibility == Visibility.Visible)
        {
            var filtered = rows.Where(r => r.Key.Contains(Filter.Text.Trim(), StringComparison.OrdinalIgnoreCase)).OrderByDescending(Pinned).ToList();
            var signature = string.Join("\n", filtered.Select(r => r.Identity + " " + r.Status + " " + r.Active + " " + Pinned(r) + r.Key));
            if (ThreadItems.Tag as string != signature)
            {
                ThreadItems.Tag = signature;
                ThreadItems.Children.Clear();
                foreach (var r in filtered) ThreadItems.Children.Add(RowControl(r, null));
                if (filtered.Count == 0) ThreadItems.Children.Add(Empty(stale ? "Waiting for T3 Code…" : "No matching conversations."));
            }
        }
        if (InboxPanel.Visibility == Visibility.Visible)
        {
            Notices.Children.Clear();
            foreach (var n in feed.Inbox) Notices.Children.Add(RowControl(n.Row, n.When));
            if (feed.Inbox.Count == 0) Notices.Children.Add(Empty("Completed turns and requests for input will appear here."));
        }
    }
    private static TextBlock Empty(string text) => new() { Text = text, Foreground = Art.Muted, Margin = new Thickness(4, 15, 0, 0), FontSize = 13 };
    private FrameworkElement RowControl(ThreadRow r, DateTime? at)
    {
        var line = new DockPanel { Margin = new Thickness(0, 0, 2, 4) };
        bool visible = sidebar.Any(s => s.Key == r.Key);
        if (at == null)
        {
            var pin = new Button
            {
                Content = Pinned(r) ? "★" : "☆",
                FontSize = 17,
                Width = 38,
                Padding = new Thickness(0),
                Foreground = Pinned(r) ? Art.Lime : Art.Muted,
                Background = Brushes.Transparent,
                ToolTip = Pinned(r) ? "Unpin" : "Pin for alerts"
            };
            pin.Click += (_, _) => Pin(r);
            line.Children.Add(pin);
        }
        var state = new TextBlock
        {
            Text = r.Status == "No status" ? "" : r.Status,
            Foreground = r.NeedsAttention ? Art.Amber : Art.Muted,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0)
        };
        DockPanel.SetDock(state, Dock.Right); line.Children.Add(state);
        var content = new StackPanel { Width = 340 };
        content.Children.Add(new TextBlock { Text = r.Title, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13 });
        content.Children.Add(new TextBlock
        {
            Text = (at?.ToString("HH:mm   ") ?? "") + r.Project + (visible ? "" : "   ·   Outside sidebar"),
            FontSize = 11,
            Foreground = Art.Muted,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var button = new Button
        {
            Content = content,
            ToolTip = r.Title,
            Padding = new Thickness(6, 4, 6, 4),
            Background = r.Active ? Art.Color("#25352C") : Art.Color("#1C2028"),
            Foreground = r.Active ? Art.Lime : Brushes.White
        };
        button.Click += (_, _) =>
        {
            if (sidebar.Any(s => s.Key == r.Key)) { Navigate(0, r.Key); return; }
            if (server != null && Guid.TryParse(r.EnvironmentId, out var env) && Guid.TryParse(r.Id, out var id) &&
               MessageBox.Show(this, "This thread is outside the sidebar. Open it in T3 and bring T3 to the foreground?", "Open thread", MessageBoxButton.OKCancel) == MessageBoxResult.OK)
            {
                try { Process.Start(new ProcessStartInfo($"t3code://threads/{env:D}/{id:D}") { UseShellExecute = true }); }
                catch { Status.Text = "T3 link handler unavailable."; }
            }
            else Status.Text = "Thread is outside the current sidebar.";
        };
        line.Children.Add(button); return line;
    }
}
