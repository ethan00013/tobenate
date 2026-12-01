using Tobenate.Ai.Pvp;
using Tobenate.Data;
using Tobenate.Entities;
using Tobenate.Inventory;
using Tobenate.Items;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Survival;

/// <summary>survival reflexes: which mobs are a threat, and fighting or fleeing them.</summary>
public sealed partial class SurvivalReflexes
{
    // ------------------------------------------------------------------ mobs

    /// <summary>
    /// a mob that is coming for us (or will the moment it sees us): the game's own rules (Enemy, NeutralMob only when
    /// angry, spiders only in the dark, piglins unless we wear gold), anything that hit us lately, and never a boss or
    /// a flier out of reach (ghasts) as a fight we pick.
    /// </summary>
    private bool Hostile(TrackedEntity e)
    {
        if (e.Health == 0 || e.IsPlayer || e.IsProjectile) return false;
        string t = e.TypeName;
        bool hitUs = Bot.Status.LastDamageSourceEntity == e.Id && Bot.TickCount - Bot.Status.LastDamagedTick < 200;
        if (hitUs) return true;
        if (t is "ender_dragon" or "end_crystal") return false;   // the dragon task's fight
        if (Mobs.Formidable(t)) return true;                      // never fought: always run (see the flee rule)
        if (Mobs.Flies(t) && Mobs.IsRanged(t) && t != "blaze") return false;   // ghasts: out of reach, keep moving
        return Mobs.Attacks(t, Mobs.DarkFor(Bot.Level, e, Bot.Status.IsNight), e.Angry, PiglinSafe());
    }

    private bool Fight(ref PlayerInput input)
    {
        var body = Bot.Body;
        var pos = body.Pos;
        // pick the most urgent hostile in range
        TrackedEntity? best = null;
        double bestScore = double.MaxValue;
        int count = 0;
        foreach (var e in Bot.Entities.Within(pos, 16, Hostile))
        {
            if (_brain.TaskFights?.Invoke(e) == true) continue;
            // a ghast hovers out of reach over lava and drops: chasing one killed a bot in 4 s. the shield takes its
            // fireballs and the task goes on (a blaze is another matter: it comes to us)
            if (Mobs.Flies(e.TypeName) && Mobs.IsRanged(e.TypeName) && e.TypeName != "blaze") continue;
            double d = e.Position.DistanceToSqr(pos);
            bool close = d < 6 * 6;
            if (!close && !Interact.Raycast.CanSee(Bot.Level, body.EyePosition, e.EyePosition)) continue;
            if (Math.Abs(e.Position.Y - pos.Y) > 6 && d > 25) continue;
            count++;
            double score = d;
            if (Mobs.Explodes(e.TypeName)) score *= Constants.ExploderPriority;
            else if (Mobs.IsRanged(e.TypeName)) score *= Constants.ShooterPriority;
            if (score < bestScore) { bestScore = score; best = e; }
        }
        if (best == null)
        {
            // it is gone from right next to us: killed. what it dropped is worth a look
            if (_threat != null && Bot.Entities.Get(_threat.Id) == null && _threat.Position.DistanceToSqr(pos) < 10 * 10)
            {
                _lootAt = _threat.Position;
                _lootUntil = Bot.TickCount + 200;
            }
            if (_threat != null) { Bot.Nav.Stop(); _brain.Combat.Clear(); if (_brain.TaskFights == null) Bot.Items.StopBlock(); }
            _threat = null;
            _fleeTicks = 0;
            return false;
        }
        double dist = best.Position.DistanceTo(pos);
        // only engage things that are coming for us or close
        if (dist > 10 && _threat == null && !Mobs.IsRanged(best.TypeName)) return false;
        _threat = best;

        float hp = Bot.Status.Health;
        bool weapon = Loadout.HasAnyWeapon(Bot.Inventory.Inv);
        bool armored = Armor() >= 8;
        bool swelling = Mobs.Explodes(best.TypeName) && (best.CreeperSwell > 0 || best.CreeperIgnited);
        bool formidable = Mobs.Formidable(best.TypeName);
        // an enderman (a neutral mob that teleports) chases anyone who runs: running only gets us hit in the back
        bool teleporter = best.TypeName == "enderman";
        bool outnumbered = count >= (weapon && armored ? 5 : 3);
        // blazes keep you burning: back out of their sight early and heal
        bool flee = hp <= 6 || (hp <= 10 && (outnumbered || best.TypeName == "blaze")) || (swelling && dist < 4) || (!weapon && !armored && count >= 3)
                    || formidable;
        if (teleporter && hp > 4) flee = false;
        // well armored and armed: zombies and skeletons keep pace with a runner and hit the back. stand and fight
        // unless nearly dead (a fusing creeper is handled above)
        if (weapon && Armor() >= 12 && hp > 4 && !Mobs.Explodes(best.TypeName) && !formidable) flee = false;
        if (_fleeTicks > 0 && !teleporter) { _fleeTicks--; flee = true; }
        // shot at by a skeleton (or another ground archer): running only turns the back to its arrows, 40 s of it took a
        // bot from 20 hp to dead. close in and hit it (it melees badly), unless it is nearly the end anyway
        if (Mobs.IsRanged(best.TypeName) && !Mobs.Flies(best.TypeName) && !Mobs.Explodes(best.TypeName) && !formidable && hp > 3 && dist < 18)
        {
            flee = false;
            _fleeTicks = 0;
        }
        // a plain melee mob (zombie, husk, spider) next to us and a weapon in hand: running only turns the back to it, it keeps
        // pace (two runs ended running from a zombie at 2-7 hp). hit it, unless it is more than two of them
        // (three of them too while not badly hurt: they walk at half our speed and the spacing in Combat keeps their
        // swings short; running from three zombies at night only collects a fourth)
        if (weapon && !Mobs.IsRanged(best.TypeName) && !Mobs.Flies(best.TypeName) && !Mobs.Explodes(best.TypeName) && !formidable && dist < 3.5
            && (hp > 2 && count <= 2 || hp > 6 && count <= 3))
        {
            flee = false;
            _fleeTicks = 0;
        }
        // a fusing creeper: run straight away this very tick (a path search would stand us still for the 1.5 s it has)
        if (swelling && dist < 7)
        {
            _state = "running from a creeper";
            Bot.Nav.Stop();
            var awayDir = new Vec3(pos.X - best.Position.X, 0, pos.Z - best.Position.Z).Normalize();
            // straight away unless that is off a cliff (a fall can hurt more than the blast): the nearest safe way
            float straight = Mth.YawTo(awayDir.X, awayDir.Z);
            float? safe = SafeHeading(straight);
            if (safe == null && Bot.Items.CanBlock) return false;   // nowhere to run: the shield reflex blocks it
            float yaw = safe ?? straight;
            Bot.Look.LookAtAngles(yaw, 0);
            bool facing = Math.Abs(Mth.WrapDegrees(yaw - body.YRot)) < 60;
            input = input with
            {
                Forward = facing, Backward = !facing, Sprint = facing && Bot.Status.Food > 6, Shift = false,
                Jump = body.HorizontalCollision && body.OnGround
            };
            _fleeTicks = 0;
            return true;
        }
        if (flee)
        {
            if (_fleeTicks == 0) _fleeTicks = swelling ? 30 : 60;
            _state = $"running from {best.TypeName}";
            var away = new GoalAway(best.Position.X, best.Position.Y, best.Position.Z, 18);
            if (Bot.Nav.Goal is not GoalAway || !Bot.Nav.Active) Bot.Nav.GoTo(away, new NavOptions { MaxNodes = 5000, AllowBreak = false, AllowPlace = !_brain.NoBuild, Strict = _brain.NoBuild });
            Bot.Nav.Tick(ref input);
            if (!Bot.Nav.Active)
            {
                // nowhere to path: back away directly (not off an edge)
                Bot.Look.LookAtPoint(best.EyePosition);
                input = input with { Backward = _brain.Combat.SafeStep(-1) };
            }
            if (Bot.Nav.Status == NavStatus.Arrived) _fleeTicks = 0;
            return true;
        }
        _state = $"fighting {best.TypeName}";
        _brain.Combat.Engage(best, ref input);
        return true;
    }

    /// <summary>
    /// a ground archer (skeleton, stray, pillager) we can run at and kill: armed, not badly hurt, not surrounded. a
    /// player charges these; standing behind a shield while it draws again and again lost 8 fights out of 18 deaths,
    /// arrows getting round the shield and other mobs walking up meanwhile. the shield reflex leaves these to the fight.
    /// </summary>
    public bool WillCharge(TrackedEntity e)
    {
        string t = e.TypeName;
        if (!Mobs.IsRanged(t) || Mobs.Flies(t) || Mobs.Explodes(t) || Mobs.Formidable(t)) return false;
        if (_brain.TaskFights?.Invoke(e) == true || Bot.Status.Health <= 6) return false;
        if (!Loadout.HasAnyWeapon(Bot.Inventory.Inv)) return false;
        var pos = Bot.Body.Pos;
        if (e.Position.DistanceToSqr(pos) > 18 * 18 || Math.Abs(e.Position.Y - pos.Y) > 4) return false;
        return Bot.Entities.Within(pos, 10, Hostile).Count() < 3;
    }

    private Vec3 _lootAt;
    private long _lootUntil;
    private int _lootItem = -1;

    /// <summary>
    /// after killing something in a fight the task did not start (it came at us): walk over what it dropped that is
    /// worth having (string, bones, gunpowder, pearls...) for up to 10 s, making room for it if the bag is full.
    /// </summary>
    private bool Loot(ref PlayerInput input)
    {
        if (Bot.TickCount > _lootUntil || _brain.NoBuild && _brain.TaskFights != null) { _lootItem = -1; return false; }
        var item = Bot.Entities.Within(_lootAt, 6, e => e.IsItem && e.SpawnTick > _lootUntil - 220 && Tasks.CollectDropsTask.Worth(_brain, e))
            .OrderBy(e => e.Position.DistanceToSqr(Bot.Body.Pos)).FirstOrDefault();
        if (item == null)
        {
            if (_lootItem >= 0) Bot.Nav.Stop();
            _lootItem = -1;
            // the drop may still be in the air: keep looking for a second, then let the task go on
            if (Bot.TickCount > _lootUntil - 180) _lootUntil = 0;
            return false;
        }
        _lootItem = item.Id;
        if (Bot.Inventory.Inv.RoomFor(item.Item.Name) <= 0 && item.Position.DistanceToSqr(Bot.Body.Pos) < 9) _brain.Bag.MakeRoom();
        var goal = new GoalNear(BlockPos.Of(item.Position.Add(0, 0.25, 0)), 1.0);
        if (!Bot.Nav.IsGoal(goal)) Bot.Nav.GoTo(goal, new NavOptions { MaxNodes = 3000, MaxFall = 3 });
        Bot.Nav.Tick(ref input);
        if (Bot.Nav.Status == NavStatus.Failed) _lootUntil = 0;
        else if (Bot.Nav.Status == NavStatus.Arrived)
        {
            Bot.Look.LookAtPoint(item.Position);
            input = input with { Forward = (item.Position - Bot.Body.Pos).HorizontalDistance > 0.3 };
        }
        return true;
    }

    /// <summary>wearing a piece in the piglin_safe_armor tag (gold): piglins leave us alone.</summary>
    public bool PiglinSafe()
    {
        for (int s = PlayerInventory.Head; s <= PlayerInventory.Feet; s++)
            if (!Bot.Inventory.Inv[s].IsEmpty && GameData.Tags.ItemHas("piglin_safe_armor", Bot.Inventory.Inv[s].Name)) return true;
        return false;
    }

    public double Armor()
    {
        double a = 0;
        for (int s = PlayerInventory.Head; s <= PlayerInventory.Feet; s++) a += Bot.Inventory.Inv[s].Info?.Armor ?? 0;
        return a;
    }
}
