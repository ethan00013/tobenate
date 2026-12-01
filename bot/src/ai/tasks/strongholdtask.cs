using Tobenate.Data;
using Tobenate.Entities;
using Tobenate.Interact;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// finds the stronghold and goes through its end portal.
/// <list type="number">
/// <item>locate: throw an eye of ender. the server sends it flying 12 blocks straight toward the stronghold
/// (EyeOfEnder.signalTo), so its flight is an exact bearing. then walk that way: every chunk on the way is
/// scanned, so the portal room shows up by itself. another eye only every <see cref="Constants.EyeThrowSpacing"/>
/// blocks to check the bearing; two bearings from points far apart cross at the stronghold. an eye that flies less
/// than 12 blocks went down to it: it is right here. thrown eyes drop back as items 4 times in 5 and are picked up;
/// one in 5 breaks, so no eye the portal needs is ever thrown.</item>
/// <item>travel there in legs. every chunk the server sends is scanned, underground too, so the portal room's
/// end portal frames show up in the block index from up to a view distance away; no need to search the maze.</item>
/// <item>fill every empty frame with an eye (right click), standing outside the ring (the inside is a lava pit until
/// the portal opens).</item>
/// <item>walk into the portal.</item>
/// </list>
/// </summary>
public sealed class StrongholdTask : BotTask
{
    private enum Phase { Locate, Travel, Fill, Enter }

    private Phase _phase;
    private readonly List<(Vec3 From, Vec3 Dir)> _lines = new();
    private Vec3? _estimate;
    /// <summary>the estimate is only "somewhere along the bearing": walk to it, then throw again.</summary>
    private bool _alongBearing;
    private readonly HashSet<int> _seenEyes = new();
    private int _throws, _legs, _searchLegs, _fillTries, _enterTicks;

    // the eye in flight
    private long _thrownAt = -1;
    private TrackedEntity? _eye;
    private Vec3 _eyeLast;

    public override string Name => _phase switch
    {
        Phase.Locate => "finding the stronghold (throwing eyes of ender)",
        Phase.Travel => $"going to the stronghold at {_estimate?.X:F0} {_estimate?.Z:F0}",
        Phase.Fill => "filling the end portal",
        _ => "jumping into the end portal"
    };

    public static int Eyes(Brain b) => b.Bot.Inventory.Inv.Count("ender_eye");

    // ------------------------------------------------------------------ with the fleet
    // several bots on the end run: the first (the scout) throws the eyes and shares each estimate; the others follow it
    // and go straight to a real find. everyone puts its own eyes in the frames, waits for the rest when it runs out,
    // and they jump in together.

    private static string Srv(Core.Bot bot) => Manage.Coordinator.ServerOf(bot);
    private static bool InFleet(Core.Bot bot) => Manage.Coordinator.EndSlot(bot.Config.Username).Count > 1;
    private bool IsScout(Core.Bot bot) => _selfScout || Manage.Coordinator.EndSlot(bot.Config.Username).Slot == 0;
    /// <summary>eyes the scout keeps for the frames, worked out once (counting down as they are thrown would never stop).</summary>
    private int? _fleetKeep;
    private bool _selfScout, _saidFollow, _saidWaitEyes, _saidWaitAll, _goIn;
    private long _followSince = -1, _fillWaitSince = -1, _openSince = -1;

    /// <summary>standing by the end portal (for the fleet's count of who is there).</summary>
    public bool AtPortal(Core.Bot bot)
    {
        if (_phase < Phase.Fill) return false;
        var f = Frames(bot);
        return f.Count >= 12 && Center(f).DistSqr(bot.Body.Pos) < 14 * 14;
    }

    // ------------------------------------------------------------------ the portal room

    /// <summary>end portal frames near the first one found (one portal ring), or empty.</summary>
    public static List<BlockPos> Frames(Core.Bot bot)
    {
        var first = bot.Blocks.FindNearest(new[] { "end_portal_frame" }, bot.Body.Pos, 200, 1, loadedOnly: true);
        if (first.Count == 0) return first;
        return bot.Blocks.FindNearest(new[] { "end_portal_frame" }, first[0].Center, 7, 16, loadedOnly: true);
    }

    public static bool HasEye(Core.Bot bot, BlockPos f) => GameData.StateProp(bot.Level.GetState(f.X, f.Y, f.Z), "eye") == "true";

    /// <summary>eyes still missing from the portal we know about, or -1 when none is known.</summary>
    public static int EyesMissing(Core.Bot bot)
    {
        var frames = Frames(bot);
        if (frames.Count < 12) return -1;
        return frames.Count(f => !HasEye(bot, f));
    }

    /// <summary>centre of the ring (the middle of the 3x3 inside) at frame height.</summary>
    private static BlockPos Center(List<BlockPos> frames) =>
        new((int)Math.Round(frames.Average(f => f.X)), frames[0].Y, (int)Math.Round(frames.Average(f => f.Z)));

    private static IEnumerable<BlockPos> Inside(BlockPos c)
    {
        for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
                for (int dy = -1; dy <= 1; dy++) yield return c.Offset(dx, dy, dz);
    }

    // ------------------------------------------------------------------ tick

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (bot.Level.DimensionName.EndsWith("the_end")) return TaskStatus.Done;
        if (!bot.Level.DimensionName.EndsWith("overworld")) return Fail("strongholds are in the overworld");

        if (_thrownAt >= 0) return TrackEye(brain);

        var frames = Frames(bot);
        if (frames.Count >= 12 && _phase < Phase.Fill)
        {
            brain.Say($"found the end portal at {frames[0]}!");
            bot.Memory.SetWaypoint("end_portal", frames[0], bot.Status.GameTime);
            Manage.Coordinator.SharePlace(Srv(bot), "end_portal", "overworld", frames[0], bot.Config.Username);
            _phase = Phase.Fill;
        }

        switch (_phase)
        {
            case Phase.Locate: return Locate(brain);
            case Phase.Travel: return Travel(brain);
            case Phase.Fill: return Fill(brain, frames, ref input);
            default: return Enter(brain, frames, ref input);
        }
    }

    // ------------------------------------------------------------------ 1. locate

    private TaskStatus Locate(Brain brain)
    {
        var bot = brain.Bot;
        var wp = bot.Memory.GetWaypoint("end_portal");
        if (wp != null && wp.Dimension == "overworld" && _estimate == null)
        {
            _estimate = new Vec3(wp.X, wp.Y, wp.Z);   // found it before (came back with more eyes)
            _phase = Phase.Travel;
            return TaskStatus.Running;
        }
        var shared = Manage.Coordinator.PlaceOf(Srv(bot), "end_portal", "overworld");
        if (shared != null && _estimate == null)
        {
            brain.Say($"{shared.By} found the end portal at {shared.Pos.X} {shared.Pos.Z}. going");
            _estimate = new Vec3(shared.Pos.X, shared.Pos.Y, shared.Pos.Z);
            _alongBearing = false;
            _phase = Phase.Travel;
            return TaskStatus.Running;
        }
        if (InFleet(bot) && !IsScout(bot))
        {
            // the scout's estimate, once it is more than a bearing: straight there
            var guess = Manage.Coordinator.PlaceOf(Srv(bot), "stronghold", "overworld");
            if (guess != null && !guess.Guess && _estimate == null)
            {
                _estimate = new Vec3(guess.Pos.X, guess.Pos.Y, guess.Pos.Z);
                _alongBearing = false;
                _phase = Phase.Travel;
                return TaskStatus.Running;
            }
            if (_followSince < 0) _followSince = bot.TickCount;
            // the scout is taking too long (stuck, dying): find it ourselves with an eye or two
            if (bot.TickCount - _followSince > 20 * 60 * 5 && Eyes(brain) > 1)
            {
                _selfScout = true;
                _fleetKeep = Eyes(brain) - 1;
                brain.Say("the scout is taking long. throwing an eye myself");
            }
            else
            {
                var sc = Manage.Coordinator.EndScout();
                if (!_saidFollow && sc != null) { _saidFollow = true; brain.Say($"following {sc.Value.Name}, who is finding the stronghold", important: false); }
                if (sc is { } s && s.Dimension == "overworld" && s.Pos.DistanceTo(bot.Body.Pos) > 24)
                    Run(new GoToTask(new GoalNear(BlockPos.Of(s.Pos), 8), "the scout", new NavOptions { MaxNodes = 30000 }, 20 * 60));
                else Run(new WaitTask(40, "waiting for the scout to find the stronghold"));
                return TaskStatus.Running;
            }
        }
        if (InFleet(bot) && _fleetKeep == null) _fleetKeep = Math.Max(1, Eyes(brain) - Manage.Coordinator.ScoutEyes);
        // an eye breaks 1 time in 5: the portal's eyes are never thrown. with no spare left, go on along the last bearing
        if (Eyes(brain) <= EyesToKeep(bot))
        {
            if (_lines.Count == 0) return Fail("no spare eye of ender to find the stronghold with");
            var (from, dir) = _lines[^1];
            var p = bot.Body.Pos;
            double along = (p.X - from.X) * dir.X + (p.Z - from.Z) * dir.Z;
            _estimate = new Vec3(from.X + dir.X * (along + Constants.EyeThrowSpacing), 30, from.Z + dir.Z * (along + Constants.EyeThrowSpacing));
            _alongBearing = true;
            _phase = Phase.Travel;
            return TaskStatus.Running;
        }
        if (_throws >= Constants.MaxEyeThrows) return Fail("threw too many eyes without finding the stronghold");
        return Throw(brain);
    }

    /// <summary>eyes the portal still needs (12 when we have not seen it): never thrown.</summary>
    private int EyesToKeep(Core.Bot bot) => _fleetKeep ?? (EyesMissing(bot) is var m and >= 0 ? m : 12);

    private TaskStatus Throw(Brain brain)
    {
        var bot = brain.Bot;
        if (!bot.Hotbar.HoldItem("ender_eye")) return TaskStatus.Running;
        if (bot.Inventory.Inv.MainHand.Is("ender_eye") == false) return TaskStatus.Running;
        bot.Look.LookAtAngles(bot.Body.YRot, -20f);   // into the open air (aiming at a frame would insert it instead)
        if (bot.Look.RemainingDegrees > 5f) return TaskStatus.Running;
        bot.Nav.Stop();
        bot.Items.UseOnce();
        _thrownAt = bot.TickCount;
        _eye = null;
        _throws++;
        return TaskStatus.Running;
    }

    /// <summary>follows the thrown eye until it is gone; turns its flight into a bearing.</summary>
    private TaskStatus TrackEye(Brain brain)
    {
        var bot = brain.Bot;
        long age = bot.TickCount - _thrownAt;
        if (_eye == null)
        {
            _eye = bot.Entities.Nearest(bot.Body.EyePosition, 4, e => e.TypeName == "eye_of_ender" && e.SpawnTick >= _thrownAt - 1 && !_seenEyes.Contains(e.Id));
            if (_eye == null)
            {
                if (age > 30) { _thrownAt = -1; brain.Debug("the eye of ender did not fly (wrong dimension?)"); }
                return TaskStatus.Running;
            }
        }
        bool alive = bot.Entities.Get(_eye.Id) != null;
        if (alive) _eyeLast = _eye.Position;
        if (alive && age < 95) return TaskStatus.Running;

        _thrownAt = -1;
        _seenEyes.Add(_eye.Id);   // (the same eye was read as three throws, which looked like three parallel lines)
        var start = _eye.SpawnPosition;
        double dx = _eyeLast.X - start.X, dz = _eyeLast.Z - start.Z, h = Math.Sqrt(dx * dx + dz * dz);
        var landed = _eyeLast;
        brain.Debug($"eye flew from {start} to {landed} ({h:F1} blocks)");
        if (h < 1) { brain.Debug("the eye barely moved"); return TaskStatus.Running; }

        if (h < 11.5)
        {
            // it went to the stronghold itself: it is (nearly) under us
            _estimate = new Vec3(landed.X, Math.Min(landed.Y, start.Y - 2), landed.Z);
            _alongBearing = false;
            brain.Say($"the stronghold is right here, around {landed.X:F0} {landed.Z:F0}");
        }
        else
        {
            var dir = new Vec3(dx / h, 0, dz / h);
            _lines.Add((start, dir));
            double deg = Math.Atan2(-dir.X, dir.Z) * 180 / Math.PI;
            brain.Say($"the eye points {(int)((deg + 360) % 360)} degrees ({Compass(dir)})", important: _lines.Count == 1);
            // two bearings from far enough apart cross at the stronghold; otherwise walk on along this one and look
            Vec3? cross = null;
            if (_lines.Count >= 2 && _lines[^2].From.DistanceTo(start) >= Constants.EyeThrowSpacing / 2)
                cross = Intersect(_lines[^2], _lines[^1]);
            if (cross is { } e)
            {
                _estimate = e;
                _alongBearing = false;
                brain.Say($"the stronghold should be near {e.X:F0} {e.Z:F0}, {Math.Sqrt(Mth.Square(e.X - start.X) + Mth.Square(e.Z - start.Z)):F0} blocks away");
            }
            else
            {
                _estimate = new Vec3(start.X + dir.X * Constants.EyeThrowSpacing, 30, start.Z + dir.Z * Constants.EyeThrowSpacing);
                _alongBearing = true;
            }
        }
        if (_estimate != null)
        {
            _phase = Phase.Travel;
            var est = _estimate.Value;
            Manage.Coordinator.SharePlace(Srv(bot), "stronghold", "overworld", new BlockPos(Mth.Floor(est.X), Mth.Floor(est.Y), Mth.Floor(est.Z)), bot.Config.Username, guess: _alongBearing);
        }
        // pick the eye back up: 4 times in 5 it drops as an item from where it hovered (~8 blocks up) and falls to
        // the ground, so look around the ground below that point
        Run(new CollectDropsTask(new Vec3(landed.X, start.Y - 1, landed.Z), 14, e => e.Item.Is("ender_eye")) { WaitTicks = 60 });
        return TaskStatus.Running;
    }

    private static string Compass(Vec3 d)
    {
        string ns = d.Z < -0.38 ? "north" : d.Z > 0.38 ? "south" : "";
        string ew = d.X < -0.38 ? "west" : d.X > 0.38 ? "east" : "";
        return ns + ew;
    }

    /// <summary>where two bearings cross (in front of both), or null when they are too close to parallel.</summary>
    private static Vec3? Intersect((Vec3 From, Vec3 Dir) a, (Vec3 From, Vec3 Dir) b)
    {
        double cross = a.Dir.X * b.Dir.Z - a.Dir.Z * b.Dir.X;
        if (Math.Abs(cross) < 0.004) return null;   // < ~0.25 degrees apart
        double qx = b.From.X - a.From.X, qz = b.From.Z - a.From.Z;
        double t = (qx * b.Dir.Z - qz * b.Dir.X) / cross;
        double u = (qx * a.Dir.Z - qz * a.Dir.X) / cross;   // (how far along the second bearing)
        // in front of both throws: a crossing behind either eye's flight is a misread, not the stronghold
        if (t < 0 || u < 0 || t > 20000) return null;
        return new Vec3(a.From.X + a.Dir.X * t, 30, a.From.Z + a.Dir.Z * t);
    }

    // ------------------------------------------------------------------ 2. travel

    private TaskStatus Travel(Brain brain)
    {
        var bot = brain.Bot;
        var e = _estimate!.Value;
        var p = bot.Body.Pos;
        double dx = e.X - p.X, dz = e.Z - p.Z, d = Math.Sqrt(dx * dx + dz * dz);
        if (d > 40)
        {
            if (++_legs > 80) return Fail("could not get to the stronghold");
            // legs of ~80 blocks; a failed leg is retried a little to the side (lakes, cliffs)
            double step = Math.Min(80, d), side = (_legFailures % 3 - 1) * 24 * Math.Min(1, _legFailures);
            double lx = p.X + dx / d * step - dz / d * side, lz = p.Z + dz / d * step + dx / d * side;
            var (x, z) = bot.Level.Border.ClampInto(lx, lz, 8);
            if (_legs % 10 == 1) brain.Say($"stronghold: {d:F0} blocks to go", important: false);
            Run(new GoToTask(new GoalXZ((int)x, (int)z, 6), "the stronghold", new NavOptions { MaxNodes = 30000 }, 20 * 150));
            return TaskStatus.Running;
        }
        // the end of a stretch along the bearing: check it with another eye (or walk on when none is spare)
        if (_alongBearing)
        {
            _estimate = null;
            _phase = Phase.Locate;
            return TaskStatus.Running;
        }
        // here, but no portal frames in the loaded chunks: the room is further out, look around in a ring
        if (_searchLegs < 8)
        {
            double a = _searchLegs * Math.PI / 4;
            double r = _searchLegs < 4 ? 48 : 80;
            _searchLegs++;
            Run(new GoToTask(new GoalXZ(Mth.Floor(e.X + Math.Cos(a) * r), Mth.Floor(e.Z + Math.Sin(a) * r), 8), "around the stronghold",
                new NavOptions { MaxNodes = 20000 }, 20 * 90));
            return TaskStatus.Running;
        }
        // still nothing: go down where the eye pointed (the room becomes visible from inside the stronghold)
        if (_searchLegs == 8)
        {
            _searchLegs++;
            Run(new GoToTask(new GoalNear(Mth.Floor(e.X), Mth.Floor(e.Y), Mth.Floor(e.Z), 4), "down into the stronghold", new NavOptions { MaxNodes = 40000 }, 20 * 240));
            return TaskStatus.Running;
        }
        // last resort: throw again from here (a throw this close leads straight to it)
        if (Eyes(brain) > EyesToKeep(bot) && _throws < Constants.MaxEyeThrows)
        {
            _searchLegs = 0;
            _phase = Phase.Locate;
            return Throw(brain);
        }
        return Fail("the stronghold should be here but i cannot find the portal room");
    }

    private int _legFailures;

    // ------------------------------------------------------------------ 3. fill the frames

    private TaskStatus Fill(Brain brain, List<BlockPos> frames, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (frames.Count < 12) { _phase = Phase.Travel; return TaskStatus.Running; }   // chunk unloaded: get closer again
        var empty = frames.Where(f => !HasEye(bot, f)).ToList();
        var center = Center(frames);
        if (empty.Count == 0 || GameData.BlockName(bot.Level.GetState(center.X, center.Y, center.Z)) == "end_portal")
        {
            brain.Say("the end portal is open!");
            _phase = Phase.Enter;
            return TaskStatus.Running;
        }
        if (Eyes(brain) == 0)
        {
            if (!InFleet(bot)) return Fail($"need {empty.Count} more eyes of ender for the portal");
            // mine are in: the others bring the rest
            if (_fillWaitSince < 0) _fillWaitSince = bot.TickCount;
            if (bot.TickCount - _fillWaitSince > 20 * 60 * 6) return Fail($"the portal still needs {empty.Count} eyes and nobody brought them");
            if (!_saidWaitEyes) { _saidWaitEyes = true; brain.Say($"my eyes are in. the portal needs {empty.Count} more from the others"); }
            bot.Nav.Stop();
            return TaskStatus.Running;
        }
        if (++_fillTries > 400) return Fail("could not fill the portal frames");

        var eyePos = bot.Body.EyePosition;
        var target = empty.OrderBy(f => f.DistSqr(eyePos)).First();
        var aim = Face.Point(target, Face.Up);
        if (aim.DistanceTo(eyePos) > 4.2)
        {
            // stand outside the ring: the inside is a lava pit until the portal opens
            Run(new GoToTask(new GoalReach(target, 3.6), "the portal frame", new NavOptions { Avoid = Inside(center).ToList(), MaxNodes = 20000 }, 20 * 90));
            return TaskStatus.Running;
        }
        if (!bot.Hotbar.HoldItem("ender_eye")) return TaskStatus.Running;
        if (!bot.Inventory.Inv.MainHand.Is("ender_eye")) return TaskStatus.Running;
        input = input with { Forward = false, Sprint = false };
        bot.Placer.Use(target, Face.Up);
        return TaskStatus.Running;
    }

    // ------------------------------------------------------------------ 4. jump in

    private TaskStatus Enter(Brain brain, List<BlockPos> frames, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (frames.Count < 12) { _phase = Phase.Travel; return TaskStatus.Running; }
        var center = Center(frames);
        var body = bot.Body;
        double dx = center.X + 0.5 - body.Pos.X, dz = center.Z + 0.5 - body.Pos.Z;
        double d = Math.Sqrt(dx * dx + dz * dz);
        if (d > 4.5 || Math.Abs(body.Pos.Y - center.Y) > 3)
        {
            if (++_enterTicks > 20 * 120) return Fail("could not get to the open portal");
            Run(new GoToTask(new GoalNear(center, 4), "the end portal", new NavOptions { Avoid = Inside(center).ToList(), MaxNodes = 20000 }, 20 * 60));
            return TaskStatus.Running;
        }
        // with the fleet: wait by the portal until most of us are here (two minutes at most), then all in together.
        // one bot alone on the island is one bot against the dragon
        if (InFleet(bot) && !_goIn)
        {
            if (_openSince < 0) _openSince = bot.TickCount;
            var (at, of) = Manage.Coordinator.EndCount("portal");
            if (at >= Math.Ceiling(of * 0.7) || bot.TickCount - _openSince > 20 * 120)
            {
                _goIn = true;
                brain.Say($"{at} of {of} here. into the end together");
            }
            else
            {
                if (!_saidWaitAll) { _saidWaitAll = true; brain.Say($"the portal is open. waiting for the others ({at}/{of})", important: false); }
                bot.Nav.Stop();
                return TaskStatus.Running;
            }
        }
        // walk over the frame and drop into the portal
        if (++_enterTicks > 20 * 150) return Fail("could not jump into the end portal");
        float yaw = Mth.YawTo(dx, dz);
        bot.Look.LookAtAngles(yaw, 30f);
        bool facing = Math.Abs(Mth.WrapDegrees(yaw - body.YRot)) < 30f;
        input = input with { Forward = facing, Sprint = false, Jump = body.HorizontalCollision && body.OnGround };
        if (_enterTicks % 100 == 0) brain.Say("jumping into the end portal", important: false);
        return TaskStatus.Running;
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (status == TaskStatus.Failed && child is GoToTask && _phase == Phase.Travel) _legFailures++;
        else if (status == TaskStatus.Done && _phase == Phase.Travel) _legFailures = 0;
        return TaskStatus.Running;
    }
}
