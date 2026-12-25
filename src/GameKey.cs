using System;
using System.Runtime.InteropServices;

namespace Sidekick;

// WM_HOTKEY can arrive before WM_INPUT for the same physical stroke.
// Merge only opposite sources. Two distinct taps from one source still count.
internal sealed class ToggleEdge
{
    private bool held;
    private int? lastTime;
    private bool lastRaw;

    public bool Accept(bool raw, bool up, int messageTime)
    {
        if (raw)
        {
            if (up) { held = false; return false; }
            if (held) return false;
            held = true;
        }
        if (lastTime is int previous && lastRaw != raw &&
            Math.Abs((long)unchecked(messageTime - previous)) < 65)
        {
            lastTime = null;
            return false;
        }
        lastRaw = raw;
        lastTime = messageTime;
        return true;
    }
}

// Register only while Play is enabled. Windows delivers keyboard packets as a
// class. Immediately ignore everything except the configured toggle key.
internal sealed class GameKey(nint hwnd)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Device
    {
        public ushort Page, Usage;
        public uint Flags;
        public nint Window;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public uint Type, Size;
        public nint Device, Param;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardPacket
    {
        public Header Header;
        public ushort MakeCode, Flags, Reserved, VirtualKey;
        public uint Message, Extra;
    }
    [DllImport("user32.dll")]
    private static extern bool RegisterRawInputDevices(in Device device, uint count, uint size);
    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(nint input, uint command, out KeyboardPacket data, ref uint size, uint headerSize);

    private static readonly uint HeaderSize = (uint)Marshal.SizeOf<Header>();
    private static readonly uint PacketSize = (uint)Marshal.SizeOf<KeyboardPacket>();
    private uint key;
    private ToggleEdge edge = new();
    public bool Active => key != 0;
    private static bool Subscribe(nint target)
    {
        var device = new Device { Page = 1, Usage = 6, Flags = target == 0 ? 1u : 0x100u, Window = target };
        return RegisterRawInputDevices(in device, 1, (uint)Marshal.SizeOf<Device>());
    }
    public bool Start(uint virtualKey)
    {
        Stop();
        if (virtualKey == 0 || !Subscribe(hwnd)) return false;
        key = virtualKey;
        return true;
    }
    public void Stop()
    {
        if (Active) Subscribe(0);
        key = 0;
        edge = new();
    }
    public bool Shortcut() => !Active || edge.Accept(false, false, Native.GetMessageTime());
    public bool Packet(nint handle)
    {
        uint size = PacketSize;
        if (!Active || GetRawInputData(handle, 0x10000003, out var data, ref size, HeaderSize) != PacketSize ||
            data.Header.Type != 1 || data.VirtualKey != key) return false;
        return edge.Accept(true, (data.Flags & 1) != 0, Native.GetMessageTime());
    }
}
