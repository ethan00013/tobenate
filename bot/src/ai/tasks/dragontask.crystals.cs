using Tobenate.Entities;
using Tobenate.Interact;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>the dragon fight: the end crystals (open ones shot on a clear arc from a spot that has one).</summary>
public sealed partial class DragonTask
{

    private bool GivenUp(Core.Bot bot, int id) => _givenUp.TryGetValue(id, out long until) && bot.TickCount < until;

    private void GiveUp(Core.Bot bot, int id, int ticks = CrystalRetryTicks)
    {
        _givenUp[id] = bot.TickCount + ticks;
        _spotTries.Remove(id);
        _scanTick = -1;
    }

    // the crystals within reach, split into open and caged: once a tick (Caged reads 125 blocks per crystal, and both
    // lists are asked for several times a tick)
    private long _scanTick = -1;
    private readonly List<TrackedEntity> _openCrystals = new(), _cagedCrystals = new();

    private void ScanCrystals(Core.Bot bot)
    {
        if (_scanTick == bot.TickCount) return;
        _scanTick = bot.TickCount;
        _openCrystals.Clear();
        _cagedCrystals.Clear();
        foreach (var e in bot.Entities.Within(bot.Body.Pos, 160, e => e.TypeName == "end_crystal" && !GivenUp(bot, e.Id)))
            (Caged(bot, e) ? _cagedCrystals : _openCrystals).Add(e);
    }

    private List<TrackedEntity> Crystals(Core.Bot bot)
    {
        ScanCrystals(bot);
        return _openCrystals;
    }

    /// <summary>logs crystals going down (and how many are left).</summary>
    private void NoteCrystals(Brain brain)
    {
        if (brain.Bot.TickCount % 10 != 0) return;   // (a log line: twice a second is plenty)
        _seenCrystals.Clear();
        foreach (var e in brain.Bot.Entities.Within(brain.Bot.Body.Pos, 200, e => e.TypeName == "end_crystal")) _seenCrystals.Add(e.Id);
        _knownCrystals.RemoveWhere(id =>
        {
            if (_seenCrystals.Contains(id)) return false;
            if (_shotsAt.TryGetValue(id, out int n)) Log.Combat($"crystal #{id} destroyed after {n} arrows ({_seenCrystals.Count} left)");
            _givenUp.Remove(id);
            return true;
        });
        _knownCrystals.UnionWith(_seenCrystals);
    }

    /// <summary>
    /// shoot the nearest crystal there is a clear arc to (flat, or a lob over its pillar's edge); when there is none
    /// from here, walk to a spot on the island that has one. false when no crystal can be worked on (all given up).
    /// </summary>
    private bool CrystalStep(Brain brain, Vec3 pos, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var eye = bot.Body.EyePosition;
        // with teammates on the island: each takes its own crystal (the ones another bot is shooting come last),
        // instead of ten arrows from ten bows at the nearest one
        string me = bot.Config.Username;
        var crystals = Crystals(bot).OrderBy(c => Manage.Coordinator.MobClaimedByOther(me, c.Id) ? 1 : 0)
            .ThenBy(c => c.Position.DistanceToSqr(pos)).ToList();
        if (_bow.Drawing && _shootingId >= 0 && crystals.Any(c => c.Id == _shootingId))
        {
            ContinueShot(brain, ref input);
            return true;
        }
        foreach (var c in crystals)
        {
            // an end crystal blows up with power 6: within 12 blocks that hurts, within 5 it kills
            if (c.Position.Add(0, 1, 0).DistanceToSqr(eye) < 13 * 13) continue;
            if (FirstClear(Ballistics.Solve(bot.Level, eye, c.Position.Add(0, 1, 0))) is not { } s || PastEnderman(bot, s)) continue;
            _doing = $"shooting the crystal at {c.Position.X:F0} {c.Position.Y:F0} {c.Position.Z:F0}" + (s.Pitch < -50 ? " (a lob)" : "");
            int id = c.Id;
            Manage.Coordinator.ClaimMob(me, id);
            Shoot(brain, id, () =>
            {
                var cc = bot.Entities.Get(id);
                return cc == null ? null : FirstClear(Ballistics.Solve(bot.Level, bot.Body.EyePosition, cc.Position.Add(0, 1, 0)));
            }, ref input);
            return true;
        }
        // none from here: go where one can be hit
        AbortShot(bot);
        var target = crystals.FirstOrDefault(c => _spotTries.GetValueOrDefault(c.Id) < 3);
        if (target == null)
        {
            foreach (var c in crystals) GiveUp(bot, c.Id);
            Log.Combat($"no spot to shoot the remaining crystals from: the dragon itself now (again in {CrystalRetryTicks / 20} s)");
            return false;
        }
        if (_spotFor != target.Id || _spot == null)
        {
            _spot = SpotFor(bot, target);
            _spotFor = target.Id;
            _spotTries[target.Id] = _spotTries.GetValueOrDefault(target.Id) + 1;
            if (_spot == null)
            {
                _spotTries[target.Id] = 99;
                Log.Combat($"no clear shot at crystal #{target.Id} from anywhere near: skipped");
                return true;
            }
            Log.Combat($"crystal #{target.Id} at {target.Position.X:F0} {target.Position.Y:F0} {target.Position.Z:F0}: shooting from {_spot}");
        }
        var sp = _spot.Value;
        if (BlockPos.Of(pos).Manhattan(sp) <= 1)
        {
            // there and still nothing clear (an inch off, or an enderman in the line): another spot next time
            _spot = null;
            return true;
        }
        _doing = $"going to a spot to shoot crystal #{target.Id} from";
        Run(new GoToTask(new GoalNear(sp.X, sp.Y, sp.Z, 0.5), "a shooting spot", new NavOptions { MaxNodes = 20000, MaxFall = 3 }, 20 * 40));
        return true;
    }

    /// <summary>
    /// a place on the island with a clear arc to the crystal: rings around its pillar, nearest to us first (close
    /// shots are steady; right below, the pillar's own top hides the crystal, which is what the trace finds out).
    /// </summary>
    private static BlockPos? SpotFor(Core.Bot bot, TrackedEntity crystal)
    {
        var at = crystal.Position.Add(0, 1, 0);
        var pos = bot.Body.Pos;
        BlockPos? best = null;
        double bestScore = double.MaxValue;
        foreach (int r in new[] { 10, 14, 18, 24, 30, 38 })
            for (int i = 0; i < 24; i++)
            {
                double a = i * Math.PI / 12;
                int x = Mth.Floor(crystal.Position.X + Math.Cos(a) * r), z = Mth.Floor(crystal.Position.Z + Math.Sin(a) * r);
                if (x * x + z * z < 7 * 7) continue;   // not on the fountain: it perches there
                // on the island as the rest of the fight counts it (a spot past that radius sent the bot "back to the
                // island" half way there, every time)
                if (x * x + z * z > Constants.EndIslandRadius * Constants.EndIslandRadius) continue;
                if (GroundAt(bot, x, z) is not { } y) continue;
                if (InBreath(bot, new Vec3(x + 0.5, y, z + 0.5), 2)) continue;
                var eye = new Vec3(x + 0.5, y + PlayerBody.StandingEyeHeight, z + 0.5);
                if (eye.DistanceToSqr(at) < 13 * 13) continue;
                if (FirstClear(Ballistics.Solve(bot.Level, eye, at)) is not { } shot) continue;
                // we will not stand on the exact centre: the arc has to be clear a little off it too (a window in a
                // cage is a small target)
                bool steady = true;
                foreach (var (ox, oz) in new[] { (0.25, 0.0), (-0.25, 0.0), (0.0, 0.25), (0.0, -0.25) })
                    if (FirstClear(Ballistics.Solve(bot.Level, eye.Add(ox, 0, oz), at)) == null) { steady = false; break; }
                if (!steady) continue;
                var feet = new BlockPos(x, y, z);
                double score = Math.Sqrt(feet.DistSqr(pos)) + r * 0.5 + (shot.Pitch < -50 ? 6 : 0);
                if (score < bestScore) { bestScore = score; best = feet; }
            }
        return best;
    }

    /// <summary>the feet level on solid end stone in this column (with ground around it: not at the void's edge), or null.</summary>
    private static int? GroundAt(Core.Bot bot, int x, int z)
    {
        var reg = BlockRegistry.Instance;
        int Top(int cx, int cz)
        {
            if (!bot.Level.HasChunk(cx, cz)) return -1;
            for (int y = 90; y > 30; y--)
            {
                int st = bot.Level.GetState(cx, y, cz);
                if (reg.Shape(st).Length == 0) continue;
                return Data.GameData.BlockName(st) == "end_stone" ? y : -1;
            }
            return -1;
        }
        int top = Top(x, z);
        if (top < 0) return null;
        if (reg.Shape(bot.Level.GetState(x, top + 1, z)).Length > 0 || reg.Shape(bot.Level.GetState(x, top + 2, z)).Length > 0) return null;
        foreach (var (dx, dz) in new[] { (2, 0), (-2, 0), (0, 2), (0, -2) })
        {
            int t = Top(x + dx, z + dz);
            if (t < 0 || Math.Abs(t - top) > 2) return null;
        }
        return top + 1;
    }

    /// <summary>
    /// in an iron bar cage (EndSpikeFeature: bars 2 out on every side from the pillar top up 3, and a roof) with no
    /// window in it: an arrow cannot get in.
    /// </summary>
    private static bool Caged(Core.Bot bot, TrackedEntity c)
    {
        var p = BlockPos.Of(c.Position);
        bool Bars(int x, int y, int z) => Data.GameData.BlockName(bot.Level.GetState(x, y, z)) == "iron_bars";
        bool any = false;
        for (int dx = -2; dx <= 2 && !any; dx++)
            for (int dz = -2; dz <= 2 && !any; dz++)
                for (int dy = -1; dy <= 3 && !any; dy++)
                    any = Bars(p.X + dx, p.Y + dy, p.Z + dz);
        if (!any) return false;
        // a window: both bars level with the crystal gone on one side
        foreach (var (sx, sz) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
            if (!Bars(p.X + 2 * sx, p.Y, p.Z + 2 * sz) && !Bars(p.X + 2 * sx, p.Y + 1, p.Z + 2 * sz)) return false;
        return true;
    }
}
