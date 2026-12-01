using Tobenate.Entities;
using Tobenate.Util;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// the mobs a task hit lately and where: one of them that vanishes soon after a hit died there (the server sends no
/// death for a mob out of its last hit's reach), so its drop is picked up. shared by the blaze and the pearl hunts.
/// </summary>
public sealed class KillWatch
{
    private readonly Dictionary<int, (Vec3 Pos, long HitTick)> _hit = new();
    private readonly List<int> _gone = new();

    /// <summary>we hit (or shot at) it just now.</summary>
    public void Hit(TrackedEntity e, long tick) => _hit[e.Id] = (e.Position, tick);

    public bool Contains(int id) => _hit.ContainsKey(id);

    public void Forget(int id) => _hit.Remove(id);

    /// <summary>
    /// notes every <paramref name="type"/> hurt in the last two ticks (arrows too), then returns where one that was hit
    /// less than <paramref name="maxAgeTicks"/> ago and within <paramref name="range"/> of us has vanished, or null.
    /// </summary>
    public Vec3? NewKill(Core.Bot bot, string type, int maxAgeTicks, double range)
    {
        foreach (var e in bot.Entities.Within(bot.Body.Pos, 32, e => e.TypeName == type))
            if (e.LastHurtTick >= bot.TickCount - 2) _hit[e.Id] = (e.Position, bot.TickCount);
        _gone.Clear();
        foreach (var (id, _) in _hit)
            if (bot.Entities.Get(id) == null) _gone.Add(id);
        foreach (var id in _gone)
        {
            var h = _hit[id];
            _hit.Remove(id);
            if (bot.TickCount - h.HitTick >= maxAgeTicks || h.Pos.DistanceToSqr(bot.Body.Pos) > range * range) continue;
            return h.Pos;
        }
        return null;
    }
}

/// <summary>a bow draw: taking the bow in hand, how long it has been drawn, letting go (shared by the blaze and dragon fights).</summary>
public sealed class BowDraw
{
    /// <summary>ticks drawn so far, -1 when not drawing.</summary>
    public int Ticks { get; private set; } = -1;
    public bool Drawing => Ticks >= 0;

    /// <summary>a bow that is not about to break, and arrows.</summary>
    public static bool HasBow(Core.Bot bot) =>
        bot.Inventory.Inv.FindSlot(s => s.Is("bow") && s.DurabilityLeft > 1) >= 0 && bot.Inventory.Inv.Count("arrow") > 0;

    /// <summary>starts drawing; false while the bow is still being taken in hand.</summary>
    public bool TryStart(Core.Bot bot)
    {
        if (!bot.Hotbar.Hold(s => s.Is("bow") && s.DurabilityLeft > 1)) return false;
        if (!bot.Inventory.Inv.MainHand.Is("bow")) return false;
        bot.Items.StopBlock();
        bot.Items.StartUse(200);
        Ticks = 0;
        return true;
    }

    /// <summary>one more tick of drawing; the ticks drawn.</summary>
    public int Advance() => ++Ticks;

    /// <summary>lets go (a full draw fires the arrow).</summary>
    public void Release(Core.Bot bot)
    {
        bot.Items.StopUse();
        Ticks = -1;
    }
}
