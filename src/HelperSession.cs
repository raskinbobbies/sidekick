using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Sidekick;

public partial class MainWindow
{
    private nint gameWindow;
    private Process? helper;
    private Forms.ToolStripItem? helperItem;
    private int assistedTaps, assistedDrags;
    private bool AssistEnabled => run.Active && test == null && !moving && GameInput.IsChecked == true && (string)Primary.SelectedItem == "F8";
    private bool Assisting => gameWindow != 0 && AssistEnabled && Native.GetForegroundWindow() == gameWindow;

    private void HelperSetup()
    {
        helperItem = tray!.ContextMenuStrip!.Items.Add("Start MapleStory helper…", null, (_, _) => ToggleHelper());
        overlay.Previous.ExternalPointer = overlay.Next.ExternalPointer = overlay.Mic.ExternalPointer = overlay.Grip.ExternalPointer = overlay.Cancel.ExternalPointer = () => Assisting;
    }

    internal void ToggleHelper()
    {
        if (helper != null)
        {
            StopHelper();
            Refresh();
            return;
        }
        if (!AssistEnabled)
        {
            tray?.ShowBalloonTip(4000, "Sidekick", "Enable the overlay, F8 and Game input first.", Forms.ToolTipIcon.Info);
            return;
        }
        var handle = Native.Handle(this);
        var info = new ProcessStartInfo
        {
            FileName = Path.Combine(AppContext.BaseDirectory, "Sidekick.Input.exe"),
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = AppContext.BaseDirectory,
            Arguments = $"{handle} {overlay.Card.Hwnd} {overlay.Grip.Hwnd} {overlay.Mic.Hwnd} {overlay.Cancel.Hwnd} {overlay.Previous.Hwnd} {overlay.Next.Hwnd}"
        };
        if (!AssistProtocol.SetPropW(handle, AssistProtocol.Flag, 2)) return;
        try
        {
            helper = Process.Start(info) ?? throw new InvalidOperationException();
            var started = helper;
            started.Exited += (_, _) => Dispatcher.InvokeAsync(() =>
            {
                if (closed || helper != started) return;
                bool failed = gameWindow == 0;
                StopHelper();
                Refresh();
                if (failed) tray?.ShowBalloonTip(4000, "Sidekick", "Check that MapleStory is running and try again.", Forms.ToolTipIcon.Warning);
            });
            started.EnableRaisingEvents = true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            StopHelper();
            tray?.ShowBalloonTip(4000, "Sidekick", "Helper unavailable. Normal controls are still on.", Forms.ToolTipIcon.Info);
        }
    }
    private void StopHelper()
    {
        var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (h != 0)
        {
            AssistProtocol.RemovePropW(h, AssistProtocol.Flag);
            AssistProtocol.RemovePropW(h, "Sidekick.Input.Ready");
        }
        gameWindow = 0;
        overlay.AssistedPointer(Signal.Cancel, default, 0);
        helper?.Dispose();
        helper = null;
        if (helperItem != null) helperItem.Text = "Start MapleStory helper…";
    }
    private void UpdateHelper()
    {
        if (helper == null) return;
        var h = Native.Handle(this);
        AssistProtocol.SetPropW(h, AssistProtocol.Flag, AssistEnabled ? 2 : 1);
        if (!AssistEnabled) overlay.AssistedPointer(Signal.Cancel, default, 0);
    }
    private void FromHelper(Signal signal, nint value)
    {
        if (helper == null || closed) return;
        if (signal == Signal.Ready)
        {
            gameWindow = value;
            AssistProtocol.SetPropW(Native.Handle(this), "Sidekick.Input.Ready", 1);
            if (helperItem != null) helperItem.Text = "Stop MapleStory helper";
            Refresh();
            return;
        }
        if (signal == Signal.Exit || signal == Signal.Cancel || !Assisting)
        {
            overlay.AssistedPointer(Signal.Cancel, default, 0);
            return;
        }
        if (signal is Signal.NextKey or Signal.PreviousKey)
        {
            Input(signal == Signal.NextKey ? Gesture.Next : Gesture.Previous);
            return;
        }
        if (signal == Signal.F8)
        {
            assistedTaps++;
            AssistProtocol.SetPropW(Native.Handle(this), "Sidekick.Input.Taps", assistedTaps);
            Input(Gesture.Toggle);
            return;
        }
        if (signal is Signal.Grip or Signal.Mic or Signal.Discard)
        {
            assistedDrags++;
            AssistProtocol.SetPropW(Native.Handle(this), "Sidekick.Input.Presses", assistedDrags);
        }
        var (x, y) = AssistProtocol.Unpack(value);
        if (overlay.AssistedPointer(signal, new System.Drawing.Point(x, y), run.Generation) is Gesture gesture)
            Input(gesture);
    }
}
