using System.Collections.Generic;
using Xunit;

namespace Sidekick.Tests;

public class HelperTests
{
    [Fact]
    public void KeysHeldOnEntryIgnoredUntilNewPress()
    {
        var s = new AssistEdges();
        var events = new List<Signal>();
        void Sample(bool down) => s.Sample(true, down, false, null, 0, (k, v) => events.Add(k));
        Sample(true); Sample(true); Sample(false); Sample(true); Sample(true); Sample(false); Sample(true);
        Assert.Equal(new[] { Signal.F8, Signal.F8 }, events);
    }
    [Fact]
    public void DragFromGameIgnoredAndFocusLossCancels()
    {
        var s = new AssistEdges();
        var events = new List<Signal>();
        void Send(Signal k, nint v) => events.Add(k);
        s.Sample(true, false, false, null, 0, Send);
        s.Sample(true, false, true, null, 1, Send);
        s.Sample(true, false, true, Signal.Grip, 2, Send);
        s.Sample(true, false, false, null, 3, Send);
        Assert.Empty(events);
        s.Sample(true, false, true, Signal.Grip, 3, Send);
        s.Sample(true, false, true, null, 4, Send);
        s.Sample(false, false, false, null, 4, Send);
        s.Sample(true, false, false, null, 5, Send);
        Assert.Equal(new[] { Signal.Grip, Signal.Move, Signal.Cancel }, events);
    }
    [Fact]
    public void DragAcrossScreensMaintainsSignedCoordinates()
    {
        var messages = new List<(Signal, int, int)>();
        var s = new AssistEdges();
        void Send(Signal k, nint v)
        {
            var (x, y) = AssistProtocol.Unpack(v);
            messages.Add((k, x, y));
        }
        s.Sample(true, false, false, null, 0, Send);
        s.Sample(true, false, true, Signal.Mic, AssistProtocol.Pack(3690, -200), Send);
        s.Sample(true, false, true, null, AssistProtocol.Pack(-230, -10), Send);
        s.Sample(true, false, false, null, AssistProtocol.Pack(-300, 60), Send);
        Assert.Equal(new[] { (Signal.Mic, 3690, -200), (Signal.Move, -230, -10), (Signal.Release, -300, 60) }, messages);
    }
}
