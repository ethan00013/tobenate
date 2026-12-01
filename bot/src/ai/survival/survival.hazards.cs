using Tobenate.Data;
using Tobenate.Entities;
using Tobenate.Inventory;
using Tobenate.Items;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Survival;

/// <summary>survival reflexes: lava, fire, lingering clouds, being stuck inside a block, the world border.</summary>
public sealed partial class SurvivalReflexes
{
    // ------------------------------------------------------------------ lava / fire

    private long _lastLavaTick = -1000;
    private long _escapeScanTick = -1000;
    private BlockPos? _escapeTarget;
    private BlockPos? _lastSafe;

    private static bool IsStinging(int state) => GameData.BlockName(state) is "sweet_berry_bush" or "cactus" or "fire" or "soul_fire" or "magma_block";

    private bool EscapeLava(ref PlayerInput input)
    {
        var body = Bot.Body;
        // in lava, or burning next to it (the "on fire" ticks between lava hits must not count as safe)
        bool burning = Bot.Status.LastDamageType is "lava" or "in_fire" or "on_fire" && Bot.TickCount - Bot.Status.LastDamagedTick < 20;
        if (Bot.Status.LastDamageType == "lava") _lastLavaTick = Bot.TickCount;
        // burning next to lava counts as "in lava" only when the lava itself hurt us lately. burning from a piglin's arrow
        // or a blaze beside a lava lake is not a reason to sprint at "dry ground" across it (a death at 17 hp)
        bool lavaNear = burning && LavaWithin(2) && Bot.TickCount - _lastLavaTick < 40;
        // standing in a berry bush / cactus / flame: the hits come only every half second, and in between nothing "recently
        // hurt" held the escape, so the task walked us round in the bush (a death at 7 hp, 6 s in a bush)
        bool inHazard = IsStinging(Bot.Level.GetState(Mth.Floor(body.Pos.X), Mth.Floor(body.Pos.Y + 0.01), Mth.Floor(body.Pos.Z)))
                        || IsStinging(Bot.Level.GetState(Mth.Floor(body.Pos.X), Mth.Floor(body.Pos.Y + 1.0), Mth.Floor(body.Pos.Z)));
        // where we last stood dry (every tick, not only while escaping: it is the way back out when we step in)
        if (!body.InLava && body.OnGround && !inHazard && !burning) _lastSafe = PathContext.FeetOf(Bot.Level, body.Pos);
        if (!body.InLava && !inHazard && !(Bot.Status.LastDamageType is "lava" or "in_fire" or "sweet_berry_bush" or "cactus" or "hot_floor" && Bot.TickCount - Bot.Status.LastDamagedTick < 10) && !lavaNear) return false;
        input = input with { Jump = true };
        // head for the nearest dry standable spot (a lava lake is wider than 6 blocks: 14, and the cell we came from
        // when nothing is in range. standing in place swimming was a death at 20 hp in 6 s)
        var ctx = new PathContext(Bot);
        var f = BlockPos.Of(body.Pos);
        BlockPos? best = null;
        double bd = double.MaxValue;
        if (Bot.TickCount - _escapeScanTick >= 10 || _escapeTarget == null)
        {
            _escapeScanTick = Bot.TickCount;
            for (int r = 6; r <= 14 && best == null; r += 8)
            {
                for (int dx = -r; dx <= r; dx++)
                for (int dz = -r; dz <= r; dz++)
                for (int dy = -2; dy <= 4; dy++)
                {
                    if (r > 6 && Math.Abs(dx) <= 6 && Math.Abs(dz) <= 6) continue;
                    var p = f.Offset(dx, dy, dz);
                    if (!Moves.CanStandAt(ctx, p.X, p.Y, p.Z)) continue;
                    if (ctx.IsLava(ctx.State(p.X, p.Y, p.Z))) continue;
                    // not into another flame (the fire a blaze's fireball leaves on the floor burns on for good)
                    if (Hazards.Hurts(ctx.State(p.X, p.Y, p.Z)) || Hazards.Hurts(ctx.State(p.X, p.Y + 1, p.Z))
                        || Hazards.BadFloor(ctx.State(p.X, p.Y - 1, p.Z))) continue;
                    // the shore itself counts (it is lava-adjacent by definition): skipping it sent the bot swimming for
                    // land further off, through more lava. a little extra so dry land a step further wins a tie
                    double d = dx * dx + dz * dz + dy * dy * 0.5 + (ctx.LavaAdjacent(p.X, p.Y, p.Z) ? 1.5 : 0);
                    // the cell we walked in from is almost always the shortest way out
                    if (_lastSafe is { } ls && p == ls) d -= 4;
                    if (d < bd) { bd = d; best = p; }
                }
            }
            _escapeTarget = best ?? _lastSafe;
        }
        if (_escapeTarget is { } b)
        {
            float yaw = Mth.YawTo(b.X + 0.5 - body.Pos.X, b.Z + 0.5 - body.Pos.Z);
            Bot.Look.LookAtAngles(yaw, 0);
            input = input with { Forward = true, Sprint = true };
        }
        Bot.Nav.Stop();
        return true;
    }

    // ------------------------------------------------------------------ clouds

    /// <summary>
    /// standing in a lingering cloud (dragon breath, a witch's or a lingering potion): magic ignores armor and the
    /// shield, so walk straight out of it, the shortest way that has ground under it.
    /// </summary>
    private bool EscapeCloud(ref PlayerInput input)
    {
        var pos = Bot.Body.Pos;
        TrackedEntity? cloud = null;
        double depth = 0;
        foreach (var c in Bot.Entities.Within(pos, 16, e => e.TypeName == "area_effect_cloud"))
        {
            double d = Math.Sqrt(Mth.Square(c.Position.X - pos.X) + Mth.Square(c.Position.Z - pos.Z));
            double inside = c.Radius + 1.0 - d;
            if (inside > depth && Math.Abs(c.Position.Y - pos.Y) < 3) { depth = inside; cloud = c; }
        }
        if (cloud == null) return false;
        double ax = pos.X - cloud.Position.X, az = pos.Z - cloud.Position.Z;
        double away = Math.Abs(ax) + Math.Abs(az) < 0.05 ? Bot.Body.YRot : Mth.YawTo(ax, az);
        if (SafeHeading(away) is not { } yaw) return false;
        Bot.Nav.Stop();
        Bot.Items.StopUse();
        Bot.Look.LookAtAngles(yaw, 10);
        bool facing = Math.Abs(Mth.WrapDegrees(yaw - Bot.Body.YRot)) < 50;
        input = input with { Forward = facing, Sprint = facing, Shift = false, Jump = Bot.Body.HorizontalCollision && Bot.Body.OnGround };
        return true;
    }

    /// <summary>solid ground (no lava) within three blocks down, one and two blocks out that way.</summary>
    private bool GroundAhead(double yawDeg) => Hazards.SafeAhead(Bot.Level, Bot.Body.Pos, yawDeg, 1.0, 2.0);

    /// <summary>
    /// the heading closest to <paramref name="away"/> (within 160 degrees either side) that does not run off an edge
    /// or into fire: for running straight off without a path (a creeper about to blow, a cloud). null when every way
    /// is a drop.
    /// </summary>
    private float? SafeHeading(double away)
    {
        for (int i = 0; i < 9; i++)
        {
            double yaw = away + (i % 2 == 1 ? 1 : -1) * ((i + 1) / 2) * 40;
            if (GroundAhead(yaw)) return (float)yaw;
        }
        return null;
    }

    // ------------------------------------------------------------------ suffocation

    /// <summary>
    /// "in_wall" damage: a block sits in our head (gravel fell in, or the server put back a block we thought we had
    /// broken). dig out whatever solid block overlaps the body; if our copy of the world shows nothing there (it is out
    /// of step with the server), jump and push toward open air.
    /// </summary>
    private bool Unstick(ref PlayerInput input)
    {
        var body = Bot.Body;
        var box = body.BoundingBox.Deflate(0.01);
        var reg = BlockRegistry.Instance;
        BlockPos? solid = null;
        for (int y = Mth.Floor(box.MaxY); y >= Mth.Floor(box.MinY) && solid == null; y--)
            for (int x = Mth.Floor(box.MinX); x <= Mth.Floor(box.MaxX) && solid == null; x++)
                for (int z = Mth.Floor(box.MinZ); z <= Mth.Floor(box.MaxZ) && solid == null; z++)
                    foreach (var part in reg.Shape(Bot.Level.GetState(x, y, z)))
                        if (part.Move(x, y, z).Intersects(box)) { solid = new BlockPos(x, y, z); break; }
        // inside a block without being hurt: gravel or sand that fell into our shaft round the legs. no damage (that is
        // only at the eyes), so nothing reacted, and every path search started inside a solid block: a bot stood in
        // gravel at the bottom of its shaft for twenty minutes. a second of it and we dig it out
        _insideTicks = solid != null ? _insideTicks + 1 : 0;
        bool hurt = Bot.Status.LastDamageType == "in_wall" && Bot.TickCount - Bot.Status.LastDamagedTick <= 30;
        if (!hurt && _insideTicks < Constants.InsideBlockTicks) return false;
        Bot.Nav.Stop();
        if (solid is { } s)
        {
            if (Bot.Hotbar.HoldBestToolFor(GameData.BlockOfState(Bot.Level.GetState(s.X, s.Y, s.Z)))) Bot.Digger.Dig(s);
            return true;
        }
        // nothing solid as far as we know: dig at the eyes anyway (the server knows better) and move
        var head = BlockPos.Of(body.EyePosition);
        Bot.Send(Net.Packets.PlayPackets.PlayerAction(Net.Packets.PlayPackets.ActionStartDestroy, head.X, head.Y, head.Z, Interact.Face.Up, Bot.NextSequence()));
        input = input with { Jump = true, Forward = true };
        Bot.Look.LookAtAngles(body.YRot + 90, 0);
        return true;
    }

    private int _insideTicks;

    /// <summary>
    /// fire burning right by us (a blaze's fireballs leave it on the floor, and on netherrack it never goes out): punch
    /// it out like a player does, one hit each. the cell we stand in first, then the ones we could step into. true
    /// while doing it (a tick a fire).
    /// </summary>
    private bool PutOutFire()
    {
        if (_brain.NoBuild || Bot.Digger.IsDigging && !IsFire(Bot.Digger.Target)) return false;
        var feet = _brain.Feet;
        var eye = Bot.Body.EyePosition;
        BlockPos? best = null;
        double bestD = double.MaxValue;
        for (int dx = -Constants.FireReach; dx <= Constants.FireReach; dx++)
            for (int dz = -Constants.FireReach; dz <= Constants.FireReach; dz++)
                for (int dy = -1; dy <= 1; dy++)
                {
                    var p = feet.Offset(dx, dy, dz);
                    if (!IsFire(p) || !Bot.CanEdit(p) || p.DistSqr(eye) > 4.5 * 4.5) continue;
                    double d = Math.Abs(dx) + Math.Abs(dz) + Math.Abs(dy) * 0.5;
                    if (d < bestD) { bestD = d; best = p; }
                }
        if (best is not { } fire) return false;
        Bot.Nav.Stop();
        Bot.Digger.Dig(fire);   // fire breaks at the first hit, with anything in hand
        return true;
    }

    private bool IsFire(BlockPos? p) => p is { } q && IsFireState(Bot.Level.GetState(q.X, q.Y, q.Z));

    private static bool[]? _fireStates;

    /// <summary>is this block state in the fire tag (worked out once per state: PutOutFire asks 75 times a tick)?</summary>
    private static bool IsFireState(int state)
    {
        var a = _fireStates;
        if (a == null)
        {
            a = new bool[BlockRegistry.Instance.StateCount];
            for (int s = 0; s < a.Length; s++) a[s] = GameData.Tags.BlockHas("fire", GameData.BlockName(s));
            _fireStates = a;
        }
        return (uint)state < (uint)a.Length && a[state];
    }

    private bool LavaWithin(int r)
    {
        var f = BlockPos.Of(Bot.Body.Pos);
        var reg = BlockRegistry.Instance;
        for (int dx = -r; dx <= r; dx++)
            for (int dy = -1; dy <= 1; dy++)
                for (int dz = -r; dz <= r; dz++)
                    if (reg.Fluid(Bot.Level.GetState(f.X + dx, f.Y + dy, f.Z + dz)) == FluidKind.Lava) return true;
        return false;
    }

    // ------------------------------------------------------------------ world border

    /// <summary>a shrinking border can pass over us (walls only stop us walking out): run back toward the middle.</summary>
    private bool EscapeBorder(ref PlayerInput input)
    {
        var border = Bot.Level.Border;
        var p = Bot.Body.Pos;
        if (!border.Active || border.DistanceToEdge(p.X, p.Z) > 0.2) return false;
        var (tx, tz) = border.ClampInto(p.X, p.Z, 4);
        Bot.Nav.Stop();
        Bot.Look.LookAtAngles(Mth.YawTo(tx - p.X, tz - p.Z), 0);
        input = input with { Forward = true, Sprint = true, Jump = Bot.Body.HorizontalCollision && Bot.Body.OnGround };
        return true;
    }
}
