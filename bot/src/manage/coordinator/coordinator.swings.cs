using System.Collections.Concurrent;

namespace Tobenate.Manage;

/// <summary>
/// taking turns to hit: a player hit in full cannot be hurt in full again for 10 ticks (LivingEntity.hurt), so when
/// several of us are on one player, swings that land together are wasted. one of us takes each window.
/// </summary>
public static partial class Coordinator
{
    private static readonly ConcurrentDictionary<string, (long At, string By)> Swings = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object SwingGate = new();
    /// <summary>a window is one bot's for this long (a little under the 10 ticks of immunity).</summary>
    private const int SwingWindowMs = 450;

    /// <summary>
    /// may <paramref name="bot"/> swing at <paramref name="target"/> now? true (and the window is its) unless another of
    /// us swung at them inside the last window.
    /// </summary>
    public static bool TakeSwing(string target, string bot)
    {
        long now = Environment.TickCount64;
        lock (SwingGate)
        {
            if (Swings.TryGetValue(target, out var s) && !s.By.Equals(bot, StringComparison.OrdinalIgnoreCase) && now - s.At < SwingWindowMs)
                return false;
            Swings[target] = (now, bot);
            return true;
        }
    }
}
