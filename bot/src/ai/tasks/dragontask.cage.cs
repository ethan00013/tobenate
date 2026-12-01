using Tobenate.Entities;
using Tobenate.Interact;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>the dragon fight: caged crystals (pillar up beside the cage, break a window, come back down).</summary>
public sealed partial class DragonTask
{
    private int _cageFor = -1, _cageTries, _towerGround = int.MinValue;

    /// <summary>the top solid block of a column below y 90 (int.MinValue when unknown).</summary>
    private static int GroundLevel(Core.Bot bot, int x, int z)
    {
        var reg = BlockRegistry.Instance;
        for (int y = 75; y > 30; y--)
            if (reg.Shape(bot.Level.GetState(x, y, z)).Length > 0) return y;
        return int.MinValue;
    }
    private BlockPos _tower;
    private (int X, int Z) _cageSide, _cagePerp;

    /// <summary>one jump-and-place up the column we stand in: centred, look straight down, jump, block under the feet.</summary>
    private int _pillarFromY = int.MinValue;

    private void PillarUp(Core.Bot bot, BlockPos feet, ref PlayerInput input)
    {
        var body = bot.Body;
        if (!bot.Hotbar.HoldThrowaway()) return;
        bot.Look.LookAtAngles(body.YRot, 90f);
        input = input with { Forward = false, Backward = false, Left = false, Right = false, Sprint = false, Shift = false, Jump = false };
        // in the air: the block goes where we jumped from (the feet cell moves up with us mid jump, so it is
        // remembered at the jump, not worked out from where we are now)
        if (!body.OnGround && _pillarFromY != int.MinValue)
        {
            var cell = new BlockPos(feet.X, _pillarFromY, feet.Z);
            if (body.Pos.Y >= _pillarFromY + 1.0 && Placer.CanPlaceInto(bot.Level.GetState(cell.X, cell.Y, cell.Z)))
                bot.Placer.Place(cell, bot.Inventory.Inv.Selected, requireAim: false);
            return;
        }
        if (body.OnGround)
        {
            _pillarFromY = Mth.Floor(body.Pos.Y + 0.01);
            // never jump off a block the server has not confirmed yet: it may vanish under us
            if (bot.Placer.IsPending(feet.Below)) return;
            // drift back to the column's middle (the edge is a 20 block fall)
            double ox = feet.X + 0.5 - body.Pos.X, oz = feet.Z + 0.5 - body.Pos.Z;
            if (ox * ox + oz * oz > 0.25 * 0.25)
            {
                float yaw = Mth.YawTo(ox, oz);
                bot.Look.LookAtAngles(yaw, 90f);
                input = input with { Forward = true, Shift = true };
                return;
            }
            if (bot.Look.RemainingDegrees < 15f) input = input with { Jump = true };
        }
    }

    /// <summary>
    /// opens a cage: pillar up beside it on the island side, break the two bars level with the crystal (a window), and
    /// come back down; the crystal is then shot through the window like the others (from 12+ blocks: its blast kills
    /// at close range). false when there is no caged crystal to work on.
    /// </summary>
    private bool CageStep(Brain brain, Vec3 pos, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (bot.Inventory.Inv.Count("cobblestone") + bot.Inventory.Inv.Count("netherrack") + bot.Inventory.Inv.Count("dirt") < 24) return false;
        ScanCrystals(bot);
        TrackedEntity? caged = null;
        foreach (var c in _cagedCrystals)
            if (c.Id == _cageFor) { caged = c; break; }
            else if (caged == null || c.Position.DistanceToSqr(pos) < caged.Position.DistanceToSqr(pos)) caged = c;
        if (caged == null) return false;
        var cp = BlockPos.Of(caged.Position);
        if (_cageFor != caged.Id)
        {
            _cageFor = caged.Id;
            _cageTries = 0;
            // the side that faces the island's middle: the window is shot through from there
            double ox = -caged.Position.X, oz = -caged.Position.Z;
            _cageSide = Math.Abs(ox) >= Math.Abs(oz) ? (Math.Sign(ox), 0) : (0, Math.Sign(oz));
            if (_cageSide == (0, 0)) _cageSide = (1, 0);
            // the tower goes one off to the side of the window's front, never right in front of it: the shot from the
            // ground comes up at an angle through the cells in front of the window, and a tower there (or what is
            // left of it) blocks it
            _cagePerp = (-_cageSide.Z, _cageSide.X);
            _tower = new BlockPos(cp.X + 3 * _cageSide.X + _cagePerp.X, cp.Y, cp.Z + 3 * _cageSide.Z + _cagePerp.Z);
            _towerGround = GroundLevel(bot, _tower.X, _tower.Z);
            Log.Combat($"crystal #{caged.Id} at {cp} is caged: pillaring up at {_tower} to break a window in it");
        }
        var feet = BlockPos.Of(pos);
        var bar1 = new BlockPos(cp.X + 2 * _cageSide.X, cp.Y, cp.Z + 2 * _cageSide.Z);
        var bar2 = bar1.Above;
        bool atTower = feet.X == _tower.X && feet.Z == _tower.Z && Math.Abs(feet.Y - _tower.Y) <= 1 && bot.Body.OnGround;
        if (!atTower)
        {
            // the climb is the dangerous part (no walls until the top): start it only while the dragon is landing
            // on the fountain or sitting there (phases 2-3, 5-7), or far off. until then the rest of the fight goes on
            var dragon = bot.Entities.Nearest(pos, 400, e => e.TypeName == "ender_dragon");
            double dragonOff = dragon == null ? 999 : Math.Sqrt(Mth.Square(dragon.Position.X - _tower.X) + Mth.Square(dragon.Position.Z - _tower.Z));
            bool calm = dragon == null || dragon.DragonPhase is 2 or 3 or 5 or 6 or 7 || dragonOff > 90
                        // only caged ones left: there is nothing else to do while it heals off them, so climb unless it
                        // is right at the tower (waiting for a perch here just stood us still for 30 s)
                        || Crystals(bot).Count == 0 && dragonOff > 50 && dragon!.DragonPhase != Charging;
            if (!calm && pos.Y < _tower.Y - 6) return false;
            // standing in the tower's column: pillar straight up. a path search to a point 20 blocks up in the air runs
            // out of nodes (30000, ~1 s) every block and climbed one block per two seconds
            if (feet.X == _tower.X && feet.Z == _tower.Z && feet.Y < _tower.Y && bot.Hotbar.HasThrowaway)
            {
                _doing = $"pillaring up beside the caged crystal #{caged.Id}";
                bot.Nav.Stop();
                PillarUp(bot, feet, ref input);
                return true;
            }
            if (++_cageTries > 4)
            {
                GiveUp(bot, caged.Id, CageRetryTicks);
                Log.Combat($"could not get up beside caged crystal #{caged.Id}: leaving it for now");
                return true;
            }
            _doing = $"pillaring up beside the caged crystal #{caged.Id}";
            // walk to the top of whatever is in the tower's column (the ground, or our tower from an earlier try): a
            // cheap search on the island. the climb itself is the direct pillar above, no path search per block
            int top = int.MinValue;
            for (int y = _tower.Y - 1; y > 30; y--)
                if (BlockRegistry.Instance.Shape(bot.Level.GetState(_tower.X, y, _tower.Z)).Length > 0) { top = y; break; }
            var foot = top == int.MinValue ? _tower : new BlockPos(_tower.X, top + 1, _tower.Z);
            Run(new GoToTask(new GoalBlock(foot), "beside the cage", new NavOptions { MaxNodes = 30000, MaxFall = 3 }, 20 * 90));
            return true;
        }
        // up there: first wall ourselves in on the two outer sides (the dragon's wings push anyone near them 4 blocks
        // a tick sideways, shield or not, and that is a 20 block fall). a one wide tower has nothing beside our feet to
        // build on, so the walls start a layer down, against the tower's own top block. never on the cage side (its
        // bars are the wall) and never in the column in front of the window (the shot comes through there)
        input = input with { Forward = false, Sprint = false, Jump = false, Shift = true };
        var reg = BlockRegistry.Instance;
        foreach (int dy in new[] { -1, 0, 1 })
            foreach (var (dx, dz) in new[] { (_cageSide.X, _cageSide.Z), (_cagePerp.X, _cagePerp.Z) })
            {
                var cell = feet.Offset(dx, dy, dz);
                int st = bot.Level.GetState(cell.X, cell.Y, cell.Z);
                if (reg.Shape(st).Length > 0 || !Placer.CanPlaceInto(st)) continue;
                _doing = $"walling in beside the cage of crystal #{caged.Id}";
                if (!bot.Hotbar.HoldThrowaway()) return false;
                var r = bot.Placer.Place(cell, bot.Inventory.Inv.Selected, requireAim: false);
                if (r is PlaceResult.NoSupport or PlaceResult.Blocked or PlaceResult.NoItem or PlaceResult.Protected) continue;
                return true;
            }
        // then break the bars level with the crystal (and our eyes): the one right beside the tower first (it is in
        // the way of the reach to the window's own bars), then the window
        bool open = true;
        var side1 = bar1.Offset(_cagePerp.X, 0, _cagePerp.Z);
        foreach (var b in new[] { side1.Above, side1, bar2, bar1 })
        {
            if (Data.GameData.BlockName(bot.Level.GetState(b.X, b.Y, b.Z)) != "iron_bars") continue;
            open = false;
            _doing = $"breaking the cage of crystal #{caged.Id}";
            if (bot.Hotbar.HoldBestToolFor(Data.GameData.BlockOfState(bot.Level.GetState(b.X, b.Y, b.Z)))) bot.Digger.Dig(b);
            return true;
        }
        if (open)
        {
            Log.Combat($"cage of crystal #{caged.Id} open: back down to shoot it from a distance");
            _towerBase = _towerGround == int.MinValue ? 62 : _towerGround;
        }
        return true;
    }

    private int _towerBase = int.MinValue;

    /// <summary>up off the island near the tower (on it, on its walls): too high to walk anywhere from.</summary>
    private bool FeetOnTower(Core.Bot bot, Vec3 pos)
    {
        var f = BlockPos.Of(pos);
        if (Math.Abs(f.X - _tower.X) > 1 || Math.Abs(f.Z - _tower.Z) > 1) return false;
        int g = GroundLevel(bot, f.X, f.Z);
        return f.Y > (g == int.MinValue ? 62 : g) + 3;
    }

    /// <summary>
    /// back down our own tower after opening a cage: dig the block under our feet, one at a time (a path search out of
    /// a walled-in tower top tends to find nothing). true while still coming down.
    /// </summary>
    private bool Descend(Core.Bot bot, ref PlayerInput input)
    {
        if (_towerBase == int.MinValue) return false;
        var pos = bot.Body.Pos;
        var feet = BlockPos.Of(pos);
        // straight down from wherever we are (knocked off the column top onto the wall, it is that column): never a
        // path search from up here, it bridges off the tower looking for a way down that drops 3 or less
        int ground = GroundLevel(bot, feet.X, feet.Z);
        if (ground == int.MinValue || feet.Y <= ground + 1 || bot.Body.InWater)
        {
            Log.Combat(ground == int.MinValue ? "nothing under me to dig down to: leaving the tower to the fall code" : "back down from the cage");
            _towerBase = int.MinValue;
            return false;
        }
        _doing = "coming back down my tower";
        input = input with { Forward = false, Sprint = false, Jump = false, Shift = false };
        if (!bot.Body.OnGround) return true;   // falling the block we just dug
        var below = feet.Below;
        int st = bot.Level.GetState(below.X, below.Y, below.Z);
        if (BlockRegistry.Instance.Shape(st).Length == 0)
        {
            // on the ground over air: we stand on the edge of a block beside the column (stood here 40 s). step to
            // the column's middle and drop
            double ox = feet.X + 0.5 - pos.X, oz = feet.Z + 0.5 - pos.Z;
            float yaw = Mth.YawTo(ox, oz);
            bot.Look.LookAtAngles(yaw, 30f);
            input = input with { Forward = Math.Abs(Mth.WrapDegrees(yaw - bot.Body.YRot)) < 40f };
            return true;
        }
        if (bot.Hotbar.HoldBestToolFor(Data.GameData.BlockOfState(st))) bot.Digger.Dig(below);
        return true;
    }
}
