using Tobenate.Data;
using Tobenate.Interact;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>places a utility block (crafting table, furnace, chest) next to the bot and remembers where it is.</summary>
public sealed class PlaceUtilityTask : BotTask
{
    private readonly string _item;
    private BlockPos? _spot;
    private int _tries, _relocations, _protectionWalks;
    private int _ageBase;

    public PlaceUtilityTask(string item) => _item = item;
    public BlockPos? Placed { get; private set; }
    public override string Name => "placing a " + _item.Replace('_', ' ');

    /// <summary>
    /// a free cell in reach with a solid face to click, that no entity overlaps. our own hitbox reaches into
    /// the neighbouring cells when we stand near a block edge, and the server refuses a block placed into it.
    /// </summary>
    public static BlockPos? FindSpot(Brain brain, Memory.Failures? skip = null)
    {
        var bot = brain.Bot;
        var ctx = new PathContext(bot);
        var feet = brain.Feet;
        var eye = bot.Body.EyePosition;
        BlockPos? best = null;
        double bestD = double.MaxValue;
        for (int dx = -2; dx <= 2; dx++)
        for (int dz = -2; dz <= 2; dz++)
        for (int dy = -1; dy <= 1; dy++)
        {
            if (dx == 0 && dz == 0) continue;
            var p = feet.Offset(dx, dy, dz);
            if (skip?.BlockBanned(p) == true || !bot.CanEdit(p) || Occupied(bot, p)) continue;
            int st = ctx.State(p.X, p.Y, p.Z);
            if (!Placer.CanPlaceInto(st) || ctx.IsWater(st) || ctx.IsLava(st)) continue;
            double d = p.DistSqr(eye);
            if (d > 4.0 * 4.0) continue;
            // like a player, a table can go against any solid face (a tunnel wall, the ceiling). a floor under it and
            // headroom above are only preferred, so it stays easy to reach and does not plug the way out
            if (bot.Placer.FindSupport(p, eye) == null) continue;
            bool floor = ctx.Standable(p.X, p.Y - 1, p.Z);
            bool headroom = ctx.Passable(p.X, p.Y + 1, p.Z);
            // prefer cells beside us (not diagonal), at our level
            double score = d + (dy != 0 ? 1 : 0) + (Math.Abs(dx) + Math.Abs(dz) == 1 ? -0.5 : 0) +
                           (floor ? 0 : 6) + (headroom ? 0 : 3);
            if (score < bestD) { bestD = score; best = p; }
        }
        return best;
    }

    private static bool Occupied(Core.Bot bot, BlockPos p)
    {
        var box = new Util.Aabb(p.X, p.Y, p.Z, p.X + 1, p.Y + 1, p.Z + 1);
        if (bot.Body.BoundingBox.Deflate(0.001).Intersects(box)) return true;
        return bot.Entities.Within(p.Center, 3).Any(e => !e.IsItem && !e.IsExperienceOrb && e.BoundingBox.Intersects(box));
    }

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        // placed already? (checked before the inventory: the item has left it by then)
        if (_spot is { } placedAt && GameData.BlockName(bot.Level.GetState(placedAt.X, placedAt.Y, placedAt.Z)) == _item)
        {
            if (bot.Placer.IsPending(placedAt)) return TaskStatus.Running;   // wait for the server to confirm
            Placed = placedAt;
            bot.Memory.Remember(_item, placedAt, ours: true);
            brain.Failures.Clear(AreaKey(brain));
            return TaskStatus.Done;
        }
        if (!bot.Inventory.Inv.Has(_item)) return Fail("no " + _item + " to place");
        if (bot.Inventory.Open != null) { bot.Inventory.CloseContainer(); return TaskStatus.Running; }
        if (_spot == null && !bot.CanEdit(brain.Feet) && bot.SpawnProtection.Spawn is { } spawn)
        {
            // nothing can be placed (or used) inside spawn protection: walk out of it first (a few tries: a walk that
            // keeps failing is not retried for ever)
            if (++_protectionWalks > 3) return Failed(brain, "cannot get out of spawn protection to place " + _item);
            Run(new GoToTask(new GoalOutsideSquare(spawn.X, spawn.Z, bot.SpawnProtection.Radius), "out of spawn protection",
                new NavOptions { MaxNodes = 20000 }, 20 * 120));
            return TaskStatus.Running;
        }
        // standing in water (nothing goes into water cells), or here is where placing failed lately: somewhere else
        if (_spot == null && (bot.Body.InWater || brain.Failures.Banned(AreaKey(brain))))
            return Relocate(brain, bot.Body.InWater ? "out of the water" : "somewhere i can place it");
        if (_spot == null)
        {
            _spot = FindSpot(brain, brain.Failures);
            _ageBase = OwnTicks;   // (the confirmation wait is per spot)
        }
        if (_spot == null) return Relocate(brain, "open ground");
        var p = _spot.Value;
        if (!bot.Hotbar.HoldItem(_item)) return TaskStatus.Running;
        var r = bot.Placer.Place(p, bot.Inventory.Inv.Selected);
        if (r is PlaceResult.NoSupport or PlaceResult.Blocked or PlaceResult.OutOfReach or PlaceResult.Protected)
        {
            brain.Failures.BanBlock(p, "place: " + r, 20 * 120);
            _spot = null;
            if (++_tries > 6) return Failed(brain, "could not place " + _item + ": " + r);
        }
        // (own ticks from when the spot was picked: counted on the task's age, a walk out of the water or out of spawn
        // protection longer than 20 s got every next spot banned on its first try, and the relocations ran out)
        if (_spot != null && OwnTicks - _ageBase > 20 * 20)
        {
            // a cramped or flooded spot, a refusing server: give up on this cell and try elsewhere
            brain.Failures.BanBlock(p, "place: no confirmation", 20 * 120);
            _spot = null;
            return Relocate(brain, "open ground to place on");
        }
        return TaskStatus.Running;
    }

    /// <summary>where placing this kind of block failed: the area around the bot.</summary>
    private string AreaKey(Brain brain) => Memory.Failures.Area(Key, brain.Bot.Level.DimensionName, brain.Feet);

    public override string Key => "Place:" + _item;

    /// <summary>a walk to somewhere else to place it (further each time), or the failure after three.</summary>
    private TaskStatus Relocate(Brain brain, string why)
    {
        if (_relocations >= 3) return Failed(brain, "no spot to place " + _item);
        var pos = brain.Bot.Body.Pos;
        // in the water: the nearest shore, not a random walk across the sea (it swam 60 blocks to and fro for minutes)
        if (brain.Bot.Body.InWater && NearestShore(brain.Bot) is { } shore)
        {
            _relocations++;
            Run(new GoToTask(new GoalNear(shore, 2), "to the shore", new NavOptions { MaxNodes = 30000 }, 20 * 90));
            return TaskStatus.Running;
        }
        double away = 8 << _relocations++;
        Run(new GoToTask(new GoalAway(pos.X, pos.Y, pos.Z, away), why, new NavOptions { MaxNodes = 8000 }, 20 * 40));
        return TaskStatus.Running;
    }

    /// <summary>a failure, also noted for this area (so the next try, by any task, starts by walking away).</summary>
    private TaskStatus Failed(Brain brain, string why)
    {
        brain.Failures.Note(AreaKey(brain), why);
        return Fail(why);
    }

    /// <summary>a walk that did not get anywhere is not the end: the next try looks again from wherever we are.</summary>
    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status) => TaskStatus.Running;

    /// <summary>the closest dry, standable block within 112 blocks (a solid block with two free cells above it, no water).</summary>
    private static BlockPos? NearestShore(Core.Bot bot)
    {
        var lv = bot.Level;
        var reg = BlockRegistry.Instance;
        int bx = Mth.Floor(bot.Body.Pos.X), by = Mth.Floor(bot.Body.Pos.Y), bz = Mth.Floor(bot.Body.Pos.Z);
        BlockPos? best = null;
        double bestD = double.MaxValue;
        for (int dx = -112; dx <= 112; dx += 4)
        for (int dz = -112; dz <= 112; dz += 4)
        {
            double d = dx * dx + dz * dz;
            if (d >= bestD) continue;
            int x = bx + dx, z = bz + dz;
            for (int y = by + 6; y >= by - 4; y--)
            {
                int st = lv.GetState(x, y, z);
                if (reg.Shape(st).Length == 0 || reg.Fluid(st) != FluidKind.None) continue;
                if (reg.Shape(lv.GetState(x, y + 1, z)).Length == 0 && reg.Fluid(lv.GetState(x, y + 1, z)) == FluidKind.None
                    && reg.Shape(lv.GetState(x, y + 2, z)).Length == 0 && reg.Fluid(lv.GetState(x, y + 2, z)) == FluidKind.None)
                {
                    bestD = d;
                    best = new BlockPos(x, y + 1, z);
                }
                break;
            }
        }
        return best;
    }
}
