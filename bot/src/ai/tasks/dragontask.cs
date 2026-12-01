using Tobenate.Entities;
using Tobenate.Interact;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// kills the ender dragon.
/// <list type="number">
/// <item>get onto the main island, near the exit portal fountain at 0 0 (bridging from the obsidian platform)</item>
/// <item>the end crystals first (they heal the dragon whenever it flies near one): each is shot on an exact arrow arc
/// (<see cref="Ballistics"/>) traced against the blocks, so a shot that would clip its pillar's edge is never spent.
/// when no arc from here is clear, it walks to a spot on the island that has one (a flat shot, or a lob that drops
/// onto the crystal over the edge). caged crystals (iron bars) are left: an arrow cannot get in</item>
/// <item>the dragon perches on the fountain every so often (phases 5-7, "sitting"): its head hangs about a block
/// above the ground 6.5 blocks in front of it. arrows into the head (full damage) from 8-16 blocks, or with no bow walk
/// up and hit it (entity id + 1: the parts are not sent to clients, their ids follow the dragon's)</item>
/// <item>in flight it gets led arrows: where it will be after the arrow's flight time, from how it has really been
/// moving (<see cref="TrackedEntity.Motion"/>), solved again every tick of the draw</item>
/// <item>keep out of its breath (purple clouds, read with their real radius) and out of its way when it flies low</item>
/// </list>
/// done when the dragon is dead (the exit portal opens).
/// </summary>
public sealed class DragonTask : BotTask
{
    public override bool AllowsDetours => false;   // a fight: no wandering off for drops
    /// <summary>crystals given up on (no spot to shoot from, ten misses, a cage we could not climb to): id -> the tick
    /// they are tried again. never for good: the dragon heals from every crystal left standing, and what was out of
    /// reach from one side can be in reach once we stand somewhere else.</summary>
    private readonly Dictionary<int, long> _givenUp = new();
    private const int CrystalRetryTicks = 20 * 60, CageRetryTicks = 20 * 180;
    private readonly Dictionary<int, int> _shotsAt = new();
    private readonly Dictionary<int, int> _spotTries = new();
    private readonly HashSet<int> _knownCrystals = new(), _seenCrystals = new();
    private BlockPos? _spot;
    private int _spotFor = -1;
    private int _draw = -1, _cooldown, _legs, _shootingId = -1;
    private Func<ArrowShot?>? _aim;
    private Func<int, bool> _safeStep = _ => true;
    private string _doing = "";
    private long _dragonHurt;

    public override string Name => "fighting the ender dragon" + (_doing.Length > 0 ? ": " + _doing : "");
    public override bool Patient => true;   // circling dragons and perching take their time

    public const int SittingFlaming = 5, SittingScanning = 6, SittingAttacking = 7, Charging = 8, Dying = 9;

    /// <summary>
    /// out of a charge's line: run sideways (perpendicular to dragon -> us) to whichever side has ground. on the first
    /// few blocks of a cage tower, step off it (a 4 block drop beats a 40 block fling); higher up we stay (walled in
    /// soon, and stepping off would be the fall). false when there is nowhere to go.
    /// </summary>
    private bool ChargeDodge(Core.Bot bot, TrackedEntity dragon, ref PlayerInput input)
    {
        var pos = bot.Body.Pos;
        double dx = pos.X - dragon.Position.X, dz = pos.Z - dragon.Position.Z, d = Math.Sqrt(dx * dx + dz * dz);
        if (d < 0.5) return false;
        int ground = GroundLevel(bot, Mth.Floor(pos.X), Mth.Floor(pos.Z));
        double up = ground == int.MinValue ? 0 : pos.Y - (ground + 1);
        bool onTower = FeetOnTower(bot, pos) || up > 1.5;
        if (onTower && up > 4.5) return false;
        foreach (int side in new[] { 1, -1 })
            foreach (int r in new[] { 6, 4 })
            {
                double tx = pos.X + -dz / d * r * side, tz = pos.Z + dx / d * r * side;
                if (GroundAt(bot, Mth.Floor(tx), Mth.Floor(tz)) is not { } y || y > pos.Y + 1 || y < pos.Y - 5) continue;
                float yaw = Mth.YawTo(tx - pos.X, tz - pos.Z);
                bot.Nav.Stop();
                bot.Items.StopBlock();
                bot.Look.LookAtAngles(yaw, 10);
                bool facing = Math.Abs(Mth.WrapDegrees(yaw - bot.Body.YRot)) < 45;
                // off a low tower the step is a drop on purpose; on the island never over an edge
                bool go = facing && (onTower || _safeStep(1));
                input = input with { Forward = go, Sprint = go, Jump = go && bot.Body.HorizontalCollision && bot.Body.OnGround, Shift = false };
                return true;
            }
        return false;
    }

    private static bool Sitting(TrackedEntity d) => d.DragonPhase is SittingFlaming or SittingScanning or SittingAttacking;

    /// <summary>where the head is (EnderDragon.tickPart for the head; tilt ignored).</summary>
    private static Vec3 HeadOf(TrackedEntity d)
    {
        double a = d.YRot * Math.PI / 180.0;
        double yOff = Sitting(d) ? -1.0 : 0.0;
        return d.Position.Add(Math.Sin(a) * 6.5, yOff, -Math.Cos(a) * 6.5);
    }

    protected override void Start(Brain brain)
    {
        brain.TaskFights = e => e.TypeName is "ender_dragon" or "end_crystal";
        _safeStep = dir => brain.Combat.SafeStep(dir);
    }

    /// <summary>
    /// the dodges live in <see cref="Update"/>, which does not run while a walk (shooting spot, tower, fountain) does:
    /// breath, a fireball coming down near us or a charge from close by drops the walk so they get to act.
    /// (not while crossing to the island: update has nothing else to do out there.)
    /// </summary>
    protected override bool Interrupts(Brain brain, BotTask child)
    {
        var bot = brain.Bot;
        var pos = bot.Body.Pos;
        if (pos.X * pos.X + pos.Z * pos.Z > Constants.EndIslandRadius * Constants.EndIslandRadius) return false;
        if (InBreath(bot, pos, 1.2) || FireballImpact(bot) != null) return true;
        var dragon = bot.Entities.Nearest(pos, 24, e => e.TypeName == "ender_dragon");
        return dragon is { DragonPhase: Charging };
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        brain.TaskFights = null;
        brain.Bot.Items.StopUse();
    }

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (!bot.Level.DimensionName.EndsWith("the_end")) return TaskStatus.Done;   // left through the exit portal
        if (_cooldown > 0) _cooldown--;
        var pos = bot.Body.Pos;
        var dragon = bot.Entities.Nearest(pos, 400, e => e.TypeName == "ender_dragon");
        if (dragon == null && bot.Blocks.FindNearest(new[] { "end_portal" }, new Vec3(0, 64, 0), 12, 1, loadedOnly: true).Count > 0)
        {
            brain.Say("the ender dragon is dead! gg");
            bot.Memory.Count("dragon_killed");
            return TaskStatus.Done;
        }
        if (dragon is { DragonPhase: Dying }) { _doing = "watching it die"; return TaskStatus.Running; }
        NoteCrystals(brain);
        if (dragon != null && dragon.LastHurtTick != _dragonHurt)
        {
            if (_dragonHurt != 0) Log.Combat($"the dragon is hit ({dragon.Health:F0} hp left{(Sitting(dragon) ? ", perched" : "")})");
            _dragonHurt = dragon.LastHurtTick;
        }

        // 1. onto the island, close to the fountain
        double fromCenter = Math.Sqrt(pos.X * pos.X + pos.Z * pos.Z);
        if (fromCenter > Constants.EndIslandRadius)
        {
            if (++_legs > 20) return Fail("cannot get onto the main island");
            _doing = "crossing to the island";
            Run(new GoToTask(new GoalXZ(0, 0, 25), "the island", new NavOptions { MaxNodes = 40000, MaxFall = 3 }, 20 * 120));
            return TaskStatus.Running;
        }

        // keep out of dragon breath: the clouds grow (a fireball's from 3 to 7 blocks over 30 s), so their real radius
        if (InBreath(bot, pos, 1.2))
        {
            _doing = "out of the breath";
            AbortShot(bot);
            RunTo(bot, SafeSpot(bot, dragon), ref input);
            return TaskStatus.Running;
        }

        // a fireball coming down near us: out of the way (its cloud is 3 blocks across and grows to 7)
        if (FireballImpact(bot) is { } impact)
        {
            _doing = "dodging a fireball";
            AbortShot(bot);
            RunTo(bot, SafeSpot(bot, dragon, impact), ref input);
            return TaskStatus.Running;
        }

        // 2. perched and breathing fire in front of its head: keep away until that is over
        if (dragon != null && dragon.DragonPhase == SittingFlaming)
        {
            var head0 = HeadOf(dragon);
            double dh = Math.Sqrt(Mth.Square(head0.X - pos.X) + Mth.Square(head0.Z - pos.Z));
            if (dh < 10)
            {
                AbortShot(bot);
                _doing = "away from its breath";
                RunTo(bot, SafeSpot(bot, dragon), ref input);
                return TaskStatus.Running;
            }
        }

        // charging at us (phase 8): sidestep off its line early, it covers 9 blocks in well under a second
        if (dragon != null && dragon.DragonPhase == Charging && dragon.Position.DistanceToSqr(pos) < 40 * 40 && ChargeDodge(bot, dragon, ref input))
        {
            _doing = "sidestepping the dragon's charge";
            AbortShot(bot);
            return TaskStatus.Running;
        }

        // keep clear of it while it flies low or charges (a hit flings players off the island)
        if (dragon != null && !Sitting(dragon) && dragon.Position.DistanceToSqr(pos) < 9 * 9 && _draw < 0)
        {
            _doing = "dodging the dragon";
            RunTo(bot, SafeSpot(bot, dragon), ref input);
            return TaskStatus.Running;
        }

        bool bow = BowReady(bot);

        // coming down from a cage we opened
        if (_towerBase == int.MinValue && _cageFor >= 0 && FeetOnTower(bot, pos) && bot.Entities.Get(_cageFor) is { } oc && !Caged(bot, oc))
        {
            Log.Combat($"cage of crystal #{_cageFor} open: back down to shoot it from a distance");
            _towerBase = _towerGround == int.MinValue ? 62 : _towerGround;
        }
        if (Descend(bot, ref input)) return TaskStatus.Running;

        // 3. the crystals first: while one stands, the dragon heals from it whenever it flies by
        if (bow && Crystals(bot).Count > 0 && CrystalStep(brain, pos, ref input)) return TaskStatus.Running;

        // up beside a cage: finish the window first (never jump down to a perched dragon from there)
        bool high = _cageFor >= 0 && pos.Y > _tower.Y - 3;
        if (bow && high && CageStep(brain, pos, ref input)) return TaskStatus.Running;

        // 4. perched (looking about): arrows do nothing now (AbstractDragonSittingPhase.onHurt: 0 from arrows), so the
        // sword on its head, from the one spot its wings and head do not reach: two blocks in front of the head
        if (dragon != null && Sitting(dragon) && dragon.DragonPhase != SittingFlaming)
            return Melee(brain, dragon, ref input);

        // the caged crystals (with blocks to pillar up and the open ones done)
        if (bow && CageStep(brain, pos, ref input)) return TaskStatus.Running;

        // 5. in flight: led shots (its real motion over the arrow's flight time) when it is in range
        if (bow && dragon != null && dragon.Position.DistanceToSqr(pos) < 56 * 56)
        {
            if (_draw >= 0 && _shootingId == dragon.Id) { ContinueShot(brain, ref input); return TaskStatus.Running; }
            var lead = Ballistics.Lead(bot.Level, bot.Body.EyePosition, dragon.Position.Add(0, 1.5, 0), dragon.Motion);
            if (lead is { Ticks: <= 24 } l && !PastEnderman(bot, l))
            {
                _doing = $"shooting the dragon ({dragon.Health:F0} hp, leading {l.Ticks} ticks)";
                int did = dragon.Id;
                Shoot(brain, did, () =>
                {
                    var d = bot.Entities.Get(did);
                    if (d == null || Sitting(d)) return null;
                    var sh = Ballistics.Lead(bot.Level, bot.Body.EyePosition, d.Position.Add(0, 1.5, 0), d.Motion);
                    return sh is { Ticks: <= 28 } ok ? ok : null;
                }, ref input);
                return TaskStatus.Running;
            }
        }

        // 6. wait near the fountain for it to come down (not on it: the breath lands there)
        AbortShot(bot);
        _doing = dragon == null ? "looking for the dragon" : "waiting for it to come close";
        if (fromCenter > 16 || fromCenter < 7)
        {
            var (tx, tz) = fromCenter < 1 ? (11.0, 0.0) : (pos.X / fromCenter * 11, pos.Z / fromCenter * 11);
            Run(new GoToTask(new GoalXZ((int)tx, (int)tz, 2), "by the fountain", new NavOptions { MaxNodes = 8000, MaxFall = 2 }, 20 * 20));
            return TaskStatus.Running;
        }
        if (dragon != null && !PastEnderman(bot, dragon.Position)) bot.Look.LookAtPoint(dragon.Position);
        return TaskStatus.Running;
    }

    private static ArrowShot? FirstClear(List<ArrowShot> shots)
    {
        foreach (var s in shots)
            if (s.Clear) return s;
        return null;
    }

    // ------------------------------------------------------------------ crystals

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
        if (_draw >= 0 && _shootingId >= 0 && crystals.Any(c => c.Id == _shootingId))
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

    // ------------------------------------------------------------------ breath, dodging

    private static bool InBreath(Core.Bot bot, Vec3 p, double margin) =>
        bot.Entities.Within(p, 16, e => e.TypeName == "area_effect_cloud").Any(c =>
            Math.Sqrt(Mth.Square(c.Position.X - p.X) + Mth.Square(c.Position.Z - p.Z)) < c.Radius + margin
            && Math.Abs(c.Position.Y - p.Y) < 3);

    /// <summary>
    /// the nearest spot 3-10 blocks off that is out of every cloud, on solid ground and away from the dragon (and its
    /// perched head), or null.
    /// </summary>
    private Vec3? _safeSpot;
    private long _safeTick = -1;
    private bool _safeAvoid;

    /// <summary>
    /// <see cref="FindSafeSpot"/>, kept for a few ticks while it stays clear (it reads up to 64 ground columns and every
    /// cloud per candidate, and the dodges ask for it every tick).
    /// </summary>
    private Vec3? SafeSpot(Core.Bot bot, TrackedEntity? dragon, Vec3? avoid = null)
    {
        if (_safeTick >= 0 && bot.TickCount - _safeTick < 8 && _safeAvoid == (avoid != null) &&
            _safeSpot is { } s && !InBreath(bot, s, 2.5)) return s;
        _safeSpot = FindSafeSpot(bot, dragon, avoid);
        _safeTick = bot.TickCount;
        _safeAvoid = avoid != null;
        return _safeSpot;
    }

    private static Vec3? FindSafeSpot(Core.Bot bot, TrackedEntity? dragon, Vec3? avoid)
    {
        var pos = bot.Body.Pos;
        Vec3? best = null;
        double bestScore = double.MaxValue;
        foreach (int r in new[] { 3, 5, 7, 10 })
            for (int i = 0; i < 16; i++)
            {
                double a = i * Math.PI / 8;
                int x = Mth.Floor(pos.X + Math.Cos(a) * r), z = Mth.Floor(pos.Z + Math.Sin(a) * r);
                if (GroundAt(bot, x, z) is not { } y || Math.Abs(y - pos.Y) > 3) continue;
                var p = new Vec3(x + 0.5, y, z + 0.5);
                if (InBreath(bot, p, 2.5)) continue;
                double score = r;
                if (dragon != null)
                {
                    var threat = Sitting(dragon) ? HeadOf(dragon) : dragon.Position;
                    double dd = Math.Sqrt(Mth.Square(threat.X - p.X) + Mth.Square(threat.Z - p.Z));
                    if (dd < 12) score += (12 - dd) * 2;
                }
                if (x * x + z * z < 6 * 6) score += 8;   // the fountain: where it lands and breathes
                if (avoid is { } av)
                {
                    double da = Math.Sqrt(Mth.Square(av.X - p.X) + Mth.Square(av.Z - p.Z));
                    if (da < 8) score += (8 - da) * 4;
                }
                if (score < bestScore) { bestScore = score; best = p; }
            }
        return best;
    }

    /// <summary>
    /// where a dragon fireball flying at us will burst, when that is within 6 blocks of us (it flies straight, no
    /// gravity), or null.
    /// </summary>
    private static Vec3? FireballImpact(Core.Bot bot)
    {
        var me = bot.Body.Pos;
        foreach (var f in bot.Entities.Within(me, 48, e => e.TypeName == "dragon_fireball"))
        {
            var v = f.Motion.LengthSqr > 0.01 ? f.Motion : f.Velocity;
            if (v.LengthSqr < 0.01) continue;
            // the point of its line closest to us, and the ground under it (about our level)
            var rel = me.Add(0, 0.5, 0) - f.Position;
            double t = (rel.X * v.X + rel.Y * v.Y + rel.Z * v.Z) / v.LengthSqr;
            if (t < 0 || t > 60) continue;
            var close = f.Position + v.Scale(t);
            if (v.Y < -0.05 && close.Y > me.Y)
            {
                // still above us there: where it meets our level
                double tg = (me.Y - f.Position.Y) / v.Y;
                if (tg > 0) close = f.Position + v.Scale(tg);
            }
            double miss = Math.Sqrt(Mth.Square(close.X - me.X) + Mth.Square(close.Z - me.Z));
            if (miss < 6 && Math.Abs(close.Y - me.Y) < 4) return close;
        }
        return null;
    }

    /// <summary>sprints straight toward a spot (no time to plan a path), never over a drop.</summary>
    private void RunTo(Core.Bot bot, Vec3? spot, ref PlayerInput input)
    {
        if (spot is not { } s) return;
        var pos = bot.Body.Pos;
        float yaw = Mth.YawTo(s.X - pos.X, s.Z - pos.Z);
        bot.Look.LookAtAngles(yaw, 10);
        bool facing = Math.Abs(Mth.WrapDegrees(yaw - bot.Body.YRot)) < 45;
        bool go = facing && _safeStep(1);
        input = input with { Forward = go, Sprint = go, Jump = go && bot.Body.HorizontalCollision && bot.Body.OnGround, Shift = false };
    }

    /// <summary>
    /// the sword on the perched dragon's head. its wings throw (and while flying hurt) anything within 6 blocks ahead
    /// or behind its body and 10 to the sides (EnderDragon.knockBack on the inflated wing boxes), the head hurts what
    /// is within 1.5 of it, and the head is 6.5 in front of the body: so stand about 2 blocks straight in front of the
    /// head. while it looks about it turns to face the nearest player, so that spot comes round to us.
    /// </summary>
    private TaskStatus Melee(Brain brain, TrackedEntity dragon, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var pos = bot.Body.Pos;
        AbortShot(bot);
        var head = HeadOf(dragon).Add(0, 0.5, 0);
        double a = dragon.YRot * Math.PI / 180.0;
        double fx = Math.Sin(a), fz = -Math.Cos(a);   // the way it faces
        double rx = pos.X - dragon.Position.X, rz = pos.Z - dragon.Position.Z;
        double ahead = rx * fx + rz * fz, side = rx * -fz + rz * fx;
        var spot = new Vec3(head.X + fx * 2.2, pos.Y, head.Z + fz * 2.2);
        _doing = $"hitting its head ({dragon.Health:F0} hp)";
        bot.Hotbar.HoldWeapon();
        // never walk into its breath to get there
        if (InBreath(bot, spot, 0.5))
        {
            _doing = "waiting for the breath by its head to clear";
            if (InBreath(bot, pos, 2) || ahead < 7 && Math.Abs(side) < 11) RunTo(bot, SafeSpot(bot, dragon), ref input);
            else if (!PastEnderman(bot, head)) bot.Look.LookAtPoint(head);
            return TaskStatus.Running;
        }
        double toSpot = Math.Sqrt(Mth.Square(spot.X - pos.X) + Mth.Square(spot.Z - pos.Z));
        if (toSpot > 0.7)
        {
            // inside the wing zone (beside or behind it): out the front first, then in
            Vec3 go = ahead < 7.5 && Math.Abs(side) < 11
                ? new Vec3(dragon.Position.X + fx * 11 + -fz * side * 0.3, pos.Y, dragon.Position.Z + fz * 11 + fx * side * 0.3)
                : spot;
            float yaw = Mth.YawTo(go.X - pos.X, go.Z - pos.Z);
            bot.Look.LookAtAngles(yaw, 10);
            bool facing = Math.Abs(Mth.WrapDegrees(yaw - bot.Body.YRot)) < 40;
            bool go2 = facing && _safeStep(1);
            input = input with { Forward = go2, Sprint = go2 && toSpot > 2.5, Jump = go2 && bot.Body.HorizontalCollision && bot.Body.OnGround };
            return TaskStatus.Running;
        }
        bot.Look.LookAtPoint(head);
        double reach = head.DistanceTo(bot.Body.EyePosition);
        if (reach < 4.0 && bot.Items.AttackStrength >= 0.92f && bot.Look.RemainingDegrees < 20f)
        {
            // the head part's entity id is the dragon's + 1 (the body takes a quarter of the damage)
            bot.Inventory.FlushSelected();
            bot.Send(Net.Packets.PlayPackets.Attack(dragon.Id + 1));
            bot.Send(Net.Packets.PlayPackets.Punch());
            Log.Combat($"hit the dragon's head (dragon hp {dragon.Health:F0}, mine {bot.Status.Health:F0}, reach {reach:F1})");
            bot.Items.NoteExternalAttack();
        }
        return TaskStatus.Running;
    }

    // ------------------------------------------------------------------ the bow

    /// <summary>
    /// would aiming at this point look an enderman in the eyes (line of sight within ~4 degrees of its head)? that makes
    /// it angry, and the end is full of them.
    /// </summary>
    private static bool PastEnderman(Core.Bot bot, Vec3 target)
    {
        var eye = bot.Body.EyePosition;
        var dir = (target - eye).Normalize();
        foreach (var e in bot.Entities.Within(bot.Body.Pos, 64, x => x.TypeName == "enderman" && !x.Angry))
        {
            var to = e.Position.Add(0, 2.55, 0) - eye;
            double len = to.Length;
            if (len < 1) continue;
            double dot = (to.X * dir.X + to.Y * dir.Y + to.Z * dir.Z) / len;
            if (dot > 0.9975) return true;
        }
        return false;
    }

    private static bool PastEnderman(Core.Bot bot, ArrowShot s) =>
        PastEnderman(bot, bot.Body.EyePosition + Mth.DirectionFromAngles(s.Yaw, s.Pitch).Scale(40));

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

    // ------------------------------------------------------------------ caged crystals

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

    private static bool BowReady(Core.Bot bot) =>
        bot.Inventory.Inv.FindSlot(s => s.Is("bow") && s.DurabilityLeft > 1) >= 0 && bot.Inventory.Inv.Count("arrow") > 0;

    private void AbortShot(Core.Bot bot)
    {
        _shootingId = -1;
        if (_draw < 0) return;
        bot.Items.StopUse();
        _draw = -1;
        // a let-go draw is not started again right away: draw, let go, draw every tick looked like the bow and the
        // shield flickering, and never fired
        _cooldown = Math.Max(_cooldown, Constants.BowRedrawTicks);
    }

    /// <summary>
    /// draws and fires at a target, re-aiming every tick with <paramref name="aim"/> (the exact arc, led for a moving
    /// target). lets the draw go when the aim no longer has a clear shot.
    /// </summary>
    private void Shoot(Brain brain, int targetId, Func<ArrowShot?> aim, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (_draw >= 0 && _shootingId != targetId) AbortShot(bot);
        _shootingId = targetId;
        _aim = aim;
        if (_draw >= 0)
        {
            ContinueShot(brain, ref input);
            return;
        }
        input = input with { Forward = false, Sprint = false, Jump = false };
        // no clear arc now: no draw (it would be let go next tick); just keep the eyes on it
        if (aim() is not { } first) return;
        bot.Look.LookAtAngles(first.Yaw, first.Pitch);
        if (_cooldown > 0 || bot.Items.IsUsing) return;
        if (!bot.Hotbar.Hold(s => s.Is("bow") && s.DurabilityLeft > 1)) return;
        if (!bot.Inventory.Inv.MainHand.Is("bow")) return;
        bot.Items.StopBlock();
        bot.Items.StartUse(200);
        _draw = 0;
    }

    private void ContinueShot(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        input = input with { Forward = false, Sprint = false, Jump = false };
        if (_aim?.Invoke() is not { } s)
        {
            AbortShot(bot);
            return;
        }
        bot.Look.LookAtAngles(s.Yaw, s.Pitch);
        // a full draw is 20 ticks; let go once the look has settled on the arc
        if (++_draw >= 21 && bot.Look.RemainingDegrees < 0.6f || _draw > 50)
        {
            bot.Items.StopUse();
            _draw = -1;
            _cooldown = 4;
            int n = _shotsAt[_shootingId] = _shotsAt.GetValueOrDefault(_shootingId) + 1;
            double d = s.Aim.DistanceTo(bot.Body.EyePosition);
            Log.Combat($"arrow at #{_shootingId} {d:F0} blocks away, pitch {s.Pitch:F1}, {s.Ticks} ticks (shot {n})");
            // ten misses at a crystal: something about it is wrong (half hidden, out of range), the others first
            if (n >= 10 && bot.Entities.Get(_shootingId)?.TypeName == "end_crystal") { GiveUp(bot, _shootingId); _shotsAt[_shootingId] = 0; }
            _shootingId = -1;
        }
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (status == TaskStatus.Failed && child is GoToTask) _spot = null;   // that spot cannot be reached: another
        return TaskStatus.Running;
    }
}
