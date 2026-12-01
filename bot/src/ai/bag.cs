using Tobenate.Ai.Tasks;
using Tobenate.Inventory;
using Tobenate.Util;

namespace Tobenate.Ai;

/// <summary>keeping room in the inventory: what to throw out, which way to throw it, and not picking it back up.</summary>
public sealed class Bag
{
    private readonly Brain _brain;

    public Bag(Brain brain) => _brain = brain;

    private Core.Bot Bot => _brain.Bot;

    /// <summary>
    /// drops the most useless stack to make room. true when something was dropped. it goes up and out (a throw lands
    /// ~3 blocks off) the most open way that is away from where we are heading: thrown ahead, we walk over it and pick
    /// it straight back up; into a wall, it bounces back to our feet. with no room to throw anywhere, nothing is
    /// thrown (a full inventory of cobblestone is better than an endless drop / pick up loop).
    /// </summary>
    public bool MakeRoom(bool force = false)
    {
        if (Bot.Inventory.Busy || Bot.Inventory.Open != null) return false;
        // never what the running tasks are collecting (anywhere in the chain, not just at the top)
        var keep = new HashSet<string>();
        foreach (var t in _brain.Current?.Chain() ?? Enumerable.Empty<BotTask>())
            if (t is ObtainTask o) keep.Add(o.Item);
        // what was thrown out twice lately is being picked up again (it lands at our feet): drop something else this time,
        // not the same stack every 3 seconds (that loop kept the inventory busy for ten minutes, so a crafting table
        // could never be taken in hand)
        var again = new HashSet<string>(RecentDrops.Where(d => Bot.TickCount - d.Tick < 600).GroupBy(d => d.Item)
            .Where(g => g.Count() >= 2).Select(g => g.Key));
        int slot = _brain.Knowledge.PickDropSlot(new HashSet<string>(keep.Concat(again)));
        if (slot < 0) slot = _brain.Knowledge.PickDropSlot(keep);
        if (slot < 0) return false;
        if (slot >= 0 && again.Contains(Bot.Inventory.Inv[slot].Name) && Bot.TickCount % 200 != 0) return false;   // nothing new to drop: wait, do not loop
        // force: the caller cannot go on with a full bag (craft, gather). in a shaft / tunnel with nowhere to throw, throw
        // anyway into the most open way (it may bounce back, but being stuck for good is worse than a drop / pick up
        // round: the freed slot is used within the item's 2 second pickup delay)
        if (ThrowYaw(force) is not { } yaw) return false;
        var stack = Bot.Inventory.Inv[slot];
        Log.Info("[ai] dropping " + stack + " to make room");
        Bot.Look.LookAtAngles(yaw, -30f);
        RecentDrops.Add((Bot.Body.EyePosition, Bot.TickCount, stack.Name));
        if (RecentDrops.Count > 40) RecentDrops.RemoveAt(0);
        // the head has to be round before the throw (up to 180 degrees at 28 a tick)
        Bot.Inventory.Run("drop junk", new InvStep[] { new WaitStep(8) }.Concat(Bot.Inventory.DropStack(slot)));
        return true;
    }

    /// <summary>what we threw away lately: where, when, what (so it is never gone back for).</summary>
    public List<(Vec3 At, long Tick, string Item)> RecentDrops { get; } = new();

    /// <summary>an item entity that is something we threw away in the last two minutes.</summary>
    public bool IsOurDrop(Entities.TrackedEntity e) =>
        e.IsItem && RecentDrops.Any(d => d.Item == e.Item.Name && Bot.TickCount - d.Tick < 2400 && e.SpawnPosition.DistanceToSqr(d.At) < 9);

    /// <summary>
    /// the way to throw: of eight directions, the one with the most open air (up to 5 blocks at eye height) that points
    /// away from where we are going (the path ahead, else our heading). null when nowhere has 2 blocks of room.
    /// </summary>
    private float? ThrowYaw(bool force = false)
    {
        float? roomiest = null;
        double roomiestFree = -1;
        var eye = Bot.Body.EyePosition;
        float heading = Bot.Body.YRot;
        var path = Bot.Nav.CurrentPath;
        if (Bot.Nav.Active && path != null && path.Steps.Count > 1)
        {
            var ahead = path.Steps[Math.Min(path.Steps.Count - 1, 4)].Pos;
            if (Math.Abs(ahead.X + 0.5 - eye.X) + Math.Abs(ahead.Z + 0.5 - eye.Z) > 0.5)
                heading = Mth.YawTo(ahead.X + 0.5 - eye.X, ahead.Z + 0.5 - eye.Z);
        }
        float? best = null;
        double bestScore = double.MinValue;
        for (int i = 0; i < 8; i++)
        {
            float yaw = heading + 180 + i * 45;
            var dir = Mth.DirectionFromAngles(yaw, -30f);
            var hit = Interact.Raycast.Cast(Bot.Level, eye, eye + dir.Scale(5), outlines: false);
            double free = hit == null ? 5 : hit.Value.Point.DistanceTo(eye);
            if (free > roomiestFree) { roomiestFree = free; roomiest = yaw; }
            if (free < 2) continue;
            double behind = Math.Abs(Mth.WrapDegrees(yaw - heading - 180));   // 0 = straight behind
            double score = free - behind / 45.0;
            if (score > bestScore) { bestScore = score; best = yaw; }
        }
        return best ?? (force ? roomiest : null);
    }
}
