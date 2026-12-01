using Tobenate.Ai.Tasks;
using Tobenate.Data;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Survival;

/// <summary>
/// the water bucket clutch: falling far enough to get hurt (knocked off a tower by the dragon, off a cliff by a
/// creeper, a missed jump), put water on the block we are about to land on, land in it (water cancels the fall), then
/// scoop it back up.
/// <list type="bullet">
/// <item>the bucket's raycast is done by the server from where it last had us, with our look, out to the block
/// interaction range (4.5 from the eyes): so the water goes down when the ground is within ~2.7 blocks of the feet,
/// and the look must already be on it: the head turns at a limited speed, so it starts turning as soon as the fall
/// starts</item>
/// <item>the highest block under any corner of the body is the one we hit first, so that is where the water goes</item>
/// <item>not in the nether (water boils away), not onto water, hay, slime, honey or powder snow (they break the fall
/// already), not into the void</item>
/// </list>
/// </summary>
public sealed class WaterClutch
{
    private readonly Brain _brain;
    private BlockPos? _placed;
    private long _placedTick;
    private bool _used;
    private bool _saidNoWater;

    public WaterClutch(Brain brain) => _brain = brain;

    private Core.Bot Bot => _brain.Bot;

    /// <summary>what it is doing, for the status line (empty when nothing).</summary>
    public string State { get; private set; } = "";

    public bool Tick(ref PlayerInput input)
    {
        State = "";
        var body = Bot.Body;
        if (_placed != null) return PickUp(ref input);
        if (body.OnGround || body.InWater || body.InLava) { _used = false; return false; }
        if (body.Velocity.Y > -0.3 || _used) return false;
        if (GameData.Dimension(Bot.Level.DimensionName)?.WaterEvaporates == true) return false;   // water boils away
        var inv = Bot.Inventory.Inv;
        if (!inv.Holdable("water_bucket"))
        {
            if (body.FallDistance > 6 && !_saidNoWater)
            {
                _saidNoWater = true;
                Log.Combat($"water bucket clutch: falling ({body.FallDistance:F0} so far) with no water bucket" +
                           (inv.Has("bucket") ? " (only an empty one)" : ""));
            }
            return false;
        }
        _saidNoWater = false;

        if (Landing() is not { } ground) return false;
        double drop = body.Pos.Y - (ground.Y + 1);
        // fall damage is what is fallen past 3 blocks: only worth it when it would hurt more than a heart
        if (body.FallDistance + drop < 5.5) return false;
        string landOn = GameData.BlockName(Bot.Level.GetState(ground.X, ground.Y, ground.Z));
        if (landOn is "water" or "hay_block" or "slime_block" or "honey_block" or "powder_snow" or "cobweb" or "bubble_column") return false;
        var into = ground.Above;
        if (!Interact.Placer.CanPlaceInto(Bot.Level.GetState(into.X, into.Y, into.Z))) return false;

        State = $"water bucket clutch ({body.FallDistance + drop:F0} block fall)";
        _brain.Bot.Nav.Stop();
        Bot.Items.StopBlock();
        input = input with { Forward = false, Backward = false, Left = false, Right = false, Sprint = false, Jump = false, Shift = false };
        // aim at the top face of the block we will land on
        var aim = new Vec3(ground.X + 0.5, ground.Y + 1.0, ground.Z + 0.5);
        Bot.Look.LookAtPoint(aim);
        if (!Bot.Hotbar.HoldItem("water_bucket") || !inv.MainHand.Is("water_bucket")) return true;
        // within reach for the server (from where it has us now, eyes 1.62 up, 4.5 reach, a little to spare)
        double eyeToFace = body.Pos.Y + PlayerBody.StandingEyeHeight - (ground.Y + 1.0);
        bool reach = eyeToFace <= 4.3;
        bool aimed = Bot.Look.RemainingDegrees < 12f && body.XRot > 60f;
        // last chance: the ground arrives next tick
        bool lastTick = drop <= -body.Velocity.Y * 1.1 + 0.3;
        if (reach && (aimed || lastTick))
        {
            Bot.Items.UseOnce();
            _placed = into;
            _placedTick = Bot.TickCount;
            _used = true;
            Log.Combat($"water bucket clutch: water on {ground} ({body.FallDistance + drop:F0} block fall, {drop:F1} to go, look {body.XRot:F0})");
        }
        return true;
    }

    /// <summary>
    /// in lava or on fire (not in the nether): water poured on the floor we stand on puts the fire out and turns the
    /// lava round us into stone. fire after a lava pool burns on for 15 s at a heart a second through any armor: a bot
    /// got out of the lava at 11 hp and burned to death on the shore. the water is scooped back up after (as a clutch).
    /// </summary>
    public bool Douse(ref PlayerInput input)
    {
        if (_placed != null) return false;
        if (GameData.Dimension(Bot.Level.DimensionName)?.WaterEvaporates == true) return false;
        var inv = Bot.Inventory.Inv;
        if (!inv.Holdable("water_bucket")) return false;
        var body = Bot.Body;
        var reg = BlockRegistry.Instance;
        int x = Mth.Floor(body.Pos.X), z = Mth.Floor(body.Pos.Z);
        // the floor: first solid block under us (through the lava we may be in)
        BlockPos? floor = null;
        for (int y = Mth.Floor(body.Pos.Y + 0.01); y > Mth.Floor(body.Pos.Y) - 3; y--)
            if (reg.Shape(Bot.Level.GetState(x, y, z)).Length > 0 && reg.Fluid(Bot.Level.GetState(x, y, z)) == FluidKind.None) { floor = new BlockPos(x, y, z); break; }
        if (floor is not { } f) return false;
        var into = f.Above;
        int st = Bot.Level.GetState(into.X, into.Y, into.Z);
        if (!(reg.Fluid(st) == FluidKind.Lava || Interact.Placer.CanPlaceInto(st))) return false;
        var aim = new Vec3(f.X + 0.5, f.Y + 1.0, f.Z + 0.5);
        if (aim.DistanceTo(body.EyePosition) > 4.3) return false;
        State = body.InLava ? "putting water in the lava" : "putting myself out";
        Bot.Nav.Stop();
        Bot.Items.StopBlock();
        input = input with { Forward = false, Backward = false, Left = false, Right = false, Sprint = false };
        Bot.Look.LookAtPoint(aim);
        if (!Bot.Hotbar.HoldItem("water_bucket")) return false;   // (cannot get it in hand: let the lava escape run)
        if (!inv.MainHand.Is("water_bucket") || Bot.Look.RemainingDegrees > 10f) return true;
        Bot.Items.UseOnce();
        _placed = into;
        _placedTick = Bot.TickCount;
        Log.Combat($"water bucket: doused {(body.InLava ? "the lava" : "the fire")} at {into}");
        return true;
    }

    /// <summary>the highest block under the body's four corners (what we land on first), or null (void / not loaded).</summary>
    private BlockPos? Landing()
    {
        var body = Bot.Body;
        var reg = BlockRegistry.Instance;
        BlockPos? best = null;
        int startY = Mth.Floor(body.Pos.Y);
        // knocked sideways (wings, explosions) we land somewhere else: follow the fall (gravity 0.08, drag 0.98 down
        // and 0.91 sideways a tick) down to the height of the ground under us now, and look there
        double px = body.Pos.X, pz = body.Pos.Z;
        if (body.Velocity.X * body.Velocity.X + body.Velocity.Z * body.Velocity.Z > 0.01)
        {
            int ground0 = GroundBelow(Mth.Floor(px), Mth.Floor(pz), startY);
            double y = body.Pos.Y, vx = body.Velocity.X, vy = body.Velocity.Y, vz = body.Velocity.Z;
            for (int t = 0; t < 40 && y > ground0 + 1; t++)
            {
                px += vx; y += vy; pz += vz;
                vx *= 0.91; vz *= 0.91; vy = (vy - 0.08) * 0.98;
                int g = GroundBelow(Mth.Floor(px), Mth.Floor(pz), startY);
                if (g > ground0) ground0 = g;   // a higher block on the way
            }
        }
        foreach (var (ox, oz) in new[] { (0.0, 0.0), (-0.29, -0.29), (0.29, -0.29), (-0.29, 0.29), (0.29, 0.29) })
        {
            int x = Mth.Floor(px + ox), z = Mth.Floor(pz + oz);
            if (!Bot.Level.HasChunk(x, z)) continue;
            for (int y = startY; y > Bot.Level.MinY && y > startY - 80; y--)
            {
                int st = Bot.Level.GetState(x, y, z);
                if (reg.Shape(st).Length == 0 && reg.Fluid(st) == FluidKind.None) continue;
                if (best == null || y > best.Value.Y) best = new BlockPos(x, y, z);
                break;
            }
        }
        return best;
    }

    private int GroundBelow(int x, int z, int fromY)
    {
        var reg = BlockRegistry.Instance;
        if (!Bot.Level.HasChunk(x, z)) return int.MinValue;
        for (int y = fromY; y > Bot.Level.MinY && y > fromY - 80; y--)
        {
            int st = Bot.Level.GetState(x, y, z);
            if (reg.Shape(st).Length > 0 || reg.Fluid(st) != FluidKind.None) return y;
        }
        return int.MinValue;
    }

    /// <summary>after landing in it: the water back into the bucket.</summary>
    private bool PickUp(ref PlayerInput input)
    {
        var body = Bot.Body;
        var cell = _placed!.Value;
        int st = Bot.Level.GetState(cell.X, cell.Y, cell.Z);
        bool source = Fluids.IsSource(st, FluidKind.Water);
        long age = Bot.TickCount - _placedTick;
        // (the empty bucket shows up only when the server's slot update arrives: give it a second before deciding
        // there is none. deciding on tick 1 dropped every pickup whose update was late)
        bool noBucket = !Bot.Inventory.Inv.Has("bucket") && !Bot.Inventory.Inv.MainHand.Is("bucket");
        if (age > 100 || age > 20 && !source || age > 20 && noBucket)
        {
            Log.Combat("water bucket clutch: not picking the water back up: " +
                       (age > 100 ? "took too long" : !source ? "the water is not there" : "no empty bucket"));
            _placed = null;
            return false;
        }
        if (noBucket) return false;
        if (!body.OnGround && !body.InWater) return false;   // still on the way down
        if (!source) return false;                            // the server has not shown it yet
        State = "picking the clutch water back up";
        input = input with { Forward = false, Backward = false, Left = false, Right = false, Sprint = false, Jump = false };
        if (!Bot.Hotbar.HoldItem("bucket") || !Bot.Inventory.Inv.MainHand.Is("bucket")) return true;
        Bot.Look.LookAtPoint(Fluids.AimPoint(cell));
        // landed off to one side (knocked sideways): step back next to it, within reach
        var eye = body.EyePosition;
        var aimAt = Fluids.AimPoint(cell);
        double reachD = aimAt.DistanceTo(eye);
        if (reachD > 4.0)
        {
            float yaw = Mth.YawTo(aimAt.X - body.Pos.X, aimAt.Z - body.Pos.Z);
            Bot.Look.LookAtAngles(yaw, 30f);
            input = input with { Forward = Math.Abs(Mth.WrapDegrees(yaw - body.YRot)) < 40f };
            return true;
        }
        if (Bot.Look.RemainingDegrees > 6f) return true;
        Bot.Items.UseOnce();
        Log.Combat($"water bucket clutch: picked the water back up ({age} ticks after placing)");
        _placed = null;
        return true;
    }
}
