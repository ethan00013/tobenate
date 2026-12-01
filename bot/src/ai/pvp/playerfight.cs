using Tobenate.Ai.Survival;
using Tobenate.Ai.Tasks;
using Tobenate.Data;
using Tobenate.Entities;
using Tobenate.Interact;
using Tobenate.Items;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Pvp;

/// <summary>
/// fighting a player like a decent pvper instead of a mob: shoots a bow (with lead and drop) while they are far,
/// closes in and trades hits with <see cref="Combat"/>, strafes sideways (never off a ledge or into lava), steps back
/// after each hit so their reply falls short, and pulls out of range to eat a golden apple / food when hurt.
/// </summary>
public sealed class PlayerFight
{
    private readonly Brain _brain;
    private readonly Random _rng = new();

    private Vec3 _lastPos, _vel;
    private bool _haveLast;
    private int _lastTargetId = -1;

    private int _strafeDir = 1, _strafeTicks;
    private int _lastAttackCount = -1;
    private int _stepBackTicks;

    private int _draw = -1, _bowCooldown;
    private int _eatTicks, _eatCooldown, _fleeTicks;
    private int _throwCooldown, _throwsLeft = ThrowBurst;
    private const int ThrowBurst = 6;

    public PlayerFight(Brain brain) => _brain = brain;

    /// <summary>
    /// a player worth finishing instead of running from: we know their health, and either we kill them in no more
    /// hits than they need for us, or they are <see cref="Constants.FinishHits"/> of our hits from dead.
    /// </summary>
    public static bool Finishable(Core.Bot bot, TrackedEntity them)
    {
        if (them.Health <= 0) return false;   // (health unknown)
        var me = FightModel.Of(bot.Inventory.Inv, bot.Status.Health);
        var they = FightModel.Of(them);
        int mine = FightModel.HitsToKill(me, they), theirs = FightModel.HitsToKill(they, me);
        return mine <= Constants.FinishHits || mine <= theirs;
    }

    /// <summary>the nearest of our fleet in sight within <paramref name="range"/> blocks, or null.</summary>
    public static TrackedEntity? NearestMate(Core.Bot bot, double range) =>
        bot.Entities.Nearest(bot.Body.Pos, range, e => e.IsPlayer && e.Id != bot.Entities.SelfId && Manage.Coordinator.IsMember(bot.Entities.NameOf(e)));

    /// <summary>a player not of our fleet within <paramref name="range"/> blocks.</summary>
    public static TrackedEntity? NearestEnemy(Core.Bot bot, double range) =>
        bot.Entities.Nearest(bot.Body.Pos, range, e => e.IsPlayer && e.Id != bot.Entities.SelfId && !Manage.Coordinator.IsMember(bot.Entities.NameOf(e)));

    private Core.Bot Bot => _brain.Bot;

    /// <summary>"drawing a bow", "eating", "strafing"... for status lines.</summary>
    public string State { get; private set; } = "";

    public int Hits { get; private set; }
    /// <summary>tick of our last swing that connected (used to tell our kills from deaths that were not ours).</summary>
    public long LastHitTick { get; private set; } = -100000;
    private int _logTicks;

    public void Reset()
    {
        // a draw or a bite of ours still going is let go: Reset used to forget it while the use went on (the gathering
        // squad resets every tick), a bow held drawn for 4 s with the shield unable to go up meanwhile
        if (_draw >= 0 || _eatTicks > 0) Bot.Items.StopUse();
        _haveLast = false;
        _lastAttackCount = -1;
        _draw = -1;
        _eatTicks = _fleeTicks = _stepBackTicks = 0;
        State = "";
    }

    public void Fight(TrackedEntity target, ref PlayerInput input)
    {
        var bot = Bot;
        State = "";
        if (_bowCooldown > 0) _bowCooldown--;
        if (_eatCooldown > 0) _eatCooldown--;

        // a different opponent (one of a group): its velocity starts afresh
        if (target.Id != _lastTargetId) { _haveLast = false; _lastTargetId = target.Id; }
        // target velocity per tick, smoothed (the server only gives us positions)
        if (_haveLast)
        {
            var d = target.Position - _lastPos;
            _vel = _vel.Scale(0.6) + d.Scale(0.4);
        }
        _lastPos = target.Position;
        _haveLast = true;

        double reach = bot.Items.ReachTo(target);
        float hp = bot.Status.Health;

        // count our swings (attacks sent since last tick; swapping weapons also drops attack strength, so not that)
        if (_lastAttackCount >= 0 && bot.Items.AttackCount > _lastAttackCount)
        {
            Hits++;
            LastHitTick = bot.TickCount;
            _stepBackTicks = 4;
            Log.Combat($"hit {bot.Entities.NameOf(target)} (#{Hits}) reach {reach:F1} my hp {hp:F0} their hp {(target.Health >= 0 ? target.Health.ToString("F0") : "?")}");
        }
        _lastAttackCount = bot.Items.AttackCount;
        if (++_logTicks >= 40)
        {
            _logTicks = 0;
            Log.Combat($"vs {bot.Entities.NameOf(target)}: reach {reach:F1} my hp {hp:F0} hits {Hits} {(State.Length > 0 ? State : "melee")} " +
                       $"gear me {Loadout.MyScore(bot.Inventory.Inv):F0} them {GearScore.Of(target):F0}");
        }

        TrackProgress(target, reach);
        if (Heal(target, reach, ref input)) return;
        if (Shoot(target, reach, ref input)) return;
        if (Throw(target, reach, ref input)) return;

        _brain.Combat.Engage(target, ref input);

        // footwork only on firm ground: never while the path is still climbing or crossing to them
        bool firm = _brain.Combat.FirmFooting();
        if (reach <= 4.5 && firm) Strafe(ref input, reach);
        if (_stepBackTicks > 0)
        {
            _stepBackTicks--;
            if (reach < 2.6 && firm && _brain.Combat.SafeStep(-1)) input = input with { Backward = true, Forward = false, Sprint = false };
        }
    }

    // ------------------------------------------------------------------ getting anywhere?

    private int _progressTarget = -1, _noCloserTicks;
    private double _closest = double.MaxValue;
    private Vec3 _closestTargetAt;

    /// <summary>
    /// no way to them: half a minute of trying has not got us any closer while they stayed put (walled in obsidian, across the void, up a tower out of blocks). what
    /// a player goes by; the stuck check took two minutes and then just walked us off and back.
    /// </summary>
    /// <remarks>
    /// not "three failed searches and ten seconds": a climb of thirty blocks to a platform runs every search out of
    /// nodes and some find nothing better than where we stand, and that gave up on a player the next run killed.
    /// </remarks>
    public bool NoWay => _noCloserTicks > Constants.UnreachableTicks;

    private void TrackProgress(TrackedEntity target, double reach)
    {
        var bot = Bot;
        bool hitting = Hits > 0 && bot.TickCount - LastHitTick < 20 * 10;
        if (target.Id != _progressTarget || hitting || reach < _closest - 1.5 || target.Position.DistanceTo(_closestTargetAt) > 6)
        {
            _progressTarget = target.Id;
            _closest = reach;
            _closestTargetAt = target.Position;
            _noCloserTicks = 0;
        }
        else if (State != "shooting" && _draw < 0) _noCloserTicks++;
    }

    // ------------------------------------------------------------------ healing

    public bool CanHeal => HealItem() != null;

    private ItemStack? HealItem()
    {
        var inv = Bot.Inventory.Inv;
        int slot = inv.FindSlot(s => s.Is("enchanted_golden_apple"));
        if (slot < 0) slot = inv.FindSlot(s => s.Is("golden_apple"));
        if (slot >= 0) return inv[slot];
        return _brain.Knowledge.BestFood(false);
    }

    /// <summary>
    /// out of their reach and not at full health or hunger: eat now (regeneration needs a full-ish hunger bar).
    /// true while eating. for a hunter keeping its distance between attacks (<see cref="Harass"/>).
    /// </summary>
    public bool TopUp(TrackedEntity target, ref PlayerInput input) => Heal(target, Bot.Items.ReachTo(target), ref input, topUp: true);

    /// <summary>when hurt: run until there is room, then eat. true when it took control this tick.</summary>
    private bool Heal(TrackedEntity target, double reach, ref PlayerInput input, bool topUp = false)
    {
        var bot = Bot;
        float hp = bot.Status.Health;

        if (_eatTicks > 0)
        {
            // eating: stop if they got on top of us, otherwise keep going
            if (reach < 3.2 || !bot.Items.IsUsing)
            {
                bot.Items.StopUse();
                _eatTicks = 0;
                _eatCooldown = 40;
                return false;
            }
            _eatTicks--;
            State = "eating";
            bot.Look.LookAtPoint(target.EyePosition);
            input = PlayerInput.None;
            if (_eatTicks == 0) _eatCooldown = 60;
            return true;
        }

        bool hurt = (hp <= 9 || topUp && reach >= 7 && hp < 20) && _eatCooldown == 0 && (bot.Status.Food < 20 || HealItem()?.Info?.Name.Contains("golden") == true);
        if (!hurt && _fleeTicks == 0) return false;
        var item = HealItem();
        if (item == null) { _fleeTicks = 0; return false; }

        // too close to get away (they sprint as fast as we do) and they are nearly done: no backing off, finish it
        if (reach < Constants.FleeHeadStart && _fleeTicks == 0 && Finishable(bot, target)) return false;
        if (reach < 7)
        {
            // make room: path away from them (never digging or placing)
            if (_fleeTicks == 0) _fleeTicks = 50;
            if (--_fleeTicks <= 0) { _eatCooldown = 80; return false; }   // could not get away: fight instead
            State = "backing off to heal";
            var from = target.Position;
            if (bot.Nav.Goal is not GoalAway || !bot.Nav.Active)
                bot.Nav.GoTo(new GoalAway(from.X, from.Y, from.Z, 14),
                    new NavOptions { MaxNodes = 4000, AllowBreak = !_brain.NoBuild, AllowPlace = !_brain.NoBuild, Strict = _brain.NoBuild, MaxFall = 3 });
            bot.Nav.Tick(ref input);
            if (!bot.Nav.Active) return false;
            return true;
        }

        _fleeTicks = 0;
        bot.Nav.Stop();
        if (!bot.Hotbar.Hold(s => s.ItemId == item.ItemId)) return true;
        if (bot.Inventory.Inv.MainHand.ItemId != item.ItemId) return true;
        int ticks = (int)Math.Ceiling(item.Info!.Food!.Seconds * 20) + 3;
        bot.Items.StartUse(ticks);
        _eatTicks = ticks;
        input = PlayerInput.None;
        State = "eating";
        return true;
    }

    // ------------------------------------------------------------------ bow

    private bool Shoot(TrackedEntity target, double reach, ref PlayerInput input)
    {
        var bot = Bot;
        var inv = bot.Inventory.Inv;
        bool canSee = Interact.Raycast.CanSee(bot.Level, bot.Body.EyePosition, target.EyePosition);

        if (_draw >= 0)
        {
            // drawing: keep aiming, let go at full draw (20 ticks) once the aim has settled
            _draw++;
            State = "shooting";
            Aim(target);
            bool abort = reach < (_brain.Combat.Unreachable ? 3 : 5) || !canSee || !inv.MainHand.Is("bow") || bot.Body.InWater;
            if (abort || _draw >= 24 && bot.Look.RemainingDegrees < 6f || _draw > 40)
            {
                bot.Items.StopUse();   // releases the arrow
                _draw = -1;
                _bowCooldown = 8;
                return false;
            }
            input = PlayerInput.None with { Left = _strafeDir > 0, Right = _strafeDir < 0 };
            StrafeTimer();
            return true;
        }

        // (closer than 9 only when there is no walking up to them: a bow is all that reaches a player up a tower)
        double nearest = _brain.Combat.Unreachable ? 3.5 : 9;
        if (_bowCooldown > 0 || reach < nearest || reach > 30 || !canSee || bot.Body.InWater) return false;
        if (inv.Count("arrow") + inv.Count("spectral_arrow") == 0) return false;
        if (inv.FindSlot(s => s.Is("bow") && s.DurabilityLeft > 1) < 0) return false;
        if (bot.Items.IsUsing) return false;
        if (!bot.Hotbar.Hold(s => s.Is("bow") && s.DurabilityLeft > 1)) return true;
        if (!inv.MainHand.Is("bow")) return true;
        bot.Nav.Stop();
        bot.Items.StartUse(80);
        _draw = 0;
        State = "shooting";
        return true;
    }

    /// <summary>aims at where the target will be when a full draw arrow (about 3 blocks per tick) arrives, plus drop.</summary>
    private void Aim(TrackedEntity target)
    {
        var eye = Bot.Body.EyePosition;
        var p = target.Position;
        double t = 0;
        for (int i = 0; i < 3; i++)
        {
            var guess = p.Add(_vel.X * t, 0, _vel.Z * t).Add(0, 0.9, 0);
            double dist = guess.DistanceTo(eye);
            t = dist / 2.8;
        }
        var aim = p.Add(_vel.X * t, 0.9 + 0.025 * t * t, _vel.Z * t);
        Bot.Look.LookAtPoint(aim);
    }

    // ------------------------------------------------------------------ snowballs

    /// <summary>
    /// a player up a pillar or on a ledge above us: snowballs (no damage, but knockback) to knock them off it. a
    /// burst of a few, then a pause. true while it took control this tick.
    /// </summary>
    private bool Throw(TrackedEntity target, double reach, ref PlayerInput input)
    {
        var bot = Bot;
        if (_throwCooldown > 0) { _throwCooldown--; return false; }
        double above = target.Position.Y - bot.Body.Pos.Y;
        if (reach < 4 || reach > 18 || above < 2 || bot.Body.InWater) return false;
        var inv = bot.Inventory.Inv;
        bool Is(Items.ItemStack s) => s.Info != null && Constants.KnockbackThrowables.Contains(s.Info.Name);
        if (inv.FindSlot(Is) < 0) return false;
        if (!Interact.Raycast.CanSee(bot.Level, bot.Body.EyePosition, target.EyePosition)) return false;
        if (!bot.Hotbar.Hold(Is) || !Is(inv.MainHand)) return true;
        // where they will be when it gets there, and how far it drops on the way
        double t = target.Position.DistanceTo(bot.Body.EyePosition) / Constants.ThrowSpeed;
        var aim = target.Position.Add(_vel.X * t, 1.0 + 0.5 * Constants.ThrowGravity * t * t, _vel.Z * t);
        bot.Look.LookAtPoint(aim);
        bot.Nav.Stop();
        input = PlayerInput.None;
        State = "throwing snowballs";
        if (bot.Look.RemainingDegrees > 4f) return true;
        bot.Items.UseOnce();
        if (--_throwsLeft <= 0) { _throwsLeft = ThrowBurst; _throwCooldown = 60; }
        else _throwCooldown = 4;
        return true;
    }

    // ------------------------------------------------------------------ strafing

    private void StrafeTimer()
    {
        if (--_strafeTicks > 0) return;
        _strafeTicks = _rng.Next(10, 30);
        _strafeDir = _rng.Next(2) == 0 ? -1 : 1;
    }

    private void Strafe(ref PlayerInput input, double reach)
    {
        StrafeTimer();
        // if the way we are circling is unsafe, go the other way (or stand still)
        if (!SafeSide(_strafeDir)) _strafeDir = -_strafeDir;
        if (!SafeSide(_strafeDir)) return;
        if (_draw >= 0 || reach > 4.5) return;
        input = input with { Left = _strafeDir > 0, Right = _strafeDir < 0 };
    }

    private static readonly double[] StrafeSteps = { 0.8, 1.6 };

    /// <summary>is the ground one and two blocks to that side solid and not lava (dir 1 = left, -1 = right).</summary>
    private bool SafeSide(int dir)
    {
        var body = Bot.Body;
        double yaw = body.YRot * Math.PI / 180.0;
        double sx = Math.Cos(yaw) * dir, sz = Math.Sin(yaw) * dir;
        foreach (double k in StrafeSteps)
        {
            int x = Mth.Floor(body.Pos.X + sx * k), z = Mth.Floor(body.Pos.Z + sz * k);
            int y = Mth.Floor(body.Pos.Y + 0.01);
            bool ground = false;
            for (int dy = 0; dy <= 1 && !ground; dy++)   // (a block down at most: see Combat.SafeStep)
            {
                int st = Bot.Level.GetState(x, y - 1 - dy, z);
                if (GameData.BlockName(st) is "lava") return false;
                ground = BlockRegistry.Instance.Shape(st).Length > 0;
            }
            if (!ground) return false;
            // something solid in the way at body height: no room to strafe
            if (BlockRegistry.Instance.Shape(Bot.Level.GetState(x, y, z)).Length > 0) return false;
        }
        return true;
    }
}
