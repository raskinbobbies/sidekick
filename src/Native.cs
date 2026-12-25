using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows;

namespace Sidekick;

internal static class Native
{
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll", SetLastError = true)] internal static extern int SetWindowLongW(nint hwnd, int index, int value);
    [DllImport("user32.dll")] internal static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] internal static extern bool RegisterHotKey(nint hwnd, int id, uint mods, uint key);
    [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("dwmapi.dll")] internal static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")] internal static extern nint MonitorFromPoint(System.Drawing.Point pt, uint flags);
    [DllImport("shcore.dll")] internal static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint hwnd, out RectI rect);
    [DllImport("user32.dll")] internal static extern bool GetCursorPos(out System.Drawing.Point point);
    [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] internal static extern int GetMessageTime();
    [StructLayout(LayoutKind.Sequential)] internal struct RectI { public int Left, Top, Right, Bottom; }
    public static nint Handle(Window window) => new WindowInteropHelper(window).EnsureHandle();
}

internal sealed class Hotkeys(nint hwnd)
{
    private int nextId = 100;
    private readonly int[] ids = new int[Enum.GetValues<Gesture>().Length];
    public bool Has(Gesture g) => ids[(int)g] != 0;
    public bool Arm(Gesture g, uint key)
    {
        Release(g);
        if (++nextId >= 0xBFFF) nextId = 100;
        if (key == 0 || !Native.RegisterHotKey(hwnd, nextId, 0x4000, key)) return false;
        ids[(int)g] = nextId;
        return true;
    }
    public void Release(Gesture g)
    {
        ref int id = ref ids[(int)g];
        if (id != 0) Native.UnregisterHotKey(hwnd, id);
        id = 0;
    }
    public Gesture? Find(int id)
    {
        int index = Array.IndexOf(ids, id);
        return id != 0 && index >= 0 ? (Gesture)index : null;
    }
    public void Clear()
    {
        foreach (Gesture g in Enum.GetValues<Gesture>()) Release(g);
    }
}
