using System.Diagnostics;

namespace Tobenate.Core;

/// <summary>fixed 20 ticks per second loop (50 ms), drift corrected like the game's own tick timer.</summary>
public sealed class TickLoop
{
    public const int TicksPerSecond = 20;
    private const double TickMs = 1000.0 / TicksPerSecond;

    private readonly Action _tick;
    private readonly Func<bool> _running;

    public TickLoop(Action tick, Func<bool> running)
    {
        _tick = tick;
        _running = running;
    }

    public void Run()
    {
        var clock = Stopwatch.StartNew();
        double nextTick = TickMs;
        while (_running())
        {
            double now = clock.Elapsed.TotalMilliseconds;
            if (now < nextTick)
            {
                Thread.Sleep((int)Math.Max(1, Math.Min(nextTick - now, 5)));
                continue;
            }

            // if we fell far behind (e.g. a debugger pause) do not try to catch up with a burst of ticks
            if (now - nextTick > 1000) nextTick = now;
            nextTick += TickMs;
            _tick();
        }
    }
}
