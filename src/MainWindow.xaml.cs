using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Linq;
using System.Collections.Generic;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Sidekick;

public partial class MainWindow : Window
{
    private readonly DryRun run = new();
    private readonly Overlay overlay;
    private readonly Hotkeys keys;
    private readonly GameKey gameKey;
    private int shortcuts, gameTaps;
    private readonly Forms.NotifyIcon? tray;
    private readonly DispatcherTimer timer;
    private readonly HashSet<Key> held = new();
    private int downs, ups;
    private int customX, customY;
    private bool updating = true, moving, closed;
    private long lastVersion = -1;
    private int lastSecond = -1;
    private Trial? test;
    private nint foreground;
    private bool? lastShow;
    private string warning = "";
    private bool saveFailed;
    private static long Now => Environment.TickCount64;
    private static readonly string[] Options = Enumerable.Range(1, 24).Where(i => i is not (9 or 10 or 12)).Select(i => "F" + i)
        .Concat(["Scroll", "Pause", "Insert", "None"]).ToArray();
    public MainWindow() : this(false) { }
    internal MainWindow(bool check)
    {
        InitializeComponent();
        var handle = Native.Handle(this);
        int dark = 1;
        Native.DwmSetWindowAttribute(handle, 20, ref dark, 4);
        keys = new Hotkeys(handle);
        gameKey = new GameKey(handle);
        HwndSource.FromHwnd(handle)!.AddHook(Hook);
        var p = check ? new Preferences() : Preferences.Read();
        Primary.ItemsSource = Options;
        Discard.ItemsSource = Options;
        Primary.SelectedItem = Options.Contains(p.Primary) ? p.Primary : "F8";
        Discard.SelectedItem = Options.Contains(p.Discard) ? p.Discard : "None";
        Escape.IsChecked = p.Escape;
        GameInput.IsChecked = p.GameInput;
        Clickable.IsChecked = p.Clickable;
        customX = p.X; customY = p.Y;
        RefreshDisplays(p.Display);
        Corner.ItemsSource = new[] { "Top right", "Top left", "Bottom right", "Bottom left", "Custom" };
        Corner.SelectedIndex = Math.Clamp(p.Corner, 0, 4);
        foreach (var selector in new[] { Primary, Discard, Corner, Display })
            selector.SelectionChanged += Changed;
        foreach (var box in new[] { Escape, Clickable, GameInput })
        {
            box.Checked += Changed;
            box.Unchecked += Changed;
        }
        overlay = new(run, Input, () => Dispatcher.InvokeAsync(FocusFault));
        overlay.Reposition = Reposition;
        overlay.SavedPosition = () => saveFailed = !Current.Save();
        PreviewGrip.Child = Art.Grip();
        TrialType.ItemsSource = new[] { "100 overlay cycles", "Baseline · 5 min", "Cards · 5 min", "CLI only · 5 min", "Cards + CLI · 5 min" };
        TrialType.SelectionChanged += (_, _) => TrialDetails();
        TrialType.SelectedIndex = 0;
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
        timer.Tick += (_, _) => Tick();
        updating = false;
        InitializeThreads(check);
        Refresh();
        Stats();
        if (check) return;
        tray = new Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application,
            Text = "Sidekick · T3 Code",
            ContextMenuStrip = new Forms.ContextMenuStrip()
        };
        tray.ContextMenuStrip.Items.Add("Open Sidekick", null, (_, _) => OpenSettings());
        HelperSetup();
        tray.ContextMenuStrip.Items.Add("Quiet / resume", null, (_, _) => Switch());
        tray.ContextMenuStrip.Items.Add("Exit Sidekick", null, (_, _) => Close());
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) OpenSettings(); };
        tray.Visible = true;
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) ToTray(this, new()); };
        SystemEvents.SessionSwitch += Session;
        SystemEvents.PowerModeChanged += Power;
        SystemEvents.DisplaySettingsChanged += DisplayChange;
        Deactivated += (_, _) => { held.Clear(); Stats(); };
    }

    private Preferences Current => new((string)Primary.SelectedItem, (string)Discard.SelectedItem,
        Escape.IsChecked == true, Clickable.IsChecked == true, Display.SelectedIndex, Corner.SelectedIndex, customX, customY, GameInput.IsChecked == true);
    private static uint Vk(string key) => key == "None" ? 0 : (uint)KeyInterop.VirtualKeyFromKey(Enum.Parse<Key>(key));
    private void RefreshDisplays(int index)
    {
        Display.ItemsSource = Enumerable.Range(1, Forms.Screen.AllScreens.Length).Select(i => $"Display {i}").ToArray();
        Display.SelectedIndex = Math.Clamp(index, 0, Display.Items.Count - 1);
    }
    private void Changed(object sender, RoutedEventArgs e)
    {
        if (updating) return;
        if (Primary.SelectedItem == null || Discard.SelectedItem == null) return;
        bool active = run.Active;
        if (moving) FinishMove();
        saveFailed = !Current.Save();
        ActivateOverlay(active);
    }
    private void ActivateOverlay(bool active)
    {
        keys.Clear();
        gameKey.Stop();
        warning = "";
        var p = Current;
        if (active)
        {
            if (!keys.Arm(Gesture.Next, 0x78)) warning = "F9 is busy. Use the next arrow.";
            if (!keys.Arm(Gesture.Previous, 0x79)) warning = "F10 is busy. Use the previous arrow.";
            if (p.Primary != "None" && !keys.Arm(Gesture.Toggle, Vk(p.Primary)))
                warning = $"{p.Primary} is busy. Choose another key.";
            else if (p.Primary != "None" && p.GameInput && !gameKey.Start(Vk(p.Primary)))
                warning = "Game input unavailable. Using Windows shortcut only.";
            if (!keys.Has(Gesture.Toggle) && !p.Clickable)
            {
                active = false;
                keys.Clear();
                warning = "Choose an available key or enable the mic button.";
            }
        }
        run.Enable(active, Now);
        if (!active) CancelSwitch();
        Refresh();
    }
    private nint Hook(nint hwnd, int msg, nint w, nint l, ref bool handled)
    {
        if (msg == AssistProtocol.Message)
        {
            handled = true;
            FromHelper((Signal)(int)w, l);
            return 0;
        }
        // Leave WM_INPUT unhandled so DefWindowProc can clean up the packet.
        if (msg == 0xFF && gameKey.Packet(l) && !Assisting)
        {
            gameTaps++;
            Input(Gesture.Toggle);
        }
        if (msg == 0x312 && keys.Find((int)w) is Gesture action)
        {
            handled = true;
            if (action is Gesture.Next or Gesture.Previous && Assisting) return 0;
            if (action == Gesture.Toggle)
            {
                if (Assisting || !gameKey.Shortcut()) return 0;
                shortcuts++;
            }
            Input(action);
        }
        return 0;
    }
    private void Input(Gesture input)
    {
        if (moving || test != null || !run.Active) return;
        if (input is Gesture.Next or Gesture.Previous) { Navigate(input == Gesture.Next ? 1 : -1); return; }
        run.Input(input, Now, Native.GetForegroundWindow(), keys.Has(Gesture.Escape));
        Refresh();
    }
    private void PreviewPress(object sender, MouseButtonEventArgs e)
    {
        if (test != null || moving) return;
        if (!run.Active) ActivateOverlay(true);
        Input(Gesture.Toggle);
    }
    private void PreviewDiscard(object sender, MouseButtonEventArgs e) => Input(Gesture.Discard);
    private void Tick()
    {
        long now = Now;
        var current = Native.GetForegroundWindow();
        if (test is { } t)
        {
            if (current != foreground) { t.Changes++; foreground = current; }
            t.Step(now);
            if (t.Done || t.Error != null) { EndTrial(t.Error ?? "Finished"); return; }
            if (t.Visible != lastShow)
            {
                lastShow = t.Visible;
                SetPosition(t.Visible);
            }
            Report.Text = $"{(now - t.Start) / 1000}s    {t.Summary}";
            return;
        }
        run.Tick(now, current);
        if (run.Generation != lastVersion || (run.Listening && lastSecond != (now - run.Since) / 1000)) Refresh();
    }
    private void Refresh()
    {
        UpdateHelper();
        var p = Current;
        bool changed = lastVersion != run.Generation;
        lastVersion = run.Generation;
        bool live = run.Listening;
        if (changed)
        {
            keys.Release(Gesture.Escape);
            keys.Release(Gesture.Discard);
            if (live)
            {
                if (p.Escape) keys.Arm(Gesture.Escape, 27);
                if (p.Discard != "None") keys.Arm(Gesture.Discard, Vk(p.Discard));
            }
        }
        bool keyboard = run.Active ? keys.Has(Gesture.Toggle) : p.Primary != "None";
        string key = keyboard ? p.Primary : "Mic";
        string esc = p.Escape ? keys.Has(Gesture.Escape) ? "  /  Esc" : "  ·  Esc busy" : "";
        lastSecond = (int)((Now - run.Since) / 1000);
        (string title, string sub) = run.State switch
        {
            Phase.Listening => ($"Dry run  ·  Listening  0:{lastSecond:00}", $"Send test   {key}{esc}"),
            Phase.Sent => ("Send simulated", "No message sent"),
            Phase.TimedOut => ("Time limit reached", "Test discarded"),
            Phase.Interrupted => ("Focus changed", "Test discarded"),
            Phase.Discarded => ("Test discarded", "No message sent"),
            _ when moving => ("Move overlay", "Drag grip, then choose Done"),
            _ when test != null => ("Sidekick  ·  Test", "Sample status update"),
            _ when gameWindow != 0 && AssistEnabled => ("Sidekick  ·  Dry run", "F8   /   Game helper on"),
            _ => ("Sidekick  ·  Dry run", keyboard ? $"{key}   /   Tap to start" : "Click mic to start")
        };
        var accent = live ? Art.Amber : Art.Lime;
        if (!moving && test == null && run.State is Phase.Off or Phase.Ready) (title, sub, accent) = ThreadCaption();
        PreviousButton.Visibility = NextButton.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        Preview.Update(title, sub, accent);
        overlay.Badge.Update(title, sub, accent);
        PreviewMic.Child = Art.Button(false, live);
        PreviewMic.Visibility = p.Clickable ? Visibility.Visible : Visibility.Collapsed;
        PreviewGrip.Visibility = PreviewMic.Visibility;
        Preview.Caption.Margin = new Thickness(p.Clickable ? 32 : 12, 0, 0, 0);
        PreviewCancel.Child = Art.Button(true, false);
        PreviewCancel.Visibility = live && p.Clickable ? Visibility.Visible : Visibility.Collapsed;
        Counts.Text = $"{run.Starts} tests    {run.Sends} simulated sends";
        InputReport.Text = $"Game input {(gameKey.Active ? "on" : "off")}    ·    {gameTaps} raw    ·    {shortcuts} shortcut    ·    {assistedTaps} helper";
        Start.Content = run.Active ? "Quiet mode" : "Start overlay";
        Start.IsEnabled = test == null && !moving;
        MoveButton.IsEnabled = p.Clickable && test == null;
        RunTrial.IsEnabled = !moving;
        Status.Text = test != null ? "Test running. Global shortcuts are paused." :
            moving ? "Drag the floating mic, then click Done." :
            warning.Length > 0 ? warning : saveFailed ? "Could not save preferences." :
            live && p.Discard != "None" && !keys.Has(Gesture.Discard) ? $"{p.Discard} unavailable. Discard key is off." :
            live ? "Tap again to simulate sending. Stops after 30 seconds." :
            run.Active ? "Overlay on. Hide this window to try it in another app." :
            "Overlay off. Global shortcuts are released.";
        if (test == null && !moving && !live && warning.Length == 0)
            Status.Text = threadMessage ?? (run.Active ? "Overlay on. Pin up to 5 threads for alerts." : "Start the overlay for in-game switching.");
        if (test == null && (changed || !live)) SetPosition(run.Active || moving);
        timer.IsEnabled = test != null || (run.Active && run.State != Phase.Ready);
    }
    private Forms.Screen Screen => Forms.Screen.AllScreens.ElementAtOrDefault(Display.SelectedIndex) ?? Forms.Screen.PrimaryScreen!;
    private void SetPosition(bool show)
    {
        var screen = Screen;
        var area = screen.WorkingArea;
        double scale = Overlay.Scale(screen);
        int w = (int)Math.Ceiling(404 * scale), h = (int)Math.Ceiling(68 * scale), gap = (int)(20 * scale);
        int x = Corner.SelectedIndex switch { 0 or 2 => area.Width - w - gap, 4 => customX, _ => gap };
        int y = Corner.SelectedIndex switch { 2 or 3 => area.Height - h - gap, 4 => customY, _ => gap };
        x = area.Left + Math.Clamp(x, 0, Math.Max(0, area.Width - w));
        y = area.Top + Math.Clamp(y, 0, Math.Max(0, area.Height - h));
        overlay.Place(x, y, scale, show, Clickable.IsChecked == true && test == null, run.Listening);
    }
    private void MoveClick(object sender, RoutedEventArgs e)
    {
        if (moving) { FinishMove(); Refresh(); return; }
        ActivateOverlay(false);
        moving = true;
        MoveButton.Content = "Done";
        Refresh();
    }
    private void Reposition(Forms.Screen screen, System.Drawing.Point next)
    {
        int index = Array.FindIndex(Forms.Screen.AllScreens, s => s.DeviceName == screen.DeviceName);
        if (index < 0 || index >= Display.Items.Count) return;
        var area = screen.WorkingArea;
        customX = next.X - area.Left;
        customY = next.Y - area.Top;
        updating = true;
        Display.SelectedIndex = index;
        Corner.SelectedIndex = 4;
        updating = false;
        SetPosition(true);
    }
    private void FinishMove()
    {
        moving = false;
        MoveButton.Content = "Move";
        saveFailed = !Current.Save();
    }
    private void StartClick(object sender, RoutedEventArgs e) => Switch();
    private void Switch()
    {
        if (test != null || moving) { Suspend(); return; }
        ActivateOverlay(!run.Active);
    }
    private void FocusFault()
    {
        if (closed) return;
        if (test != null) { test.Faults++; EndTrial("Stopped"); }
        Suspend();
        Status.Text = "Overlay took focus. Disabled for safety.";
    }
    private void Session(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason != SessionSwitchReason.SessionUnlock) Dispatcher.InvokeAsync(Suspend);
    }
    private void Power(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) Dispatcher.InvokeAsync(Suspend);
    }
    private void DisplayChange(object? sender, EventArgs e) => Dispatcher.InvokeAsync(() =>
    {
        if (closed) return;
        Suspend(); updating = true; RefreshDisplays(Display.SelectedIndex); updating = false;
    });
    private void Suspend()
    {
        if (closed) return;
        if (test != null) EndTrial("Stopped");
        if (moving) FinishMove();
        ActivateOverlay(false);
    }
    private void ToTray(object sender, RoutedEventArgs e)
    {
        if (moving) { FinishMove(); Refresh(); }
        Hide();
    }
    internal void OpenSettings()
    {
        if (closed) return;
        WindowState = WindowState.Normal;
        Show(); Activate();
    }
    internal void ResumeOverlay() => ActivateOverlay(true);
    internal void TabClick(object sender, RoutedEventArgs e)
    {
        if (moving) { FinishMove(); Refresh(); }
        ShowTab(sender);
    }
    private void TrialDetails()
    {
        int index = TrialType.SelectedIndex;
        Thread.Visibility = index >= 3 ? Visibility.Visible : Visibility.Collapsed;
        TrialHint.Text = index >= 3 ? "Paste a T3 thread ID above. Reads status only every 10 seconds." :
            index == 0 ? "Shows and hides a sample card 100 times over one minute. No T3 access." :
            "Compare frame times in your game’s performance display. No T3 access.";
    }
    private void TrialClick(object sender, RoutedEventArgs e)
    {
        if (test != null) { EndTrial("Stopped"); return; }
        int mode = TrialType.SelectedIndex;
        if (mode >= 3 && !Probe.Valid(Thread.Text.Trim())) { Report.Text = "Enter a valid thread ID."; return; }
        ActivateOverlay(false);
        test = new Trial(mode, Thread.Text.Trim());
        foreground = Native.GetForegroundWindow();
        lastShow = null;
        TrialType.IsEnabled = Thread.IsEnabled = ControlsTab.IsEnabled = ThreadsTab.IsEnabled = InboxTab.IsEnabled = false;
        RunTrial.Content = "Stop test";
        Refresh(); Tick();
    }
    private void EndTrial(string reason)
    {
        if (test == null) return;
        Report.Text = $"{reason}    {test.Summary}";
        test.Dispose();
        test = null;
        TrialType.IsEnabled = Thread.IsEnabled = ControlsTab.IsEnabled = ThreadsTab.IsEnabled = InboxTab.IsEnabled = true;
        RunTrial.Content = "Start test";
        Refresh();
    }
    private void ResetClick(object sender, RoutedEventArgs e)
    {
        assistedTaps = gameTaps = shortcuts = downs = ups = 0; held.Clear(); run.ResetCounts(); Stats();
        if (test == null) { Report.Text = ""; Refresh(); }
    }
    private void Stats() => KeyStats.Text = $"Arrow presses   {downs}     Releases   {ups}     Held   {held.Count}     •     This window only";
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (TestsPanel.IsVisible && !Thread.IsKeyboardFocused && e.Key is >= Key.Left and <= Key.Down)
        {
            if (held.Add(e.Key)) downs++;
            e.Handled = true; Stats();
        }
        base.OnPreviewKeyDown(e);
    }
    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        if (held.Remove(e.Key)) { ups++; e.Handled = true; Stats(); }
        base.OnPreviewKeyUp(e);
    }
    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        CloseThreads();
        StopHelper();
        timer.Stop(); test?.Dispose(); keys.Clear(); gameKey.Stop();
        SystemEvents.SessionSwitch -= Session;
        SystemEvents.PowerModeChanged -= Power;
        SystemEvents.DisplaySettingsChanged -= DisplayChange;
        tray?.Dispose(); overlay.Close();
        base.OnClosed(e);
        if (tray != null) Application.Current.Shutdown();
    }
}
