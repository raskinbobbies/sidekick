using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Sidekick.Tests;

public class ControlsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ShortcutAndGameInputToggleOncePerPress(bool rawFirst)
    {
        var edge = new ToggleEdge();
        for (int t = 1; t <= 20 * 700; t += 700)
        {
            Assert.True(edge.Accept(rawFirst, false, t));
            Assert.False(edge.Accept(!rawFirst, false, t + 1));
            Assert.False(edge.Accept(true, false, t + 350));
            Assert.False(edge.Accept(true, true, t + 500));
        }
    }
    [Fact]
    public void GameOnlyPressAndRelease()
    {
        var edge = new ToggleEdge();
        Assert.True(edge.Accept(true, false, 100));
        Assert.False(edge.Accept(true, false, 600));
        Assert.False(edge.Accept(true, true, 601));
        Assert.True(edge.Accept(true, false, 650));
    }
    [Fact]
    public void NonGameShortcutStillWorksAcrossClockWrap()
    {
        var edge = new ToggleEdge();
        Assert.True(edge.Accept(false, false, int.MaxValue));
        Assert.False(edge.Accept(true, false, int.MinValue));
        Assert.False(edge.Accept(true, true, int.MinValue + 50));
        Assert.True(edge.Accept(false, false, int.MinValue + 80));
    }
    [Fact]
    public void MovingTheMicNeverReturnsToATap()
    {
        var d = new DragTrack(new(410, 220), new(140, 186), 1);
        Assert.Null(d.Move(new(413, 222), 1));
        Assert.Equal(new System.Drawing.Point(145, 186), d.Move(new(415, 220), 1));
        Assert.Equal(new System.Drawing.Point(140, 186), d.Move(new(410, 220), 1));
        Assert.True(d.Dragged);
    }
    [Fact]
    public void GripFollowsCursorAcrossDpiAndNegativeScreens()
    {
        var d = new DragTrack(new(117, 134), new(100, 100), 1);
        Assert.Equal(new System.Drawing.Point(-84, -268), d.Move(new(-50, -200), 2));
    }
    private readonly DryRun run = new();
    public ControlsTests() => run.Enable(true, 0);
    private void Tap(long now = 1, nint window = 42) => run.Input(Gesture.Toggle, now, window, false);

    [Fact]
    public void ToggleStartsThenSendsOnce()
    {
        Tap();
        Assert.True(run.Listening);
        Tap(1000);
        Tap(1010);
        Assert.Equal(Phase.Sent, run.State);
        Assert.Equal(1, run.Starts);
        Assert.Equal(1, run.Sends);
        run.Tick(2700, 42);
        Assert.Equal(Phase.Ready, run.State);
    }
    [Fact]
    public void EscapeOnlyWhenArmedAndActive()
    {
        run.Input(Gesture.Escape, 0, 42, true);
        Assert.Equal(Phase.Ready, run.State);
        Tap();
        run.Input(Gesture.Escape, 500, 42, false);
        Assert.True(run.Listening);
        run.Input(Gesture.Escape, 600, 42, true);
        Assert.Equal(1, run.Sends);
    }
    [Fact]
    public void DoubleTapStopsWithoutSending()
    {
        Tap(); Tap(20);
        Assert.Equal(Phase.Discarded, run.State);
        Assert.Equal(0, run.Sends);
    }
    [Fact]
    public void ExplicitCancelDrops()
    {
        Tap();
        run.Input(Gesture.Discard, 1200, 42, false);
        Assert.Equal(1, run.Drops);
        Assert.Equal(0, run.Sends);
    }
    [Fact]
    public void QuietDisablesEveryInput()
    {
        Tap();
        run.Enable(false, 400);
        foreach (var g in Enum.GetValues<Gesture>()) run.Input(g, 500, 42, true);
        Assert.False(run.Active);
        Assert.Equal(1, run.Drops);
        Assert.Equal(0, run.Sends);
    }
    [Fact]
    public void NoTargetNoStart()
    {
        Tap(1, 0);
        Assert.False(run.Listening);
    }
    [Fact]
    public void TimeoutWinsEvenBeforeTimerTick()
    {
        Tap();
        Tap(30001);
        Assert.Equal(Phase.TimedOut, run.State);
        Assert.Equal(0, run.Sends);
    }
    [Fact]
    public void FocusChangeDuringTapCancels()
    {
        Tap();
        Tap(800, 76);
        Assert.Equal(Phase.Interrupted, run.State);
        Assert.Equal(0, run.Sends);
    }
    [Fact]
    public void InvalidClickCannotSend()
    {
        var latch = new PressLatch();
        Assert.False(latch.Release(run.Generation, true));
        latch.Press(run.Generation); Tap();
        Assert.False(latch.Release(run.Generation, true));
        latch.Press(run.Generation); latch.Clear();
        Assert.False(latch.Release(run.Generation, true));
        latch.Press(run.Generation);
        Assert.False(latch.Release(run.Generation, false));
        Assert.False(latch.Release(run.Generation, true));
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MixKeyAndButton(bool keyFirst)
    {
        var button = new PressLatch();
        void Click(int ms)
        {
            button.Press(run.Generation);
            if (button.Release(run.Generation, true)) Tap(ms);
        }
        if (keyFirst) { Tap(); Click(1000); }
        else { Click(1); Tap(1000); }
        Assert.Equal(1, run.Starts);
        Assert.Equal(1, run.Sends);
    }
    [Fact]
    public void RepeatedMatchedTaps()
    {
        for (int i = 0; i < 20; i++) Tap(i * 700);
        Assert.Equal(10, run.Starts);
        Assert.Equal(10, run.Sends);
    }
    [Theory]
    [InlineData("a&b")]
    [InlineData("a b")]
    [InlineData("t3\n")]
    [InlineData("%PATH%")]
    [InlineData("--help")]
    [InlineData("a|b")]
    [InlineData("")]
    public void InvalidIdsNeverReachLauncher(string id) => Assert.False(Probe.Valid(id));

    [Fact]
    public void CyclesCountOnlyDisplays()
    {
        using var t = new Trial(0, "");
        for (int i = 0; i <= 60000; i += 75) t.Step(t.Start + i);
        Assert.Equal(100, t.Cycles);
        Assert.False(t.Visible);
        Assert.True(t.Done);
    }
    [Fact]
    public void LateFrameDoesNotStallCards()
    {
        using var t = new Trial(0, "");
        t.Step(t.Start);
        t.Step(t.Start + 900);
        t.Step(t.Start + 975);
        Assert.True(t.Visible);
        Assert.Equal(1, t.Cycles);
    }
    [Fact]
    public async Task ExplicitStatusProbe()
    {
        var id = Environment.GetEnvironmentVariable("SIDEKICK_TEST_THREAD");
        if (string.IsNullOrEmpty(id)) return;
        var result = await Probe.Read(id, CancellationToken.None);
        Assert.NotEmpty(result);
    }
}
