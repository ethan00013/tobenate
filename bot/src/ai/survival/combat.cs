using Tobenate.Data;
using Tobenate.Entities;
using Tobenate.Interact;
using Tobenate.Manage;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Survival;

/// <summary>
/// melee fighting like a player: best weapon in hand, close in (sprinting), hit only at full attack strength,
/// jump for critical hits, back off from creepers after hitting them.
/// </summary>
public sealed class Combat
{
    private readonly Brain _brain;
    private Vec3 _navTargetAt;
    private int _navFails;
    private long _navRetryAt;
    private bool _failCounted;

    /// <summary>the path search keeps finding no way to the target (walled in, across the void): see <see cref="Unreachable"/>.</summary>
    public int NavFails => _navFails;
    /// <summary>three searches in a row found no way to it.</summary>
    public bool Unreachable => _navFails >= 3;
    private int _backOffTicks;

    public Combat(Brain brain) => _brain = brain;

    public TrackedEntity? Target { get; private set; }

    /// <summary>mobs that hover: walk below them instead of pathing to a cell in the air.</summary>
    public static bool Flies(TrackedEntity e) => Data.Mobs.Flies(e.TypeName);

    /// <summary>
    /// is it safe to step that way (dir +1 forward, -1 backward relative to our yaw)? ground within three blocks
    /// below, nothing burning: fortress bridges and cliffs have no railings.
    /// </summary>
    /// <remarks>
    /// at most one block down: footwork in a fight (stepping back, strafing, lunging) is a step taken without looking,
    /// and with three allowed a bot on top of a pillar stepped onto the one beside it, then off that one: three bots
    /// of four fell 25 blocks to their deaths going up to a player on a platform.
    /// </remarks>
    public bool SafeStep(int dir)
    {
        var body = _brain.Bot.Body;
        return Hazards.SafeAhead(_brain.Bot.Level, body.Pos, body.YRot + (dir < 0 ? 180 : 0), 2, 0.7, 1.3);
    }

    /// <summary>
    /// the ground under us is worth dancing on: on it, not walking a path (the navigator's own steps are the safe ones
    /// on a pillar, a bridge or a ledge), and no drop of more than a block on any side.
    /// </summary>
    public bool FirmFooting()
    {
        var bot = _brain.Bot;
        if (!bot.Body.OnGround || bot.Nav.Active) return false;
        var feet = PathContext.FeetOf(bot.Level, bot.Body.Pos);
        for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
                if ((dx != 0 || dz != 0) && !Hazards.GroundBelow(bot.Level, feet.X + dx, feet.Y, feet.Z + dz, 2)) return false;
        return true;
    }

    /// <summary>
    /// the first block between our eyes and them, when one is (a wall, the floor of their platform), else null. the
    /// server lets a hit through, but a swing that cannot see them is a swing a player would not take: they are not
    /// where we can fight them yet.
    /// </summary>
    public BlockPos? InTheWay(TrackedEntity target)
    {
        var bot = _brain.Bot;
        var eye = bot.Body.EyePosition;
        // (head, middle, feet: the three lines a player would look along)
        for (int i = 0; i < 3; i++)
        {
            double h = i == 0 ? target.Height * 0.85 : i == 1 ? target.Height * 0.5 : 0.2;
            var hit = Raycast.Cast(bot.Level, eye, target.Position.Add(0, h, 0), outlines: false);
            if (hit == null) return null;
        }
        var first = Raycast.Cast(bot.Level, eye, target.Position.Add(0, target.Height * 0.5, 0), outlines: false);
        return first?.Pos;
    }

    /// <summary>one tick of fighting <paramref name="target"/> in melee.</summary>
    /// <param name="fist">punch with an empty hand instead of holding the best weapon.</param>
    public void Engage(TrackedEntity target, ref PlayerInput input, bool fist = false)
    {
        var bot = _brain.Bot;
        Target = target;
        // a teammate right by it: no sword (its sweep hits everyone within a block of the target, them included).
        // an axe does not sweep
        bool mateBy = !fist && MateNear(target);
        if (fist) bot.Hotbar.HoldFist();
        else if (mateBy && bot.Inventory.Inv.FindSlot(IsAxe) >= 0) bot.Hotbar.Hold(IsAxe, s => s.Info!.AttackDamage);
        // a player behind a shield: the axe (its hit knocks the shield down for 5 s, a sword's just bounces)
        else if (target.IsPlayer && target.Equipment.TryGetValue(GearScore.OffHand, out var off) && off.Is("shield")
                 && bot.Inventory.Inv.FindSlot(IsAxe) >= 0)
            bot.Hotbar.Hold(IsAxe, s => s.Info!.AttackDamage);
        else bot.Hotbar.HoldWeapon();
        var body = bot.Body;
        double reach = bot.Items.ReachTo(target);
        var aim = target.Position.Add(0, target.Height * 0.6, 0);
        bot.Look.LookAtPoint(aim);
        bool creeper = Data.Mobs.Explodes(target.TypeName);

        if (_backOffTicks > 0)
        {
            _backOffTicks--;
            input = input with { Backward = SafeStep(-1), Forward = false, Sprint = false };
            return;
        }

        // close, but a block between us (a wall of theirs, the edge of their platform): break it, the way a player
        // digs in to someone who walled up. not the ground we stand on or below it: that way is the navigator's
        // (only when the path is done or has nothing: on the way up a pillar it stopped the climb a block short every
        // time, dropped back, climbed again)
        if (target.IsPlayer && !fist && !_brain.NoBuild && reach <= 4.2 && body.OnGround && !bot.Nav.Active && InTheWay(target) is { } wall
            && wall.Y >= PathContext.FeetOf(bot.Level, body.Pos).Y && !GameData.BlockOfState(bot.Level.GetState(wall.X, wall.Y, wall.Z)).Unbreakable
            && !HoldsUpMate(wall))
        {
            bot.Nav.Stop();
            input = PlayerInput.None;
            if (bot.Hotbar.HoldBestToolFor(GameData.BlockOfState(bot.Level.GetState(wall.X, wall.Y, wall.Z)))) bot.Digger.Dig(wall);
            return;
        }

        // a player inside our reach on the way in: the last few tenths of a block are a free swing, and coming in at a
        // sprint it is a knockback hit (waiting until 2.7 to swing let them hit first every time: their reach is 3 too)
        if (reach > 2.7 && target.IsPlayer && reach <= 2.95 && bot.Items.AttackStrength >= 0.92f && bot.Look.RemainingDegrees < 25f && MayHit(target))
            bot.Items.Attack(target);

        if (reach > 2.7)
        {
            double horiz = Math.Sqrt(Mth.Square(target.Position.X - body.Pos.X) + Mth.Square(target.Position.Z - body.Pos.Z));
            bool flying = Flies(target);
            // straight at it only over solid ground: a blaze or ghast hovers out over the drop beside a bridge, and
            // walking at it is walking off the edge. no ground ahead: stand (crouched) and let it come. that only works
            // for things that come to us; a player across a gap, a pit or water never does (the bot stood crouched
            // staring at them), so for anything that is not flying the pathfinder finds the way around or across
            bool safe = SafeStep(1);
            bool direct = horiz < 7 && Math.Abs(target.Position.Y - body.Pos.Y) < (flying ? 3.0 : 1.5) &&
                          Raycast.CanSee(bot.Level, body.EyePosition, target.EyePosition) && (safe || flying);
            if (direct)
            {
                bot.Nav.Stop();
                // the head stays on the target; the steering picks where the feet go (round teammates and other
                // mobs, never off an edge), walked with WASD relative to the head, the way a player strafes in
                var steer = bot.Nav.Steer.Pick(new Pathing.Steering.SteerGoal(target.Position, Constants.SteerChaseFov, Ignore: target.Id, MaxFall: 1));
                if (!steer.Blocked)
                {
                    input = Pathing.Steering.Steerer.Apply(input, steer.Yaw, body.YRot, out float off);
                    input = input with
                    {
                        Sprint = input.Forward && off < 30 && bot.Status.Food > 6 && !creeper,
                        Jump = body.OnGround && (steer.StepUp || body.HorizontalCollision), Shift = false
                    };
                }
                else
                {
                    float err = Math.Abs(Mth.WrapDegrees(Mth.YawTo(target.Position.X - body.Pos.X, target.Position.Z - body.Pos.Z) - body.YRot));
                    input = input with
                    {
                        Forward = err < 45 && safe, Sprint = err < 20 && safe && bot.Status.Food > 6 && !creeper,
                        Jump = safe && body.HorizontalCollision && body.OnGround, Shift = !safe
                    };
                }
            }
            else
            {
                // re-plan only when the target really moved (hovering mobs jitter about all the time, and every new goal
                // restarts the path search)
                double moved = flying ? 16 : 4;   // (squared: 4 blocks for fliers, 2 for the rest)
                // no way to them found: the next search waits, longer each time (a search a tick for a player in a
                // box of obsidian is all the bot did), unless they moved somewhere new
                if (bot.Nav.Status == NavStatus.Failed && !_failCounted)
                {
                    _failCounted = true;
                    _navFails++;
                    _navRetryAt = bot.TickCount + Math.Min(20 * _navFails, 100);
                }
                bool retryDue = bot.TickCount >= _navRetryAt || target.Position.DistanceToSqr(_navTargetAt) > 9;
                if (bot.Nav.Status == NavStatus.Arrived) _navFails = 0;   // (got there: it can be reached)
                if (retryDue && (bot.Nav.Goal is not (GoalNear or GoalMelee) || target.Position.DistanceToSqr(_navTargetAt) > moved || !bot.Nav.Active))
                {
                    _navTargetAt = target.Position;
                    _failCounted = false;
                    // a hovering mob: aim for the ground under it (its own cell is in the air)
                    var at = BlockPos.Of(target.Position);
                    // (anything else: somewhere level with it. "within 2 blocks" was met right under a player's platform,
                    // and a bot stood there two minutes swinging at the floor above it)
                    // (players only: a mob comes to us, and a bot in its night hole climbing out to the zombie at the rim
                    // instead of swinging up at it from where it stood died to it)
                    IGoal goal = flying ? new GoalNear(at.X, at.Y - 2, at.Z, 3) : target.IsPlayer ? new GoalMelee(at, 2) : new GoalNear(at, 2);
                    bot.Nav.GoTo(goal, new NavOptions
                    {
                        // a hunted player may be across a gap or up a tower: bridge and pillar when building is allowed
                        MaxNodes = Constants.NavNodesFight, AllowPlace = target.IsPlayer && !_brain.NoBuild, AllowBreak = !_brain.NoBuild, Strict = _brain.NoBuild
                    });
                }
                bot.Nav.Tick(ref input);   // the navigator steers the head along the path; do not fight it
            }
            return;
        }

        // in reach: stand and swing at full strength; jump first for a critical hit when it is safe to
        bot.Nav.Stop();
        // sword and board: shield up while the sword recharges, down for the hit
        if (_brain.Shield.MeleeGuard(target, ref input)) return;
        // a drop beside us (bridge, cliff): no jumping for crits there (the path and the safe steps keep us on it)
        bool edge = !SafeStep(1) || !SafeStep(-1);
        float strength = bot.Items.AttackStrength;
        bool falling = !body.OnGround && body.Velocity.Y < -0.05 && !body.InWater;
        bool lookOk = bot.Look.RemainingDegrees < 25f;
        // (not under a low ceiling: in a 2 high tunnel the jump only bangs the head and delays the hit)
        var head = PathContext.FeetOf(bot.Level, body.Pos).Above.Above;
        bool room = BlockRegistry.Instance.Shape(bot.Level.GetState(head.X, head.Y, head.Z)).Length == 0;
        bool critWorth = !creeper && !edge && room && !body.InWater && reach < 2.6 && (target.IsPlayer || target.Health > 4);
        // a jump takes ~6 ticks to start coming down: jump that much before the sword is ready, so the crit lands on the
        // recharge instead of 6 ticks after it (jumping only once ready cost a third of the damage per second)
        // (and the jump is timed to their immunity running out, not just our recharge)
        double ready = Math.Max(bot.Items.TicksToFull, ImmuneFor(target));
        if (critWorth && body.OnGround && ready <= 6 && lookOk)
        {
            input = input with { Jump = true };
            return;
        }
        // a player and no crit to set up: run into the hit (sprinting) for the extra knockback; it puts them out of
        // reach of their reply. starts a few ticks early (the server sees the sprint from the tick before the hit)
        bool lunge = target.IsPlayer && !critWorth && body.OnGround && ready <= 3 && SafeStep(1) && bot.Status.Food > 6;
        if (lunge) input = input with { Forward = true, Sprint = true, Backward = false };
        // (a crit worth having: only on the way down; otherwise whenever ready)
        // (a sword by a teammate with no axe to hand: only a crit or a sprint hit, neither of which sweeps)
        bool sweeps = mateBy && bot.Inventory.Inv.MainHand.Info?.Name.EndsWith("_sword") == true && !falling && !bot.Body.Sprinting;
        if (strength >= 0.92f && lookOk && (!critWorth || falling || body.InWater) && !sweeps && MayHit(target))
        {
            if (bot.Items.Attack(target) && creeper) _backOffTicks = 12;
        }
        if (lunge) return;
        // spacing while the sword recharges: a zombie or spider hits within ~1.4 blocks centre to centre, our reach is 3.
        // stepping back to ~2.4 while recharging and in again for the hit takes its swings away (it walks at half our
        // speed); standing still in front of three zombies was 9 hp in 6 s
        double horizNow = Math.Sqrt(Mth.Square(target.Position.X - body.Pos.X) + Mth.Square(target.Position.Z - body.Pos.Z));
        bool hitsBack = !creeper && !Data.Mobs.IsRanged(target.TypeName) || target.IsPlayer;
        if (hitsBack && body.OnGround && bot.Items.TicksToFull > 3 && horizNow < (target.IsPlayer ? 2.6 : 2.3) && SafeStep(-1))
            input = input with { Backward = true, Forward = false, Sprint = false };
        else if (reach < 1.4 && SafeStep(-1)) input = input with { Backward = true };
    }

    /// <summary>a teammate within a sword's sweep of the target (its box grown a block across, a quarter up and down).</summary>
    private bool MateNear(TrackedEntity target)
    {
        var bot = _brain.Bot;
        return bot.Entities.Nearest(target.Position, 2.6, e => e.IsPlayer && e.Id != bot.Entities.SelfId && e.Id != target.Id
                                                             && Math.Abs(e.Position.Y - target.Position.Y) < 2.2
                                                             && Coordinator.IsMember(bot.Entities.NameOf(e))) != null;
    }

    /// <summary>
    /// is this block (or the column it is in, up to the first gap) what a teammate stands on? the line to a player on a
    /// platform runs through the pillar a teammate is climbing beside us, and digging it dropped them 25 blocks.
    /// </summary>
    private bool HoldsUpMate(BlockPos b)
    {
        var bot = _brain.Bot;
        foreach (var e in bot.Entities.Within(new Vec3(b.X + 0.5, b.Y, b.Z + 0.5), 64, e => e.IsPlayer && e.Id != bot.Entities.SelfId
                                                                                   && Coordinator.IsMember(bot.Entities.NameOf(e))))
        {
            var f = PathContext.FeetOf(bot.Level, e.Position);
            if (Math.Abs(f.X - b.X) > 1 || Math.Abs(f.Z - b.Z) > 1 || b.Y >= f.Y + 2) continue;
            if (b.X == f.X && b.Z == f.Z && b.Y < f.Y) return true;   // its column
            // (a block beside its feet or head, while it stands on a one block top: its footing or what it holds on to)
            if (b.Y == f.Y - 1 && Math.Abs(b.X - f.X) + Math.Abs(b.Z - f.Z) == 1) return true;
        }
        return false;
    }

    private static bool IsAxe(Items.ItemStack s) => s.Info?.Name.EndsWith("_axe") == true && s.DurabilityLeft > 1;

    /// <summary>
    /// ticks until a player can be hurt in full again: a full hit makes them immune for 10 ticks (LivingEntity.hurt;
    /// the server tells us with a damage event), and a swing inside that does nothing unless it is the harder hit.
    /// mobs: 0 (they are fought one bot at a time, and their hits are not worth holding a swing for).
    /// </summary>
    public int ImmuneFor(TrackedEntity target)
    {
        if (!target.IsPlayer) return 0;
        long since = _brain.Bot.TickCount - target.LastHurtTick;
        return since >= ImmunityTicks ? 0 : (int)(ImmunityTicks - since);
    }

    /// <summary>ticks a full hit makes a player immune for (LivingEntity.hurt: full damage again once invulnerableTime is down to 10 of its 20).</summary>
    private const int ImmunityTicks = 10;

    /// <summary>
    /// a swing worth taking now: the target can be hurt in full, and (with several of us on one player) no other bot
    /// took this window. a held swing loses nothing: the attack strength stays full.
    /// </summary>
    private bool MayHit(TrackedEntity target)
    {
        if (!target.IsPlayer) return true;
        if (ImmuneFor(target) > 0) return false;
        var bot = _brain.Bot;
        return Coordinator.TakeSwing(bot.Entities.NameOf(target), bot.Config.Username);
    }

    public void Clear()
    {
        Target = null;
        _backOffTicks = 0;   // (a creeper's back-off must not carry over to the next target)
        _navTargetAt = default;
        _navFails = 0;
        _navRetryAt = 0;
        _failCounted = false;
    }
}
