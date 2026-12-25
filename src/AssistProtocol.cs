using System;
using System.Runtime.InteropServices;

namespace Sidekick;

// Only predefined status and input notifications travel from helper to UI.
internal enum Signal { Ready = 1, F8, Grip, Mic, Discard, Move, Release, Cancel, Exit, NextKey, PreviousKey, NextButton, PreviousButton }
internal static class AssistProtocol
{
    public const int Message = 0x8000 + 342;
    public const string Flag = "Sidekick.Input.Session";
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern nint GetPropW(nint window, string key);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern bool SetPropW(nint window, string key, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern nint RemovePropW(nint window, string key);
    public static nint Pack(int x, int y) => unchecked((nint)((long)x << 32 | (uint)y));
    public static (int X, int Y) Unpack(nint value) => (unchecked((int)((long)value >> 32)), unchecked((int)value));
}

// Ignore buttons already down on focus entry. A press that begins outside
// the allowed regions cannot become a click by moving over a button.
internal sealed class AssistEdges
{
    private bool active, key, mouse, tracking;
    private bool next, previousKey;
    private nint previous;
    public void Sample(bool enabled, bool f8, bool left, Signal? target, nint position, Action<Signal, nint> send, bool f9 = false, bool f10 = false)
    {
        if (!enabled)
        {
            if (tracking) send(Signal.Cancel, 0);
            tracking = active = false;
            return;
        }
        if (active)
        {
            if (f8 && !key) send(Signal.F8, 0);
            if (f9 && !next && !f10) send(Signal.NextKey, 0);
            if (f10 && !previousKey && !f9) send(Signal.PreviousKey, 0);
            if (left && !mouse && target is Signal.Grip or Signal.Mic or Signal.Discard or Signal.NextButton or Signal.PreviousButton)
            {
                tracking = true;
                send(target.Value, position);
            }
            else if (tracking && !left)
            {
                tracking = false;
                send(Signal.Release, position);
            }
            else if (tracking && position != previous) send(Signal.Move, position);
        }
        previous = position;
        active = true;
        mouse = left;
        key = f8;
        next = f9;
        previousKey = f10;
    }
}
