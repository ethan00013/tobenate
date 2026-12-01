using Tobenate.Ai.Survival;
using Tobenate.Ai.Tasks;
using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;
using Tobenate.Entities;
using Tobenate.Manage;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Pvp;
/// <summary>finding them: the locator bar, the others' sightings, the search rings, the walk there.</summary>
public sealed partial class HuntPlayerTask
{
    // ------------------------------------------------------------------ the locator bar

    private readonly List<(double X, double Z, double Dx, double Dz)> _bearings = new();   // azimuth readings, for triangulation
    private long _bearingTick = -1;
    private Vec3? _fixPos;
    private long _fixTick;
    private Vec3 _fixVel;
    private bool _locatorSaid;

    /// <summary>
    /// heads for where the locator bar says the target is: exact block while it is within view distance, the middle of
    /// their chunk up to 332 blocks, and beyond that just a bearing, which two readings from different spots turn into
    /// a position. false when the bar does not show them (other dimension, spectator, a pumpkin on their head, locator
    /// bar off): then the caller searches blind.
    /// </summary>
    private bool FollowLocator(Brain brain, Guid uuid, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (!bot.Entities.Locators.TryGetValue(uuid, out var loc)) { _bearings.Clear(); _fixPos = null; return false; }
        var me = bot.Body.Pos;
        Vec3 goal;
        double radius = 3;
        switch (loc.Kind)
        {
            case LocatorKind.Block:
            {
                // their pace from two fixes, so we cut them off rather than trail them
                if (_fixPos is { } prev && loc.Tick > _fixTick && loc.Tick - _fixTick <= 40)
                    _fixVel = new Vec3((loc.Pos.X - prev.X) / (loc.Tick - _fixTick), 0, (loc.Pos.Z - prev.Z) / (loc.Tick - _fixTick));
                else if (_fixPos == null || loc.Tick - _fixTick > 40) _fixVel = Vec3.Zero;
                if (loc.Tick != _fixTick) { _fixPos = loc.Pos; _fixTick = loc.Tick; }
                double horiz = Math.Sqrt(Mth.Square(loc.Pos.X - me.X) + Mth.Square(loc.Pos.Z - me.Z));
                double lead = Math.Min(horiz / 0.3, 50);
                goal = loc.Pos.Add(_fixVel.X * lead, 0, _fixVel.Z * lead);
                break;
            }
            case LocatorKind.Chunk:
                goal = loc.Pos;
                radius = 10;
                _fixPos = null;
                break;
            default:
                goal = BearingGoal(loc, me);
                _fixPos = null;
                break;
        }

        if (!_locatorSaid)
        {
            _locatorSaid = true;
            string how = loc.Kind switch
            {
                LocatorKind.Block => $"at {loc.Pos.X:F0} {loc.Pos.Z:F0}",
                LocatorKind.Chunk => $"in chunk around {loc.Pos.X:F0} {loc.Pos.Z:F0}",
                _ => "somewhere far off, only a direction",
            };
            brain.Say($"{_player} is out of sight but the locator bar has them {how}. going", important: false);
        }
        _lastKnown = goal;
        _searchTicks = 0;
        _waypoint = null;
        _announcedSearch = false;
        Travel(bot, goal, radius, ref input);
        return true;
    }

    /// <summary>
    /// a bearing alone is a line: heads along it, and records readings every ~24 blocks of our own movement. two readings
    /// whose lines cross well (over ~11 degrees apart) meet at the target.
    /// </summary>
    private Vec3 BearingGoal(Locator loc, Vec3 me)
    {
        if (loc.Tick != _bearingTick)
        {
            _bearingTick = loc.Tick;
            bool far = _bearings.Count == 0 || Math.Sqrt(Mth.Square(me.X - _bearings[^1].X) + Mth.Square(me.Z - _bearings[^1].Z)) >= 24;
            if (far)
            {
                _bearings.Add((me.X, me.Z, loc.DirX, loc.DirZ));
                if (_bearings.Count > 6) _bearings.RemoveAt(0);
            }
            else _bearings[^1] = (_bearings[^1].X, _bearings[^1].Z, loc.DirX, loc.DirZ);   // same spot: just a fresher angle
        }

        var (x2, z2, d2x, d2z) = _bearings[^1];
        for (int i = 0; i < _bearings.Count - 1; i++)   // oldest first: the widest baseline
        {
            var (x1, z1, d1x, d1z) = _bearings[i];
            double det = d2x * d1z - d1x * d2z;
            if (Math.Abs(det) < 0.2) continue;
            double t2 = (d1x * (z2 - z1) - d1z * (x2 - x1)) / det;
            double t1 = ((x2 - x1) * -d2z + d2x * (z2 - z1)) / det;
            if (t1 <= 0 || t2 <= 0) continue;
            return new Vec3(x2 + d2x * t2, me.Y, z2 + d2z * t2);
        }
        // no fix yet: run along the line (it bends as we move if we are off it, and that gives the second reading)
        return new Vec3(me.X + loc.DirX * 150, me.Y, me.Z + loc.DirZ * 150);
    }

    // ------------------------------------------------------------------ getting there

    private TaskStatus Search(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (++_searchTicks > SearchLimit) return Fail($"couldn't find {_player}");

        if (!_announcedSearch)
        {
            _announcedSearch = true;
            brain.Say(_lastKnown != null
                ? $"{_player} is out of sight. heading to where i last knew them ({_lastKnown.Value.X:F0} {_lastKnown.Value.Z:F0})"
                : $"i don't know where {_player} is. searching (tell me coordinates: !hunt {_player} x y z)");
        }

        if (_waypoint == null)
        {
            // first go to the best known spot (pushed along the way they were walking, since they left view moving),
            // then search outward from there in rings of 8 spokes, the ones along their heading first
            if (_lastKnown != null && _ring == 0 && _spoke == 0)
            {
                var spot = _lastKnown.Value;
                if (_headingYaw is { } hy)
                {
                    double elapsed = _lostAt >= 0 ? bot.TickCount - _lostAt : 0;
                    double lead = 24 + Math.Min(elapsed * 0.1, 60);
                    spot = spot.Add(Math.Cos(hy) * lead, 0, Math.Sin(hy) * lead);
                }
                var (kx, kz) = bot.Level.Border.ClampInto(spot.X, spot.Z, 4);
                _waypoint = new Vec3(kx, _lastKnown.Value.Y, kz);
                _spoke = -1;
            }
            else
            {
                _spoke = Math.Max(_spoke, 0);
                var center = _lastKnown ?? bot.Body.Pos;
                int ring = _ring + 1;
                // several of us searching for the same player: each starts on its own spoke, so the squad fans out
                // over the area instead of walking the same circle in a line
                var (slot, size) = Coordinator.SlotOf(_player, bot.Config.Username);
                int spoke = (_spoke + (size > 1 ? slot * 8 / size : 0)) % 8;
                double ang = _headingYaw is { } hy
                    ? hy + SpokeOffsets[spoke]
                    : spoke * Math.PI / 4 + ring * 0.4;
                double r = 40.0 * ring;
                var (wx, wz) = bot.Level.Border.ClampInto(center.X + Math.Cos(ang) * r, center.Z + Math.Sin(ang) * r, 4);
                _waypoint = new Vec3(wx, center.Y, wz);
                if (++_spoke >= 8) { _spoke = 0; _ring++; }
                if (_ring >= 4)
                {
                    // nothing near the last known spot: sweep again from where we stand, in all directions, until the time limit
                    _ring = 0;
                    _spoke = 0;
                    _lastKnown = null;
                    _headingYaw = null;
                }
            }
            _waypointAge = 0;
        }

        var wp = _waypoint.Value;
        double dist = Math.Sqrt(Mth.Square(wp.X - bot.Body.Pos.X) + Mth.Square(wp.Z - bot.Body.Pos.Z));
        if (dist < 6 || ++_waypointAge > 20 * 45)
        {
            if (_spoke == -1) _spoke = 0;   // reached the last known spot: now spiral from it
            _waypoint = null;
            bot.Nav.Stop();
            return TaskStatus.Running;
        }
        Travel(bot, wp, 5, ref input);
        return TaskStatus.Running;
    }

    /// <summary>pathfinds toward a point (column goal: the height is a guess); runs straight at it when no path exists.</summary>
    private void Travel(Core.Bot bot, Vec3 to, double radius, ref PlayerInput input)
    {
        var (bx, bz) = bot.Level.Border.ClampInto(to.X, to.Z, 2);   // a spot past the world border is unreachable
        var goal = new GoalXZ(Mth.Floor(bx), Mth.Floor(bz), radius);
        // a search that found no way: walk straight for two seconds, then search again. the check comes before the next
        // search (after it, a failed search was restarted every tick and the walk never happened), the navigator is
        // stopped so the failure is only seen once, and the walk ends on its own or when the goal moves somewhere new
        if (_fallbackTicks == 0 && bot.Nav.Status == NavStatus.Failed)
        {
            _fallbackTicks = 40;
            _fallbackFor = (goal.X, goal.Z);
            bot.Nav.Stop();
        }
        if (_fallbackTicks > 0 && Math.Abs(_fallbackFor.X - goal.X) + Math.Abs(_fallbackFor.Z - goal.Z) > 6) _fallbackTicks = 0;
        if (_fallbackTicks > 0)
        {
            // no path (or none yet across unloaded land): walk straight, hop obstacles
            _fallbackTicks--;
            // steer round what is in the way instead of running into it and hopping
            var steer = bot.Nav.Steer.Pick(new Pathing.Steering.SteerGoal(new Vec3(bx, bot.Body.Pos.Y, bz), Constants.SteerChaseFov));
            float yaw = steer.Blocked ? Mth.YawTo(bx - bot.Body.Pos.X, bz - bot.Body.Pos.Z) : steer.Yaw;
            bot.Look.LookAtAngles(yaw, 0);
            input = input with
            {
                Forward = true, Sprint = bot.Status.Food > 6,
                Jump = bot.Body.OnGround && (bot.Body.HorizontalCollision || steer.StepUp)
            };
            return;
        }
        if (bot.Nav.Goal is not GoalXZ g || Math.Abs(g.X - goal.X) + Math.Abs(g.Z - goal.Z) > 6 || !bot.Nav.Active)
            bot.Nav.GoTo(goal, new NavOptions { MaxNodes = 20000 });
        bot.Nav.Tick(ref input);
    }
}
