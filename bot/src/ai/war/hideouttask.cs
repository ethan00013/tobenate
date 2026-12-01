using Tobenate.Ai.Goals;
using Tobenate.Ai.Tasks;
using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;
using Tobenate.Data;
using Tobenate.Manage;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.War;

/// <summary>
/// digs the fleet's hideout: a room <see cref="Constants.HideoutDepth"/> blocks under the home, in solid ground (no
/// water, lava or cave next to it), lit with torches so a bed there is a place to wake up. what a group of players does
/// on a server with raiders: nothing on the surface but a hole. once it is dug the home moves into it, and the beds,
/// the stash and the waiting all happen down there (<see cref="Coordinator.HideoutBuilt"/>).
/// </summary>
public sealed class HideoutTask : BotTask
{
    private readonly BlockPos _home;
    private BlockPos? _room;
    private int _phase, _minedFails, _torchTries;
    private readonly HashSet<BlockPos> _skip = new();

    public HideoutTask(BlockPos home) => _home = home;

    public override string Name => _room is { } r ? $"digging the hideout at {r}" : "finding a spot for the hideout";
    public override bool AllowsDetours => false;

    private static int Half => Constants.HideoutWidth / 2;

    /// <summary>every cell of the room: the floor is under them, the ceiling over the top row.</summary>
    private static IEnumerable<BlockPos> Cells(BlockPos room)
    {
        for (int y = 0; y < Constants.HideoutHeight; y++)
        for (int dx = -Half; dx <= Half; dx++)
        for (int dz = -Half; dz <= Half; dz++)
            yield return room.Offset(dx, y, dz);
    }

    /// <summary>
    /// solid ground for a room here: the room and a shell of one block round it loaded, no fluid anywhere in it (a wall
    /// that opens on water floods the beds), not much open cave in it, floor under every cell.
    /// </summary>
    private static bool Sound(Core.Bot bot, BlockPos room)
    {
        var level = bot.Level;
        var reg = BlockRegistry.Instance;
        if (room.Y < level.MinY + 4) return false;
        int air = 0;
        for (int y = -1; y <= Constants.HideoutHeight; y++)
        for (int dx = -Half - 1; dx <= Half + 1; dx++)
        for (int dz = -Half - 1; dz <= Half + 1; dz++)
        {
            int x = room.X + dx, yy = room.Y + y, z = room.Z + dz;
            if (!level.HasChunk(x, z)) return false;
            int st = level.GetState(x, yy, z);
            if (reg.Fluid(st) != FluidKind.None) return false;
            bool inside = y >= 0 && y < Constants.HideoutHeight && Math.Abs(dx) <= Half && Math.Abs(dz) <= Half;
            bool floor = y == -1 && Math.Abs(dx) <= Half && Math.Abs(dz) <= Half;
            if (st == 0)
            {
                if (floor) return false;   // (a hole in the floor: a cave under it)
                air++;
            }
            if (inside && GameData.BlockOfState(st).Unbreakable) return false;
        }
        // (a few open cells is a small cave crossing the room; more is a cave the mobs come up)
        return air <= 12;
    }

    /// <summary>a room already dug here (an earlier try that had no torches): open inside, floor under it, dry.</summary>
    private static bool Dug(Core.Bot bot, BlockPos room)
    {
        var reg = BlockRegistry.Instance;
        foreach (var c in Cells(room))
        {
            if (!bot.Level.HasChunk(c.X, c.Z)) return false;
            int st = bot.Level.GetState(c.X, c.Y, c.Z);
            if (reg.Fluid(st) != FluidKind.None || st != 0 && !Interact.Placer.CanPlaceInto(st) && GameData.BlockName(st) is not ("torch" or "wall_torch")) return false;
        }
        for (int dx = -Half; dx <= Half; dx++)
        for (int dz = -Half; dz <= Half; dz++)
            if (bot.Level.GetState(room.X + dx, room.Y - 1, room.Z + dz) == 0) return false;
        return true;
    }

    /// <summary>a sound spot under the home: straight down first, then a little to the side, then deeper.</summary>
    private BlockPos? Pick(Core.Bot bot)
    {
        foreach (int depth in new[] { Constants.HideoutDepth, Constants.HideoutDepth + 5, Constants.HideoutDepth + 10 })
        foreach (var (ox, oz) in new[] { (0, 0), (10, 0), (0, 10), (-10, 0), (0, -10), (10, 10), (-10, -10) })
        {
            var r = new BlockPos(_home.X + ox, _home.Y - depth, _home.Z + oz);
            if (!bot.Level.Border.Inside(r.X, r.Z, 16) || !bot.CanEdit(r)) continue;
            if (Dug(bot, r) || Sound(bot, r)) return r;
        }
        return null;
    }

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        string server = Coordinator.ServerOf(bot);
        if (Coordinator.HasHideout(server)) return TaskStatus.Done;   // (someone else finished it)
        if (Progression.Have(brain, "stone_pickaxe") == 0) return Fail("no pickaxe to dig with");
        switch (_phase)
        {
            case 0:
                // close enough that the ground under the home is loaded
                if (bot.Body.Pos.DistanceTo(_home.Center) > 24)
                {
                    Run(new GoToTask(new GoalNear(_home, 4), "home", new NavOptions { MaxNodes = 20000 }, 20 * 120));
                    return TaskStatus.Running;
                }
                _room = Pick(bot);
                if (_room == null)
                {
                    Coordinator.HideoutFailed(server, "no solid ground under the home", final: true);
                    return Fail("no solid ground under the home");
                }
                brain.Say($"digging the fleet a hideout at {_room}", important: false);
                _phase = 1;
                return TaskStatus.Running;
            case 1:
                // down to it (the path digs its own way: a stair, or a shaft with a pillar back up)
                if (bot.Body.Pos.DistanceTo(_room!.Value.Center) > 3)
                {
                    if (Age > 20 * 60 * 3 && _phase == 1)
                    {
                        Coordinator.HideoutFailed(server, "could not get down to it");
                        return Fail("could not get down to the hideout");
                    }
                    Run(new GoToTask(new GoalNear(_room.Value, 1), "the hideout", new NavOptions { MaxNodes = 20000 }, 20 * 90));
                    return TaskStatus.Running;
                }
                _phase = 2;
                return TaskStatus.Running;
            case 2:
            {
                // the room, nearest block first (so it opens up round us and every next block is in reach)
                var me = bot.Body.Pos;
                var next = Cells(_room!.Value).Where(c => !_skip.Contains(c))
                    .Where(c => { int st = bot.Level.GetState(c.X, c.Y, c.Z); return st != 0 && !Interact.Placer.CanPlaceInto(st); })
                    .OrderBy(c => c.DistSqr(me)).FirstOrDefault(new BlockPos(int.MinValue, 0, 0));
                if (next.X != int.MinValue)
                {
                    Run(new MineBlockTask(next, collect: true));
                    return TaskStatus.Running;
                }
                _phase = 3;
                return TaskStatus.Running;
            }
            case 3:
            {
                // light: torches in the corners (a bed in the dark is a respawn into the mobs)
                var corners = new[] { (-Half, -Half), (Half, -Half), (-Half, Half), (Half, Half) }
                    .Select(c => _room!.Value.Offset(c.Item1, 0, c.Item2)).Take(Constants.HideoutTorches).ToList();
                var unlit = corners.Where(c => GameData.BlockName(bot.Level.GetState(c.X, c.Y, c.Z)) is not ("torch" or "wall_torch")).ToList();
                // (two lit corners light the room enough to wake up in; a dark one is a mob spawner with our beds in it)
                if (unlit.Count == 0 || unlit.Count <= corners.Count - 2 && _torchTries > 12) { _phase = 4; return TaskStatus.Running; }
                if (bot.Inventory.Inv.Count("torch") == 0)
                {
                    _torchTries += 4;
                    var plan = brain.Planner.Plan("torch", unlit.Count);
                    if (_torchTries <= 8 && plan.Possible && plan.Seconds < 300) { Run(new ObtainTask("torch", unlit.Count)); return TaskStatus.Running; }
                    // no torches to be had now: the room stays dug, the next try (with coal by then) lights it
                    return Fail("no torches for the hideout yet");
                }
                if (_torchTries > 24) return Fail("the torches would not go up");
                var spot = unlit.OrderBy(c => c.DistSqr(bot.Body.EyePosition)).First();
                if (Math.Sqrt(spot.DistSqr(bot.Body.EyePosition)) > 4)
                {
                    Run(new GoToTask(new GoalNear(spot, 2), "a corner", new NavOptions { MaxNodes = 2000 }, 20 * 15));
                    return TaskStatus.Running;
                }
                if (!bot.Hotbar.HoldItem("torch")) return TaskStatus.Running;
                var r = bot.Placer.Place(spot, bot.Inventory.Inv.Selected);
                if (r is Interact.PlaceResult.NoSupport or Interact.PlaceResult.Blocked or Interact.PlaceResult.OutOfReach or Interact.PlaceResult.Protected) _torchTries++;
                return TaskStatus.Running;
            }
            default:
                Coordinator.HideoutBuilt(server, _room!.Value, bot.Config.Username);
                brain.Say("the hideout is dug: beds and the stash go down there", important: false);
                return TaskStatus.Done;
        }
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (child is MineBlockTask m && status == TaskStatus.Failed)
        {
            _skip.Add(m.Pos);   // (lava behind it, protected: leave that block, the room is a block smaller)
            if (++_minedFails > 20)
            {
                Coordinator.HideoutFailed(Coordinator.ServerOf(brain.Bot), "too many blocks would not break");
                return Fail("too many blocks would not break");
            }
        }
        if (child is GoToTask && status == TaskStatus.Failed && _phase == 1 && Age > 20 * 60 * 3)
        {
            Coordinator.HideoutFailed(Coordinator.ServerOf(brain.Bot), "could not get down to it");
            return Fail("could not get down to the hideout");
        }
        return TaskStatus.Running;
    }
}
