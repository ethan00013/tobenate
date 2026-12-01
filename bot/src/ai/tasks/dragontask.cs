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
public sealed partial class DragonTask : BotTask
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
    private int _cooldown, _legs, _shootingId = -1;
    private readonly BowDraw _bow = new();
    private Func<ArrowShot?>? _aim;
    private Func<int, bool> _safeStep = _ => true;
    private string _doing = "";
    private long _dragonHurt;

    public override string Name => "fighting the ender dragon" + (_doing.Length > 0 ? ": " + _doing : "");
    /// <summary>
    /// circling dragons and perching take their time; the walk over to the island does not (a crossing stuck on the
    /// way is one the watchdog may break up).
    /// </summary>
    public override bool Patient => !_crossing;
    private bool _crossing;

    public const int SittingFlaming = 5, SittingScanning = 6, SittingAttacking = 7, Charging = 8, Dying = 9;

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

    /// <summary>carried on after a stop: the dragon and the crystals are ours again (Stop gave them to the reflexes).</summary>
    protected override void Resume(Brain brain) => brain.TaskFights = e => e.TypeName is "ender_dragon" or "end_crystal";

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
        _bow.Release(brain.Bot);   // (stops the use too; a draw does not survive a stop)
        _shootingId = -1;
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
        _crossing = fromCenter > Constants.EndIslandRadius;
        if (_crossing)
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
        if (dragon != null && !Sitting(dragon) && dragon.Position.DistanceToSqr(pos) < 9 * 9 && !_bow.Drawing)
        {
            _doing = "dodging the dragon";
            RunTo(bot, SafeSpot(bot, dragon), ref input);
            return TaskStatus.Running;
        }

        bool bow = BowDraw.HasBow(bot);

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
            if (_bow.Drawing && _shootingId == dragon.Id) { ContinueShot(brain, ref input); return TaskStatus.Running; }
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

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (status == TaskStatus.Failed && child is GoToTask) _spot = null;   // that spot cannot be reached: another
        return TaskStatus.Running;
    }
}
