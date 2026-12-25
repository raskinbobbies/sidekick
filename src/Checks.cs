using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Linq;

namespace Sidekick;

internal static class Checks
{
    internal static int ReadSidebar(bool roundTrip = false)
    {
        try
        {
            return System.Threading.Tasks.Task.Run(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var rows = Sidebar.Snapshot(default);
                long first = sw.ElapsedMilliseconds;
                rows = Sidebar.Snapshot(default);
                long warm = sw.ElapsedMilliseconds - first;
                if (roundTrip)
                {
                    var original = rows.Single(r => r.Active);
                    var target = rows.First(r => !r.Active && r.Project == original.Project && r.Status == "No status");
                    var fg = Native.GetForegroundWindow();
                    var after = Sidebar.Switch(0, target.Key, null, default);
                    if (!after.Any(x => x.Active && x.Key == target.Key)) throw new InvalidOperationException("Selection failed.");
                    var restored = Sidebar.Switch(0, original.Key, null, default);
                    if (!restored.Any(x => x.Active && x.Key == original.Key) || fg != Native.GetForegroundWindow())
                        throw new InvalidOperationException("Restoration or focus check failed.");
                }
                File.WriteAllText("sidebar-check.txt", $"{rows.Length} rows, {rows.Count(x => x.Active)} selected, {rows.DistinctBy(x => x.Key).Count()} unique. {first} ms cold, {warm} ms warm. Round trip verified: {roundTrip}.");
                return rows.Any(x => x.Active) ? 0 : 1;
            }).GetAwaiter().GetResult();
        }
        catch (Exception e) { File.WriteAllText("sidebar-check.txt", e.ToString()); return 1; }
    }
    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hwnd, int msg, nint w, nint l);

    public static int Run()
    {
        var log = new List<string>();
        int faults = 0;
        try
        {
            var w = new MainWindow(true);
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.Left = -20000; w.Top = -20000; w.ShowInTaskbar = false; w.ShowActivated = false;
            w.Show();
            Pump();
            w.DemoThreads();
            Pump();
            Snapshot(w, "threads.png");
            w.TabClick(w.ControlsTab, new());
            Pump();
            Snapshot(w, "controls.png");
            w.TabClick(w.TestTab, new());
            w.TrialType.SelectedIndex = 4;
            Pump();
            Snapshot(w, "focus.png");
            w.Hide();
            var run = new DryRun();
            var overlay = new Overlay(run, _ => { }, () => faults++);
            var gameKey = new GameKey(overlay.Card.Hwnd);
            if (!gameKey.Start(0x87)) throw new InvalidOperationException("Game input registration failed.");
            gameKey.Stop();
            log.Add("Raw Input registration and removal completed.");
            // Query our own HWNDs directly. These are window policy queries, not input events.
            if (SendMessageW(overlay.Grip.Hwnd, 0x21, 0, 0) != 3 ||
                SendMessageW(overlay.Mic.Hwnd, 0x21, 0, 0) != 3 ||
                SendMessageW(overlay.Cancel.Hwnd, 0x21, 0, 0) != 3 ||
                SendMessageW(overlay.Card.Hwnd, 0x84, 0, 0) != -1)
                throw new InvalidOperationException("Unexpected activation or hit-test policy.");
            log.Add("Grip, mic and discard returned MA_NOACTIVATE. Status returned HTTRANSPARENT.");
            var before = Native.GetForegroundWindow();
            int changes = 0;
            for (int i = 0; i < 100; i++)
            {
                overlay.Place(-24000, -24000, 1, true, i % 2 == 0, i % 4 == 0);
                Pump();
                if (Native.GetForegroundWindow() != before) changes++;
                foreach (var item in new[] { overlay.Card, overlay.Mic, overlay.Cancel, overlay.Grip, overlay.Next, overlay.Previous })
                {
                    int style = Native.GetWindowLongW(item.Hwnd, -20);
                    if ((style & 0x08080000) != 0x08080000 || (style & 0x20) != (item == overlay.Card ? 0x20 : 0))
                        throw new InvalidOperationException($"Unexpected surface style {style:X}");
                }
                overlay.Hide();
                Pump();
            }
            log.Add($"Offscreen show/hide cycles 100, foreground changes {changes}, Sidekick activations {faults}");
            if (changes != 0) faults++;
            overlay.Close();
            w.Close();
        }
        catch (Exception e) { log.Add(e.ToString()); faults++; }
        File.WriteAllLines("checks.txt", log);
        return faults > 0 ? 1 : 0;
    }
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.InvokeAsync(() => frame.Continue = false, DispatcherPriority.Background);
        Dispatcher.PushFrame(frame);
    }
    private static void Snapshot(Window w, string path)
    {
        var root = (FrameworkElement)VisualTreeHelper.GetChild(w, 0);
        var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
