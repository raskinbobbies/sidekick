using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;

namespace Sidekick;

// No file access, command execution, hooks or injected input. No keyboard stream.
// One session attached to the original desktop app and game window.
internal static class Program
{
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] static extern bool PostMessageW(nint hwnd, int message, nint w, nint l);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int metric);
    [DllImport("user32.dll")] static extern nint SetThreadDpiAwarenessContext(nint context);
    [StructLayout(LayoutKind.Sequential)] private struct Point { internal int X, Y; }
    static int Owner(nint h) { GetWindowThreadProcessId(h, out int id); return id; }
    static int Main(string[] args)
    {
        if (args.Length != 7 || !Environment.Is64BitProcess) return 1;
        var handles = new nint[7];
        for (int i = 0; i < handles.Length; i++) if (!nint.TryParse(args[i], out handles[i]) || handles[i] == 0) return 1;
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 2;
        SetThreadDpiAwarenessContext(-4);
        nint ui = handles[0], card = handles[1], grip = handles[2], mic = handles[3], discard = handles[4];
        int pid = Owner(ui);
        if (pid == 0 || Array.Exists(handles, h => Owner(h) != pid)) return 3;
        using var app = Process.GetProcessById(pid);
        if (app.ProcessName != "Sidekick") return 3;
        using var game = Array.Find(Process.GetProcessesByName("MapleStory"),
            p => p.SessionId == app.SessionId && p.MainWindowHandle != 0);
        if (game == null) return 4;
        nint gameWindow = game.MainWindowHandle;
        void Send(Signal kind, nint value) => PostMessageW(ui, AssistProtocol.Message, (int)kind, value);
        var edges = new AssistEdges();
        bool enabled = false;
        while (Owner(ui) == pid && Owner(gameWindow) == game.Id)
        {
            var flags = AssistProtocol.GetPropW(ui, AssistProtocol.Flag);
            if (flags == 0) break;
            if (!enabled) { Send(Signal.Ready, gameWindow); enabled = true; }
            if (flags != 2 || !IsWindowVisible(card) || GetForegroundWindow() != gameWindow || !GetCursorPos(out Point pt))
            {
                edges.Sample(false, false, false, null, 0, Send);
                Thread.Sleep(40);
                continue;
            }
            bool left = GetAsyncKeyState(GetSystemMetrics(23) != 0 ? 2 : 1) < 0;
            bool f8 = GetAsyncKeyState(0x77) < 0;
            nint hit = left ? WindowFromPoint(pt) : 0;
            Signal? target = hit == grip ? Signal.Grip : hit == mic ? Signal.Mic : hit == discard ? Signal.Discard :
                hit == handles[5] ? Signal.PreviousButton : hit == handles[6] ? Signal.NextButton : null;
            edges.Sample(true, f8, left, target, AssistProtocol.Pack(pt.X, pt.Y), Send,
                GetAsyncKeyState(0x78) < 0, GetAsyncKeyState(0x79) < 0);
            Thread.Sleep(8);
        }
        if (Owner(ui) == pid) Send(Signal.Exit, 0);
        return 0;
    }
}
