using Tobenate.Entities;
using Tobenate.Interact;
using Tobenate.Physics;
using Tobenate.Util;

namespace Tobenate.Ai.Survival;

/// <summary>
/// using a shield like a player who is good with one. the facts it works from (26.3 BlocksAttacks / LivingEntity):
/// <list type="bullet">
/// <item>it blocks 100% of a hit whose source is within 90 degrees of where the head faces, horizontally only: the
/// yaw has to point roughly at the attacker, the pitch does not matter</item>
/// <item>it only works 5 ticks (0.25 s) after it goes up, so it is raised a little before the hit, not on it</item>
/// <item>you cannot swing with it up and you walk at a fifth of the speed: it goes up only while something is
/// actually about to hit, and comes down for our own hit the moment the sword is recharged</item>
/// <item>an axe hit disables it for a few seconds (the server sends a cooldown): no point trying then</item>
/// <item>piercing arrows and a few damage types go through it anyway</item>
/// </list>
/// two layers: <see cref="Reflex"/> runs every tick before anything else and blocks what flies at us (arrows,
/// fireballs, tridents), what is about to shoot (a skeleton or player drawing a bow, a charged blaze, a charging
/// ghast) and a creeper about to go off next to us. <see cref="MeleeGuard"/> is the sword and board rhythm in a
/// fight: shield up while our sword recharges, down to hit, up again.
/// </summary>
public sealed class Shield
{
    private readonly Brain _brain;
    private int _holdTicks;
    private Vec3 _fromPoint;

    public Shield(Brain brain) => _brain = brain;

    private Core.Bot Bot => _brain.Bot;

    /// <summary>what we are blocking, for status lines.</summary>
    public string Reason { get; private set; } = "";

    // ------------------------------------------------------------------ what is coming

    /// <summary>ticks until the next projectile flying at us arrives (null: none).</summary>
    public double? IncomingTicks => Incoming()?.Ticks;

    /// <summary>a projectile flying at us: (where it is, ticks until it arrives), or null.</summary>
    private (Vec3 From, double Ticks)? Incoming()
    {
        // (once a tick: the reflex asks twice, and every ask goes over everything within 32 blocks)
        if (_incomingTick == Bot.TickCount) return _incoming;
        _incomingTick = Bot.TickCount;
        return _incoming = FindIncoming();
    }

    private long _incomingTick = -1;
    private (Vec3 From, double Ticks)? _incoming;

    private (Vec3 From, double Ticks)? FindIncoming()
    {
        var body = Bot.Body;
        var me = body.Pos.Add(0, 0.9, 0);
        (Vec3, double)? best = null;
        foreach (var p in Bot.Entities.Within(body.Pos, 32, e => e.IsProjectile))
        {
            // our own arrows (they appear at our eyes), and the dragon's fireballs: blocking one does nothing, its
            // breath cloud lands all the same (the dragon fight dodges them instead)
            if (p.TypeName == "dragon_fireball") continue;
            if (p.SpawnPosition.DistanceToSqr(Bot.Body.EyePosition) < 2.5 * 2.5 && Bot.TickCount - p.SpawnTick < 40) continue;
            var v = p.Velocity;
            double v2 = v.LengthSqr;
            if (v2 < 0.04) continue;   // stuck in the ground / spent
            var rel = me - p.Position;
            double t = (rel.X * v.X + rel.Y * v.Y + rel.Z * v.Z) / v2;   // ticks to the closest approach
            if (t < -1 || t > 25) continue;
            var miss = p.Position + v.Scale(Math.Max(0, t)) - me;
            if (miss.Length > 1.6) continue;
            if (best == null || t < best.Value.Item2) best = (p.Position, t);
        }
        return best;
    }

    private static bool Ranged(TrackedEntity e) => Data.Mobs.DrawsBow(e.TypeName);

    /// <summary>something about to shoot at us from where it can see us, or null.</summary>
    private TrackedEntity? Aiming()
    {
        var body = Bot.Body;
        var eye = body.EyePosition;
        TrackedEntity? best = null;
        double bestD = double.MaxValue;
        foreach (var e in Bot.Entities.Within(body.Pos, 32))
        {
            if (e.IsDead()) continue;
            bool aiming =
                // (a charged blaze or ghast is not here: it glows for 3 s first, and with a few of them about one always
                // is, so the shield would never come down. their fireballs are blocked when they actually fly at us)
                // (not the dragon charging: a shield does nothing about its wings' knockback, and standing still to block
                // is what got us flung off the island. the dragon task sidesteps the charge instead)
                Ranged(e) && e.UsingItem ||
                e.IsPlayer && e.UsingItem && e.Equipment.TryGetValue(GearScore.MainHand, out var held)
                    && (held.Is("bow") || held.Is("crossbow") || held.Is("trident"));
            if (!aiming || !e.IsPlayer && _brain.Survival.WillCharge(e)) continue;
            double d = e.Position.DistanceToSqr(body.Pos);
            double range = e.TypeName == "ender_dragon" ? 60 : 28;
            if (d > range * range || d >= bestD) continue;
            if (!Raycast.CanSee(Bot.Level, eye, e.EyePosition)) continue;
            bestD = d;
            best = e;
        }
        return best;
    }

    /// <summary>a creeper about to go off right next to us (too close to outrun: a shield blocks the blast).</summary>
    private TrackedEntity? Blast() =>
        Bot.Entities.Nearest(Bot.Body.Pos, 3.2, e => Data.Mobs.Explodes(e.TypeName) && (e.CreeperSwell > 0 || e.CreeperIgnited));

    // ------------------------------------------------------------------ the reflex

    /// <summary>
    /// every tick, before tasks and fights: raise the shield toward an incoming shot, a shooter drawing on us, or a
    /// fusing creeper on top of us. true while it holds the shield up (the bot stands still: a fifth of the walking
    /// speed is no use, and a moving target is harder to cover).
    /// </summary>
    public bool Reflex(ref PlayerInput input)
    {
        var items = Bot.Items;
        // drawing the bow and something about to hit: let the arrow go (or the draw) and block
        if (items.IsUsing && items.CanBlockWhenFree && Incoming() is { Ticks: < 9 } soon)
        {
            items.StopUse();
            Log.Combat($"letting go of the bow: a shot is coming ({soon.Ticks:F0} ticks)");
        }
        if (!items.CanBlock || items.IsUsing)
        {
            Reason = "";
            if (!items.CanBlock) _holdTicks = 0;
            return false;
        }

        // standing in a lingering cloud (dragon breath): magic goes through a shield, and the reflex would hold us in it
        if (InCloud())
        {
            if (Reason.Length > 0 && items.IsBlocking) items.StopBlock();
            Reason = "";
            _holdTicks = 0;
            return false;
        }

        Vec3? face = null;
        string why = "";
        if (Blast() is { } c) { face = c.Position; why = "a creeper blast"; }
        else if (Incoming() is { } shot) { face = shot.From; why = $"an incoming shot ({shot.Ticks:F0} ticks)"; }
        else if (Bot.TickCount >= _aimBanUntil && Aiming() is { } a && !MeleeNear())
        {
            face = a.Position;
            why = $"a {Bot.Entities.NameOf(a)} aiming at me";
            // a room with skeletons in it always has one drawing: the shield would stay up for good. five seconds of it,
            // then a second off to fight / move (this bot stood blocking for two and a half minutes while zombies and
            // spiders in reach took it from 20 hp to dead)
            if (++_aimHold > 100) { _aimBanUntil = Bot.TickCount + 20; _aimHold = 0; face = null; why = ""; }
        }
        else if (Bot.TickCount >= _aimBanUntil) _aimHold = 0;

        if (face is { } f)
        {
            if (_holdTicks <= 0) Log.Combat($"shield up: {why}");
            _fromPoint = f;
            _holdTicks = 8;   // a little past the threat: the shot may still be in the air
            Reason = why;
        }
        else if (_holdTicks > 0) _holdTicks--;

        if (_holdTicks <= 0)
        {
            if (Reason.Length > 0 && items.IsBlocking) items.StopBlock();
            Reason = "";
            return false;
        }
        Raise(_fromPoint, ref input);
        return true;
    }

    private int _aimHold;
    private long _aimBanUntil;

    /// <summary>a melee monster close enough to hit us: the sword and board fight has to run, not a standing block.</summary>
    private bool MeleeNear() =>
        Bot.Entities.Within(Bot.Body.Pos, 3.6, e => e.IsMonster && !e.IsProjectile && !Data.Mobs.DrawsBow(e.TypeName)
                                                      && !Data.Mobs.Explodes(e.TypeName) && Bot.Items.ReachTo(e) < 3.3).Any();

    private bool InCloud()
    {
        var pos = Bot.Body.Pos;
        return Bot.Entities.Within(pos, 12, e => e.TypeName == "area_effect_cloud").Any(c =>
            Math.Sqrt(Mth.Square(c.Position.X - pos.X) + Mth.Square(c.Position.Z - pos.Z)) < c.Radius + 1.5
            && Math.Abs(c.Position.Y - pos.Y) < 3);
    }

    private void Raise(Vec3 toward, ref PlayerInput input)
    {
        var body = Bot.Body;
        // the blocking arc is horizontal: turn the yaw to it, keep the pitch level
        float yaw = Mth.YawTo(toward.X - body.Pos.X, toward.Z - body.Pos.Z);
        Bot.Look.LookAtAngles(yaw, 0);
        Bot.Items.StartBlock();
        // stand still (blocking walks at a fifth of the speed anyway). no crouch: in java a shield needs none, and
        // crouching does nothing about knockback
        input = input with { Forward = false, Backward = false, Left = false, Right = false, Sprint = false, Jump = false, Shift = false };
    }

    // ------------------------------------------------------------------ the melee rhythm

    /// <summary>
    /// in a melee fight: while our attack is recharging and the opponent can reach us, keep the shield up facing it;
    /// the moment the sword is ready (or the shield is disabled) it comes down so the caller can swing. true while
    /// guarding (the caller must not move or swing this tick).
    /// </summary>
    public bool MeleeGuard(TrackedEntity target, ref PlayerInput input)
    {
        var items = Bot.Items;
        if (!items.CanBlock || Data.Mobs.Explodes(target.TypeName) || Data.Mobs.Formidable(target.TypeName)
            || target.TypeName is "ender_dragon" or "end_crystal") return false;
        float strength = items.AttackStrength;
        double reach = items.ReachTo(target);
        // it can hit us within about 3 blocks (players 3, most mobs a little less)
        bool threatened = reach < 3.4 && target.Health is < 0 or > 0.01f;
        // parry, then riposte: a mob that just swung (into our shield) cannot swing again for ~20 ticks (a player's
        // weapon needs its own recharge), so that is when the shield comes down for our hit. one that never swings
        // (passive, or waiting) gets hit anyway once we have held the shield a while
        // every melee attacker in reach counts, not just the one we hit: with three zombies the other two take the
        // opening otherwise
        var attackers = Bot.Entities.Within(Bot.Body.Pos, 5, e => e.Id == target.Id || e.IsMonster && !e.IsProjectile
                                                          && items.ReachTo(e) < 3.2 && !Data.Mobs.Explodes(e.TypeName)).ToList();
        bool opening = attackers.All(e =>
        {
            long since = Bot.TickCount - e.LastSwingTick;
            return since <= 10 || since > 30;
        }) || !items.IsBlocking || Bot.TickCount - items.BlockStartTick > 30;
        if (!threatened || strength >= 0.9f && opening)
        {
            if (items.IsBlocking && Reason.Length == 0) items.StopBlock();
            return false;
        }
        if (!items.IsBlocking) Log.Debug($"guard up vs {target.TypeName} (reach {reach:F1}, strength {strength:F2}, {attackers.Count} in reach)");
        Raise(target.Position, ref input);
        Bot.Look.LookAtPoint(target.Position.Add(0, target.Height * 0.6, 0));   // also where the next swing goes
        return true;
    }
}
