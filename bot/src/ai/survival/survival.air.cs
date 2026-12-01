using Tobenate.Data;
using Tobenate.Entities;
using Tobenate.Inventory;
using Tobenate.Items;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Survival;

/// <summary>survival reflexes: coming up for air before drowning.</summary>
public sealed partial class SurvivalReflexes
{
    // ------------------------------------------------------------------ air

    private bool _refill;
    // a flooded hole: every way out is "too long underwater", so nothing plans one. swim straight up instead
    private int _seenUnderwaterFails;
    private long _floodWindowStart, _floodEscapeUntil;
    private int _floodFailsInWindow;
    private Vec3 _airSwimFrom;
    private long _airSwimTick, _pocketBanUntil;
    private int _refillTicks;
    private long _refillSince, _refillBan;
    private double _riseFromY;
    private long _riseTick;

    /// <summary>
    /// stuck under water with no plan out (several searches in a row turned down as too long a swim): head straight
    /// up the way a player would, through the water to air, breaking what is in the way. a bot dug into an aquifer
    /// sat at the bottom of its flooded shaft for ten minutes because every path out was "too long underwater".
    /// </summary>
    private bool EscapeFlood(ref PlayerInput input)
    {
        var nav = Bot.Nav;
        long now = Bot.TickCount;
        if (nav.UnderwaterFails != _seenUnderwaterFails)
        {
            int n = nav.UnderwaterFails - _seenUnderwaterFails;
            _seenUnderwaterFails = nav.UnderwaterFails;
            if (now - _floodWindowStart > Constants.FloodFailWindowTicks) { _floodWindowStart = now; _floodFailsInWindow = 0; }
            _floodFailsInWindow += n;
            if (_floodFailsInWindow >= Constants.FloodFailsToEscape && WaterAbove(Constants.FloodScanUp))
            {
                _floodEscapeUntil = now + Constants.FloodEscapeTicks;
                _floodFailsInWindow = 0;
                _brain.Say("flooded in here, swimming straight up", important: false);
            }
        }
        if (now >= _floodEscapeUntil) return false;
        var body = Bot.Body;
        // out: on dry ground, or floating with the head in the air and no water over it
        if (!body.InWater && body.OnGround && !WaterAbove(3) || body.InWater && !body.EyeInWater && !WaterAbove(2))
        {
            _floodEscapeUntil = 0;
            return false;
        }
        nav.Stop();
        var lv = Bot.Level;
        var reg = BlockRegistry.Instance;
        var head = PathContext.FeetOf(lv, body.Pos).Above.Above;
        int st = lv.GetState(head.X, head.Y, head.Z);
        if (reg.Shape(st).Length > 0)
        {
            // a block over the head: break it (the water above flows in, and up we go)
            if (Bot.Hotbar.HoldBestToolFor(GameData.BlockOfState(st))) Bot.Digger.Dig(head);
            Bot.Look.LookAtAngles(body.YRot, -90f);
            input = input with { Forward = false, Jump = false, Sprint = false, Shift = false };
            return true;
        }
        Bot.Look.LookAtAngles(body.YRot, -70f);
        input = input with { Forward = false, Backward = false, Left = false, Right = false, Sprint = false, Shift = false, Jump = true };
        return true;
    }

    /// <summary>water somewhere in the <paramref name="up"/> blocks over our head.</summary>
    private bool WaterAbove(int up)
    {
        var body = Bot.Body;
        var reg = BlockRegistry.Instance;
        int x = Mth.Floor(body.Pos.X), z = Mth.Floor(body.Pos.Z), y = Mth.Floor(body.EyePosition.Y);
        for (int dy = 0; dy <= up; dy++)
            if (reg.Fluid(Bot.Level.GetState(x, y + dy, z)) == FluidKind.Water) return true;
        return false;
    }

    private bool Breathe(ref PlayerInput input)
    {
        var body = Bot.Body;
        // once the air has run low (140), surface and fill the lungs (to 290) before going down again. stopping at 141
        // sent a bot on a 19 step swim down and back up every 3 seconds, for ten minutes, getting nowhere
        if (!body.EyeInWater)
        {
            _swimmingForAir = false;
            // (only while floating at the surface, for a second or two at most: the air reading is stale after a respawn
            // and a bot standing on dry land "coming up for air" forever is a frozen bot)
            if (_refill && body.InWater && Bot.Status.Air < 290 && ++_refillTicks < 60)
            {
                Bot.Nav.Stop();
                input = input with { Forward = false, Sprint = false, Jump = body.InWater };
                return true;
            }
            _refill = false;
            _refillTicks = 0;
            return false;
        }
        if (!_refill)
        {
            if (Bot.Status.Air > 140) { _swimmingForAir = false; return false; }
            if (Bot.TickCount >= _refillBan) { _refill = true; _refillSince = Bot.TickCount; }
        }
        else if (Bot.TickCount - _refillSince > 200)
        {
            // a refill that has lasted 10 s is not going to finish (a stale air reading, a bot that cannot rise): back to
            // the plain rule, which lets go of the bot as soon as the air is above 140
            _refill = false;
            _refillBan = Bot.TickCount + 400;
            if (Bot.Status.Air > 140) { _swimmingForAir = false; return false; }
        }
        // nearly through a block (digging underwater is slow: 5x with the eyes under, 5x more floating): finish it
        // when it breaks with air to spare, instead of swimming up and starting it over
        if (Bot.Digger.IsDigging && Bot.Digger.TicksLeft + 30 < Bot.Status.Air && !_swimmingForAir) return false;
        input = input with { Jump = true, Shift = false };
        if (!_swimmingForAir) Bot.Nav.Stop();   // (keep a swim to an air pocket going)
        var lv = Bot.Level;
        var reg = BlockRegistry.Instance;
        bool Solid(int x, int y, int z) => reg.Shape(lv.GetState(x, y, z)).Length > 0;

        // the body is 0.6 wide: it can stick into a neighbouring column whose ceiling (ice!) stops it rising
        var box = body.BoundingBox;
        int top = Mth.Floor(box.MaxY + 0.05);
        var cols = new List<(int X, int Z)>();
        for (int x = Mth.Floor(box.MinX); x <= Mth.Floor(box.MaxX); x++)
            for (int z = Mth.Floor(box.MinZ); z <= Mth.Floor(box.MaxZ); z++) cols.Add((x, z));
        var blocked = cols.Where(c => Solid(c.X, top, c.Z)).ToList();
        // not rising with nothing over us (a downward bubble column over magma, something our block shapes miss): a
        // bot drowned jumping straight up at one spot for 10 s. after two seconds of that, swim sideways out of it
        if (body.Pos.Y > _riseFromY + 0.3 || Bot.TickCount - _riseTick > 200) { _riseFromY = body.Pos.Y; _riseTick = Bot.TickCount; }
        bool pinned = Bot.TickCount - _riseTick > 40;
        if (blocked.Count == 0 && !pinned)
        {
            Bot.Look.LookAtAngles(body.YRot, -60f);
            return true;
        }

        // a column nearby that goes up to air without a ceiling: swim over to it
        int fx = Mth.Floor(body.Pos.X), fz = Mth.Floor(body.Pos.Z);
        (int X, int Z)? open = null;
        double bestD = double.MaxValue;
        for (int dx = -3; dx <= 3; dx++)
            for (int dz = -3; dz <= 3; dz++)
            {
                int x = fx + dx, z = fz + dz;
                if (pinned && cols.Contains((x, z))) continue;   // (the column we are stuck in is no way up)
                bool clear = true, air = false;
                for (int y = top - 1; y <= top + 8 && clear && !air; y++)
                {
                    if (Solid(x, y, z)) clear = false;
                    else if (reg.IsAir(lv.GetState(x, y, z))) air = true;
                }
                if (!clear || !air) continue;
                double d = Mth.Square(x + 0.5 - body.Pos.X) + Mth.Square(z + 0.5 - body.Pos.Z);
                if (d < bestD) { bestD = d; open = (x, z); }
            }
        if (open is { } o && bestD < 9)
        {
            // steer to the middle of it so the whole body fits under the opening
            double tx = o.X + 0.5 - body.Pos.X, tz = o.Z + 0.5 - body.Pos.Z;
            if (Math.Abs(tx) > 0.15 || Math.Abs(tz) > 0.15)
            {
                float yaw = Mth.YawTo(tx, tz);
                Bot.Look.LookAtAngles(yaw, -30f);
                input = input with { Forward = Math.Abs(Mth.WrapDegrees(yaw - body.YRot)) < 60f, Sprint = false };
            }
            else Bot.Look.LookAtAngles(body.YRot, -60f);
            return true;
        }

        // no way up nearby (a flooded tunnel): swim to the nearest air pocket, usually back the way we came
        BlockPos? pocket = null;
        double airD = double.MaxValue;
        int fy = Mth.Floor(body.Pos.Y);
        for (int dx = -10; dx <= 10; dx++)
            for (int dz = -10; dz <= 10; dz++)
                for (int dy = -4; dy <= 6; dy++)
                {
                    int x = fx + dx, y = fy + dy, z = fz + dz;
                    if (!reg.IsAir(lv.GetState(x, y, z)) || !reg.IsAir(lv.GetState(x, y + 1, z))) continue;
                    double d = dx * dx + dz * dz + dy * dy;
                    if (d < airD) { airD = d; pocket = new BlockPos(x, y, z); }
                }
        // the swim to a pocket is not moving us (stuck on something, a path that cannot be followed): forget it for a
        // few seconds and break the ceiling instead. one drowning stood still at the same spot for 11 s, swimming for air
        if (_swimmingForAir)
        {
            if (body.Pos.DistanceToSqr(_airSwimFrom) > 0.5 * 0.5) { _airSwimFrom = body.Pos; _airSwimTick = Bot.TickCount; }
            else if (Bot.TickCount - _airSwimTick > 30) { _pocketBanUntil = Bot.TickCount + 100; Bot.Nav.Stop(); }
        }
        else { _airSwimFrom = body.Pos; _airSwimTick = Bot.TickCount; }
        if (pocket is { } a && airD > 1 && Bot.TickCount >= _pocketBanUntil)
        {
            if (Bot.Nav.Goal is not GoalNear gn || gn.X != a.X || gn.Y != a.Y || gn.Z != a.Z || !Bot.Nav.Active)
                Bot.Nav.GoTo(new GoalNear(a, 1), new NavOptions { MaxNodes = 4000, AllowPlace = false });
            _swimmingForAir = true;
            Bot.Nav.Tick(ref input);
            if (Bot.Nav.Active) return true;
        }
        _swimmingForAir = false;

        // no way up nearby: break the ceiling (ice, a block over the tunnel), unless building is off
        if (!_brain.NoBuild && blocked.Count > 0)
        {
            var c = blocked[0];
            var ceiling = new BlockPos(c.X, top, c.Z);
            if (Bot.Hotbar.HoldBestToolFor(GameData.BlockOfState(lv.GetState(c.X, top, c.Z)))) Bot.Digger.Dig(ceiling);
        }
        return true;
    }
}
