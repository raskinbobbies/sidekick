using System;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Sidekick.Tests")]
namespace Sidekick;

internal enum Phase { Off, Ready, Listening, Sent, Discarded, Interrupted, TimedOut }
internal enum Gesture { Toggle, Escape, Discard, Next, Previous }
internal sealed class DryRun
{
    public Phase State { get; private set; }
    public bool Active => State != Phase.Off;
    public bool Listening => State == Phase.Listening;
    public long Generation { get; private set; }
    public int Starts { get; private set; }
    public int Sends { get; private set; }
    public int Drops { get; private set; }
    public long Since { get; private set; }
    private nint target;

    private void Set(Phase state, long now)
    {
        if (State == state) return;
        if (Listening && state != Phase.Sent) Drops++;
        if (state == Phase.Sent) Sends++;
        if (state == Phase.Listening) Starts++;
        State = state;
        Generation++;
        Since = now;
    }

    public void Enable(bool enabled, long now) => Set(enabled ? Phase.Ready : Phase.Off, now);
    public void ResetCounts() => Starts = Sends = Drops = 0;
    public void Tick(long now, nint foreground)
    {
        if (Listening)
        {
            if (foreground != target) Set(Phase.Interrupted, now);
            else if (now - Since >= 30000) Set(Phase.TimedOut, now);
        }
        else if (Active && now - Since >= 1700) Set(Phase.Ready, now);
    }

    public void Input(Gesture action, long now, nint foreground, bool escapeArmed)
    {
        if (!Active || action is Gesture.Next or Gesture.Previous) return;
        bool prior = Listening;
        Tick(now, foreground);
        if (prior && !Listening) return;
        if (action == Gesture.Escape && !escapeArmed) return;
        if (Listening)
        {
            // A dry run has no speech detector. A very short tap pair models silence.
            Set(action == Gesture.Discard || now - Since < 300 ? Phase.Discarded : Phase.Sent, now);
        }
        else if (action == Gesture.Toggle && foreground != 0 &&
                 (State == Phase.Ready || now - Since >= 400))
        {
            target = foreground;
            Set(Phase.Listening, now);
        }
    }
}

// One latch per target. A window appearing under an already pressed mouse cannot arm it.
internal sealed class PressLatch
{
    private long? down;
    public void Press(long generation) => down = generation;
    public void Clear() => down = null;
    public bool Release(long generation, bool inside)
    {
        bool ok = inside && down == generation;
        Clear();
        return ok;
    }
}
