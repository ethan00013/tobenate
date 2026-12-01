using Tobenate.Data;
using Tobenate.Entities;
using Tobenate.Inventory;
using Tobenate.Items;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Survival;

/// <summary>
/// reflexes that interrupt whatever task is running: get out of lava, come up for air, fight or flee from mobs,
/// eat when hungry, wear the best armor, make room in a full inventory. returns true from <see cref="Tick"/> when it
/// took control of the bot this tick.
/// </summary>
public sealed partial class SurvivalReflexes
{
    private readonly Brain _brain;
    private int _eatTicks;
    private int _eatCooldown;
    private int _armorCooldown;
    private int _junkCooldown;
    private TrackedEntity? _threat;
    private int _fleeTicks;
    private string _state = "";

    private readonly WaterClutch _clutch;

    public SurvivalReflexes(Brain brain)
    {
        _brain = brain;
        _clutch = new WaterClutch(brain);
    }

    public string State => _state;
    public TrackedEntity? Threat => _threat;
    public bool InCombat => _threat != null;

    private Core.Bot Bot => _brain.Bot;

    public bool Tick(ref PlayerInput input)
    {
        _eatRan = false;
        bool took = TickReflexes(ref input);
        // a bite that something more urgent took over from (a mob, an arrow, a fall): stopped here. only Eat stopped it,
        // and Eat does not run then, so the use went on and with it the shield could not go up for the rest of the bite
        if (_eatTicks > 0 && !_eatRan)
        {
            Bot.Items.StopUse();
            _eatTicks = 0;
            _eatCooldown = 10;
        }
        return took;
    }

    /// <summary>did <see cref="Eat"/> run this tick (it keeps a bite going)?</summary>
    private bool _eatRan;

    private bool TickReflexes(ref PlayerInput input)
    {
        _state = "";
        if (_eatCooldown > 0) _eatCooldown--;
        if (_armorCooldown > 0) _armorCooldown--;
        if (_junkCooldown > 0) _junkCooldown--;

        // first of all: a fall has only a few ticks to be saved in
        if (_clutch.Tick(ref input)) { _state = _clutch.State; return true; }
        if (EscapeBorder(ref input)) { _state = "getting back inside the world border"; return true; }
        if (PutOutFire()) { _state = "putting out a fire"; return true; }
        if (Burning() && _clutch.Douse(ref input)) { _state = _clutch.State; return true; }
        if (EscapeLava(ref input)) { _state = "escaping lava"; return true; }
        if (Unstick(ref input)) { _state = "digging out of a block"; return true; }
        if (Breathe(ref input)) { _state = "coming up for air"; return true; }
        if (EscapeFlood(ref input)) { _state = "swimming up out of a flooded hole"; return true; }
        if (EscapeCloud(ref input)) { _state = "getting out of a lingering cloud"; return true; }
        // armor goes on even in the middle of a fight (one shift click a piece): fighting without it is how it dies
        if (!Bot.Inventory.Busy && Bot.Inventory.Open == null) EquipArmor();
        if (Bunker(ref input)) return true;
        if (DeflectFireball()) { _state = "hitting a fireball back"; return true; }
        if (_brain.Shield.Reflex(ref input)) { _state = "blocking " + _brain.Shield.Reason; return true; }
        if (_brain.Defense.Tick(ref input)) { _state = _brain.Defense.State; return true; }
        if (Shelter(ref input))
        {
            // (by day it is the hurt refuge: walled in to heal, not the night)
            bool night = Bot.Status.IsNight;
            _state = _sheltered ? (night ? "hiding from the night in a hole" : "walled in, healing") : (night ? "digging in for the night" : "digging in to heal");
            if (_sheltered && Eat(ref input)) _state = "eating in my hole";
            return true;
        }
        if (Fight(ref input)) return true;
        if (Loot(ref input)) { _state = "picking up what it dropped"; return true; }
        if (Eat(ref input)) { _state = "eating"; return true; }
        // (armor went on at the top of the tick already)
        if (!Bot.Inventory.Busy && Bot.Inventory.Open == null) ManageInventory();
        return false;
    }

    /// <summary>in lava, or burning (the fire flag on our own entity, or fire damage just now).</summary>
    private bool Burning()
    {
        if (Bot.Body.InLava) return true;
        if (Bot.Body.InWater) return false;
        if (Bot.Entities.Get(Bot.Entities.SelfId)?.IsOnFire == true) return true;
        return Bot.Status.LastDamageType is "on_fire" or "in_fire" or "lava" && Bot.TickCount - Bot.Status.LastDamagedTick < 25;
    }

    /// <summary>
    /// a ghast's fireball coming at us and within reach: hit it back like a player does (any hit turns it round, at
    /// any attack strength). a shield takes the damage but not the blast's knockback, and on a nether ledge that
    /// knockback was a 49 block fall into the lava sea (run 5).
    /// </summary>
    private bool DeflectFireball()
    {
        var eye = Bot.Body.EyePosition;
        foreach (var f in Bot.Entities.Within(Bot.Body.Pos, 6, e => e.TypeName == "fireball"))
        {
            var toMe = eye - f.Position;
            if (toMe.X * f.Velocity.X + toMe.Y * f.Velocity.Y + toMe.Z * f.Velocity.Z <= 0) continue;   // going away (ours)
            if (Bot.Items.ReachTo(f) > 2.9) continue;
            Bot.Look.LookAtPoint(f.Position);
            if (Bot.Items.Attack(f)) Log.Combat("hit a fireball back");
            return true;
        }
        return false;
    }
}
