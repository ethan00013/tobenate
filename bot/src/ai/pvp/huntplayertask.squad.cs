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
/// <summary>the hunt with the others: who is with the target, the squad's muster and strike, the ambush.</summary>
public sealed partial class HuntPlayerTask
{
    // ------------------------------------------------------------------ ambush

    private int _sneakTicks;
    private bool _sneakSaid;

    /// <summary>
    /// the ambush: a target standing about and facing away is crept up on crouched (off their locator bar, no name
    /// tag over cover, no sprint particles) and only rushed from a few blocks out. the moment they turn round, move
    /// off or hit anyone of ours it is over and we go in at full speed. at most fifteen seconds of it per approach.
    /// </summary>
    private bool Sneak(Brain brain, TrackedEntity target, double horiz, ref PlayerInput input)
    {
        var bot = brain.Bot;
        bool hitLately = bot.TickCount - bot.Status.LastDamagedTick < 100 || _pvp.Hits > 0 && bot.TickCount - _pvp.LastHitTick < 100;
        double speed = Math.Sqrt(target.Motion.X * target.Motion.X + target.Motion.Z * target.Motion.Z);
        if (horiz < 4.5 || horiz > 22 || hitLately || speed > 0.06 || _sneakTicks > 20 * 15 || !FacingAway(target, bot.Body.Pos))
        {
            if (horiz > 30) _sneakTicks = 0;   // (a fresh approach later may sneak again)
            if (_sneakTicks > 0 && horiz <= 22) _sneakTicks = 20 * 15 + 1;   // spotted / done: no more sneaking this approach
            _sneakSaid = false;
            return false;
        }
        _sneakTicks++;
        if (!_sneakSaid) { _sneakSaid = true; brain.Say($"sneaking up on {_player}", important: false); }
        Travel(bot, target.Position, 1.5, ref input);
        input = input with { Shift = true, Sprint = false };
        return true;
    }

    /// <summary>is this player looking away from <paramref name="from"/> (more than ~100 degrees off)?</summary>
    private static bool FacingAway(TrackedEntity p, Vec3 from)
    {
        double r = p.HeadYRot * Math.PI / 180;
        double lx = -Math.Sin(r), lz = Math.Cos(r);
        double dx = from.X - p.Position.X, dz = from.Z - p.Position.Z;
        double len = Math.Sqrt(dx * dx + dz * dz);
        if (len < 0.01) return false;
        return (lx * dx + lz * dz) / len < -0.17;
    }

    // ------------------------------------------------------------------ the others with them

    private int _mateId = -1;
    private long _mateUntil;

    /// <summary>
    /// another of our targets to fight instead of <see cref="Player"/> right now: one that hit us lately (and is close),
    /// else one of the target's group (<see cref="Coordinator.MatesOf"/>) right next to us when the target is not.
    /// stays on one for a couple of seconds so it does not flip between them. a mate that dies is noted for the fleet.
    /// </summary>
    private TrackedEntity? MateToFight(Brain brain, TrackedEntity? target)
    {
        if (AlsoFight == null) return null;
        var bot = brain.Bot;
        var me = bot.Body.Pos;
        if (_mateId >= 0)
        {
            var held = bot.Entities.Get(_mateId);
            if (held != null && held.Health is >= 0 and <= 0.01f)
            {
                string dead = bot.Entities.NameOf(held);
                Coordinator.NoteDeath(dead);
                if (_pvp.Hits > 0 && bot.TickCount - _pvp.LastHitTick < 20 * 8)
                {
                    bot.Memory.Count("kills_player");
                    brain.Say($"gg {dead} ({_pvp.Hits} hits)", important: Coordinator.FirstToSay("gg " + dead));
                    Util.Log.Combat($"KILL {dead} (with {_player}) after {_pvp.Hits} hits");
                }
                held = null;
            }
            if (held != null && bot.TickCount < _mateUntil && held.Position.DistanceToSqr(me) < 8 * 8) return held;
            _mateId = -1;
        }

        double toTarget = target?.Position.DistanceTo(me) ?? double.MaxValue;
        var mates = new HashSet<string>(Coordinator.MatesOf(_player), StringComparer.OrdinalIgnoreCase);
        TrackedEntity? best = null;
        double bestD = double.MaxValue;
        foreach (var e in bot.Entities.Within(me, 7, e => e.IsPlayer && e.Health is not (>= 0 and <= 0.01f)))
        {
            string name = bot.Entities.NameOf(e);
            if (name.Equals(_player, StringComparison.OrdinalIgnoreCase) || !AlsoFight(name)) continue;
            double d = e.Position.DistanceTo(me);
            bool hitMe = bot.Status.LastDamageSourceEntity == e.Id && bot.TickCount - bot.Status.LastDamagedTick < 40;
            // (one that hit us beats everything; a group mate only when clearly closer than the target)
            double score = hitMe ? d - 100 : mates.Contains(name) && d < 5 && d + 2 < toTarget ? d : double.MaxValue;
            if (score < bestD) { bestD = score; best = e; }
        }
        if (best == null) return null;
        if (_mateId != best.Id) brain.Say($"{bot.Entities.NameOf(best)} is with {_player}, hitting them too", important: false);
        _mateId = best.Id;
        _mateUntil = bot.TickCount + 50;
        return best;
    }

    // ------------------------------------------------------------------ the squad

    private bool _squadSaid, _goSaid;
    private long _rallyStart = -1;
    private double? _flankAng;

    private static string Dim(Core.Bot bot) => bot.Level.DimensionName.Replace("minecraft:", "");

    /// <summary>
    /// in it with the target right now: close, or trading hits (they hit us or we hit them in the last few seconds).
    /// a squad member in a fight calls the rest in.
    /// </summary>
    private bool Fighting(Brain brain, TrackedEntity target, double horiz)
    {
        var bot = brain.Bot;
        if (horiz <= 8) return true;
        if (bot.Status.LastDamageSourceEntity == target.Id && bot.TickCount - bot.Status.LastDamagedTick < 60) return true;
        return _pvp.Hits > 0 && bot.TickCount - _pvp.LastHitTick < 100;
    }

    /// <summary>
    /// with other bots on the same target: the muster (<see cref="Coordinator.Muster"/>). everyone gathers at a rally
    /// point out of the target's reach and they go in together once enough are there; a fight anywhere calls the rest
    /// in. going in, each comes at them from its own side. false = fight normally (alone, in it already, or the go is on
    /// and we are close).
    /// </summary>
    private bool Stage(Brain brain, TrackedEntity target, double horiz, ref PlayerInput input)
    {
        var bot = brain.Bot;
        string me = bot.Config.Username;
        if (Fighting(brain, target, horiz))
        {
            Coordinator.Beat(_player, me, Coordinator.SquadPhase.Fighting, bot.Body.Pos, Dim(bot));
            _rallyStart = -1;
            _flankAng = null;
            return false;
        }
        var orders = Coordinator.Muster(_player, me, target.Position, target.Health, target.HeadYRot);
        if (orders.Go)
        {
            Coordinator.Beat(_player, me, Coordinator.SquadPhase.Coming, bot.Body.Pos, Dim(bot));
            _rallyStart = -1;
            _squadSaid = false;
            if (orders.Why == "alone") return false;
            if (!_goSaid) { _goSaid = true; brain.Say($"going in on {_player}: {orders.Why}", important: false); }
            return Flank(brain, target, horiz, ref input);
        }
        _goSaid = false;
        _flankAng = null;
        // too weak even with everyone who could come: better kit, not a longer wait (the kit is sized for the squad
        // going in together, so nobody is sent for diamonds because it happens to be alone at the rally point)
        if (orders.Weak && bot.TickCount >= _nextWeak)
        {
            _nextWeak = bot.TickCount + 20 * 30;
            Util.Log.Combat($"hunt {_player}: {orders.Why}");
            if (PrepareFor(brain, target.Uuid, "we're too weak as we are")) return true;
        }

        // gathering: to the rally point, then wait there watching them
        var rally = orders.Rally;
        double toRally = Math.Sqrt(Mth.Square(rally.X - bot.Body.Pos.X) + Mth.Square(rally.Z - bot.Body.Pos.Z));
        if (_rallyStart < 0) _rallyStart = bot.TickCount;
        // (a rally point we cannot get to, up a cliff or in a lake: close enough after half a minute of trying)
        bool there = toRally < 5 || bot.TickCount - _rallyStart > 20 * 30 && horiz < Coordinator.RallyDistance + 14;
        Coordinator.Beat(_player, me, there ? Coordinator.SquadPhase.Ready : Coordinator.SquadPhase.Coming, bot.Body.Pos, Dim(bot));
        if (!_squadSaid)
        {
            _squadSaid = true;
            brain.Say($"squad on {_player}: gathering {Coordinator.RallyDistance:F0} blocks out ({orders.Ready} of {orders.Need} there)", important: false);
        }
        _pvp.Reset();
        brain.Combat.Clear();
        if (there && toRally < 5)
        {
            // waiting: crouched, which takes us off their locator bar (and hides the name tag behind cover)
            bot.Nav.Stop();
            bot.Look.LookAtPoint(target.EyePosition);
            input = input with { Shift = true, Sprint = false, Forward = false };
            return true;
        }
        Travel(bot, rally, 2, ref input);
        return true;
    }

    /// <summary>
    /// going in with the squad: each hunter heads for its own side of the target (by its place in the squad) until it
    /// is close, so they end up round the target instead of in a line in front of it. true while it is doing that.
    /// </summary>
    private bool Flank(Brain brain, TrackedEntity target, double horiz, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (horiz < 7 || horiz > 24) return false;
        var (slot, size) = Coordinator.SlotOf(_player, bot.Config.Username);
        if (size < 3) return false;
        // spread over about 120 degrees either side of the line we come in on: 0, +, -, ++, --, ...
        int k = (slot + 1) / 2 * (slot % 2 == 0 ? -1 : 1);
        double off = Math.Clamp(k * 0.55, -2.1, 2.1);
        if (Math.Abs(off) < 0.01) return false;
        // (the side is picked once: worked out afresh every tick from where we stand, it chased itself round them)
        _flankAng ??= Math.Atan2(bot.Body.Pos.Z - target.Position.Z, bot.Body.Pos.X - target.Position.X) + off;
        double ang = _flankAng.Value;
        var spot = target.Position.Add(Math.Cos(ang) * 3.5, 0, Math.Sin(ang) * 3.5);
        Travel(bot, spot, 1.5, ref input);
        return true;
    }


    /// <summary>a teammate saw them recently: head for where, pushed ahead the way they were going. false when nobody did.</summary>
    private bool FollowTeammate(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        string dim = bot.Level.DimensionName.Replace("minecraft:", "");
        var s = Coordinator.Latest(_player, dim, 8000);
        if (s == null) return false;
        double age = (Environment.TickCount64 - s.At) / 1000.0;
        var goal = s.Pos.Add(s.Motion.X * age * 20, 0, s.Motion.Z * age * 20);
        if (!_teammateSaid)
        {
            _teammateSaid = true;
            brain.Say($"a teammate has {_player} at {s.Pos.X:F0} {s.Pos.Z:F0}. going", important: false);
        }
        _lastKnown = goal;
        _searchTicks = 0;
        _waypoint = null;
        _announcedSearch = false;
        Travel(bot, goal, 3, ref input);
        return true;
    }
    private bool _teammateSaid;
}
