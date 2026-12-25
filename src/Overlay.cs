using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Input;
using System.Windows.Threading;
using Pixel = System.Drawing.Point;
using Screen = System.Windows.Forms.Screen;

namespace Sidekick;

internal static class Art
{
    public static SolidColorBrush Color(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
    public static readonly Brush Lime = Color("#C1F783"), Amber = Color("#FFB88D"), Muted = Color("#B4BBC9");
    public static Path Icon(string data, Brush stroke) => new()
    {
        Stroke = stroke,
        StrokeThickness = 2,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round,
        Data = Geometry.Parse(data)
    };

    public static FrameworkElement Button(bool cancel, bool listening)
    {
        var grid = new Grid();
        grid.Children.Add(new Ellipse { Fill = cancel ? Color("#333942") : listening ? Amber : Lime });
        var drawing = new Canvas { Width = 24, Height = 24 };
        drawing.Children.Add(Icon(cancel ? "M7,7 L17,17 M17,7 L7,17" :
            listening ? "M5,12 L19,12 M13,6 L19,12 13,18" :
            "M9,5 A3,3 0 0 1 15,5 L15,11 A3,3 0 0 1 9,11 Z M5,10 L5,11 A7,7 0 0 0 19,11 L19,10 M12,18 L12,22 M9,22 L15,22",
            cancel ? Brushes.White : Color("#132219")));
        grid.Children.Add(drawing);
        return grid;
    }
    public static FrameworkElement Grip()
    {
        var canvas = new Canvas { Width = 24, Height = 44, Background = Color("#12161B"), Cursor = Cursors.SizeAll };
        foreach (int x in new[] { 8, 15 })
            foreach (int y in new[] { 13, 21, 29 })
            {
                var dot = new Ellipse { Width = 3, Height = 3, Fill = Muted };
                Canvas.SetLeft(dot, x); Canvas.SetTop(dot, y);
                canvas.Children.Add(dot);
            }
        return canvas;
    }
    public static FrameworkElement Arrow(bool next)
    {
        var grid = new Grid();
        grid.Children.Add(new Ellipse { Fill = Color("#2B323C") });
        var drawing = new Canvas { Width = 20, Height = 20 };
        drawing.Children.Add(Icon(next ? "M8,5 L13,10 8,15" : "M12,5 L7,10 12,15", Brushes.White));
        grid.Children.Add(drawing);
        return grid;
    }
}

internal sealed class DragTrack(Pixel start, Pixel origin, double scale)
{
    public bool Dragged { get; private set; }
    public Pixel? Move(Pixel pointer, double newScale)
    {
        if (!Dragged && Math.Max(Math.Abs(pointer.X - start.X), Math.Abs(pointer.Y - start.Y)) < 5 * scale)
            return null;
        Dragged = true;
        return new Pixel(pointer.X - (int)Math.Round((start.X - origin.X) * newScale / scale),
            pointer.Y - (int)Math.Round((start.Y - origin.Y) * newScale / scale));
    }
}

// Passive text and buttons have separate HWNDs so only visible controls can eat a click.
internal sealed class Surface : Window
{
    private readonly bool interactive;
    private readonly PressLatch press = new();
    public readonly nint Hwnd;
    public Action<Pixel>? BeginDrag;
    public Func<Pixel, bool>? EndDrag;
    private readonly bool grip;
    public Action? FocusFault;
    public Func<bool>? ExternalPointer;
    private readonly Func<long> generation;
    private readonly Action? click;

    public Surface(FrameworkElement content, int width, int height, Func<long> generation, Action? click = null, bool grip = false)
    {
        this.generation = generation;
        this.click = click;
        this.grip = grip;
        interactive = click != null || grip;
        Content = content;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        Width = width; Height = height;
        Left = -20000; Top = -20000;
        Hwnd = Native.Handle(this);
        ApplyStyle();
        HwndSource.FromHwnd(Hwnd)!.AddHook(Hook);
        Activated += (_, _) => FocusFault?.Invoke();
        LostMouseCapture += (_, _) => press.Clear();
        MouseLeave += (_, _) => press.Clear();
        MouseMove += (_, e) => { if (!Inside(e.GetPosition(this))) press.Clear(); };
    }
    private void ApplyStyle()
    {
        int style = Native.GetWindowLongW(Hwnd, -20) | 0x08000080; // NOACTIVATE | TOOLWINDOW
        style = interactive ? style & ~0x20 : style | 0x20;
        Native.SetWindowLongW(Hwnd, -20, style);
        if ((Native.GetWindowLongW(Hwnd, -20) & 0x080000A0) != (style & 0x080000A0))
            throw new InvalidOperationException("Overlay styles unavailable.");
    }
    private nint Hook(nint hwnd, int msg, nint w, nint l, ref bool handled)
    {
        if (msg == 0x21) { handled = true; return 3; } // WM_MOUSEACTIVATE / MA_NOACTIVATE
        if (msg == 0x84 && !interactive) { handled = true; return -1; }
        return 0;
    }
    private bool Inside(Point p) => grip || Math.Pow(p.X - Width / 2, 2) + Math.Pow(p.Y - Height / 2, 2) <= Width * Width / 4;
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!interactive || ExternalPointer?.Invoke() == true || !Inside(e.GetPosition(this))) return;
        if (CaptureMouse()) press.Press(generation());
        if (Native.GetCursorPos(out var pointer)) BeginDrag?.Invoke(pointer);
    }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (ExternalPointer?.Invoke() == true)
        {
            press.Clear();
            if (IsMouseCaptured) ReleaseMouseCapture();
            return;
        }
        bool ok = press.Release(generation(), IsMouseCaptured && Inside(e.GetPosition(this)));
        if (Native.GetCursorPos(out var pointer) && EndDrag?.Invoke(pointer) == true) ok = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (ok) click?.Invoke();
    }
    public void InvalidatePress() => press.Clear();
    public void Place(int x, int y, bool show)
    {
        if (!show)
        {
            press.Clear();
            if (IsMouseCaptured) ReleaseMouseCapture();
            if (IsVisible) Hide();
            return;
        }
        if (!IsVisible) { Show(); ApplyStyle(); }
        // Keep the hit surfaces immediately above their passive background.
        if (!Native.SetWindowPos(Hwnd, -1, x, y, 0, 0, 0x11)) FocusFault?.Invoke();
    }
}

internal sealed class Overlay
{
    public readonly Badge Badge = new();
    public readonly Surface Card, Mic, Cancel, Grip, Previous, Next;
    public Action<Screen, Pixel>? Reposition;
    public Action? SavedPosition;
    private readonly DispatcherTimer dragTimer = new() { Interval = TimeSpan.FromMilliseconds(15) };
    private DragTrack? drag;
    private Signal? external;
    private long externalGeneration;
    private bool externalInside;
    private int releaseSamples;
    private double currentScale = 1;
    private Pixel origin;
    private bool? previous;
    public Overlay(DryRun run, Action<Gesture> input, Action fault)
    {
        Card = new(Badge, 404, 68, () => run.Generation);
        Previous = new(Art.Arrow(false), 38, 38, () => run.Generation, () => input(Gesture.Previous));
        Next = new(Art.Arrow(true), 38, 38, () => run.Generation, () => input(Gesture.Next));
        Mic = new(Art.Button(false, false), 48, 48, () => run.Generation, () => input(Gesture.Toggle));
        Cancel = new(Art.Button(true, false), 32, 32, () => run.Generation, () => input(Gesture.Discard));
        Grip = new(Art.Grip(), 24, 44, () => run.Generation, grip: true);
        Previous.FocusFault = Next.FocusFault = Card.FocusFault = Mic.FocusFault = Cancel.FocusFault = Grip.FocusFault = fault;
        Mic.BeginDrag = Grip.BeginDrag = cursor =>
        {
            releaseSamples = 0;
            drag = new DragTrack(cursor, origin, currentScale);
            dragTimer.Start();
        };
        Mic.EndDrag = Grip.EndDrag = FinishDrag;
        // A non-activating HWND may stop receiving mouse moves outside its bounds.
        // Track only during an actual press on the mic or grip.
        dragTimer.Tick += (_, _) =>
        {
            if (!Native.GetCursorPos(out var cursor)) { StopDrag(); return; }
            // A zero state can also indicate denied access. Allow real button-up
            // events to finish the press before using a lost-capture timeout.
            bool down = Native.GetAsyncKeyState(System.Windows.Forms.SystemInformation.MouseButtonsSwapped ? 2 : 1) < 0;
            if (down) releaseSamples = 0;
            if (down || ++releaseSamples <= 2) Follow(cursor);
            else FinishDrag(cursor);
        };
    }
    public Gesture? AssistedPointer(Signal signal, Pixel cursor, long generation)
    {
        if (signal == Signal.Cancel)
        {
            if (external != null) StopDrag();
            return null;
        }
        if (signal is Signal.Mic or Signal.Grip or Signal.Discard or Signal.PreviousButton or Signal.NextButton)
        {
            if (!Mic.IsVisible || (signal == Signal.Discard && !Cancel.IsVisible)) return null;
            StopDrag();
            external = signal;
            externalGeneration = generation;
            externalInside = true;
            if (signal is Signal.Mic or Signal.Grip) drag = new DragTrack(cursor, origin, currentScale);
            return null;
        }
        if (external is not Signal source || signal is not (Signal.Move or Signal.Release)) return null;
        if (source != Signal.Grip)
        {
            var control = source switch { Signal.Discard => Cancel, Signal.PreviousButton => Previous, Signal.NextButton => Next, _ => Mic };
            if (!control.IsVisible || !Native.GetWindowRect(control.Hwnd, out var r) ||
                Math.Pow(2d * cursor.X - r.Left - r.Right, 2) + Math.Pow(2d * cursor.Y - r.Top - r.Bottom, 2) > Math.Pow(r.Right - r.Left, 2))
                externalInside = false;
        }
        if (signal == Signal.Move) { Follow(cursor); return null; }
        bool click = externalInside && generation == externalGeneration && source != Signal.Grip;
        if (FinishDrag(cursor) || !click) return null;
        return source switch { Signal.Mic => Gesture.Toggle, Signal.PreviousButton => Gesture.Previous, Signal.NextButton => Gesture.Next, _ => Gesture.Discard };
    }
    private void Follow(Pixel cursor)
    {
        var screen = Screen.FromPoint(cursor);
        if (drag?.Move(cursor, Scale(screen)) is not Pixel next) return;
        Mic.InvalidatePress();
        if (origin != next) Reposition?.Invoke(screen, next);
    }
    private bool FinishDrag(Pixel cursor)
    {
        Follow(cursor);
        bool moved = drag?.Dragged == true;
        StopDrag();
        if (moved) SavedPosition?.Invoke();
        return moved;
    }
    private void StopDrag()
    {
        dragTimer.Stop();
        drag = null;
        external = null;
    }
    public static double Scale(Screen screen)
    {
        var m = Native.MonitorFromPoint(screen.Bounds.Location, 2);
        return Native.GetDpiForMonitor(m, 0, out uint dpi, out _) == 0 ? dpi / 96d : 1;
    }
    public void Place(int x, int y, double scale, bool visible, bool button, bool listening)
    {
        if (!visible || !button) StopDrag();
        currentScale = scale;
        origin = new Pixel(x, y);
        Badge.Caption.Margin = new Thickness(button ? 32 : 12, 0, 0, 0);
        if (previous != listening)
        {
            Mic.Content = Art.Button(false, listening);
            previous = listening;
        }
        int Px(int v) => (int)Math.Round(v * scale);
        Card.Place(x, y, visible);
        Grip.Place(x + Px(5), y + Px(12), visible && button);
        Previous.Place(x + Px(256), y + Px(15), visible && button && !listening);
        Next.Place(x + Px(300), y + Px(15), visible && button && !listening);
        Mic.Place(x + Px(346), y + Px(10), visible && button);
        Cancel.Place(x + Px(305), y + Px(18), visible && button && listening);
    }
    public void Hide() => Place(0, 0, 1, false, false, false);
    public void Close() { StopDrag(); Previous.Close(); Next.Close(); Grip.Close(); Mic.Close(); Cancel.Close(); Card.Close(); }
}
