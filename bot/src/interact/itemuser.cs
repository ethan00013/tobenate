using Tobenate.Core;
using Tobenate.Entities;
using Tobenate.Net.Packets;

namespace Tobenate.Interact;

/// <summary>
/// right click with the held item (eating, buckets, flint and steel on air...) and melee attacks with the attack
/// cooldown a real player has (Player.getAttackStrengthScale).
/// </summary>
public sealed class ItemUser
{
    private readonly Bot _bot;
    private int _useTicks;
    private int _attackTicker = 100;
    private int _lastHeldItem = -2;

    public ItemUser(Bot bot) => _bot = bot;

    /// <summary>attack packets sent since the bot was created (callers compare it with an earlier value to count hits).</summary>
    public int AttackCount { get; private set; }

    /// <summary>ticks left of an item use in progress (eating).</summary>
    public bool IsUsing => _useTicks > 0;
    public int UseTicksLeft => _useTicks;

    public void Tick()
    {
        if (_useTicks > 0) _useTicks--;
        _attackTicker++;
        int held = _bot.Inventory.Inv.MainHand.ItemId;
        if (held != _lastHeldItem)
        {
            _lastHeldItem = held;
            _attackTicker = 0;   // Player.tick resets the attack strength when the main hand item changes
        }
    }

    /// <summary>starts using the item in the main hand. eating finishes on its own after <paramref name="durationTicks"/>.</summary>
    public void StartUse(int durationTicks)
    {
        StopBlock();
        _bot.Inventory.FlushSelected();
        _bot.Send(PlayPackets.UseItem(0, _bot.NextSequence(), _bot.Body.YRot, _bot.Body.XRot));
        _useTicks = durationTicks;
    }

    /// <summary>a single right click into the air / a fluid (buckets).</summary>
    public void UseOnce()
    {
        StopBlock();
        _bot.Inventory.FlushSelected();
        _bot.Send(PlayPackets.UseItem(0, _bot.NextSequence(), _bot.Body.YRot, _bot.Body.XRot));
        _bot.Send(PlayPackets.Punch());
    }

    private readonly Dictionary<string, long> _cooldownUntil = new();

    /// <summary>ClientboundCooldownPacket: the group's items cannot be used for that many ticks (0 = cleared).</summary>
    public void SetCooldown(string group, int ticks)
    {
        if (group.StartsWith("minecraft:")) group = group[10..];
        _cooldownUntil[group] = ticks <= 0 ? 0 : _bot.TickCount + ticks;
        if (group == "shield" && ticks > 0)
        {
            IsBlocking = false;   // the server took the shield down
            Util.Log.Combat($"my shield was disabled for {ticks / 20.0:F1} s (an axe hit)");
        }
    }

    public bool OnCooldown(string group) => _cooldownUntil.TryGetValue(group, out long t) && _bot.TickCount < t;

    /// <summary>raising the shield in the off hand (ServerboundUseItem with the off hand, held like right click).</summary>
    public bool IsBlocking { get; private set; }
    /// <summary>tick the shield went up; it only blocks 5 ticks later (BlocksAttacks.blockDelaySeconds 0.25).</summary>
    public long BlockStartTick { get; private set; }
    public bool ShieldEffective => IsBlocking && _bot.TickCount - BlockStartTick >= 5;
    public bool CanBlock => _useTicks <= 0 && CanBlockWhenFree;
    /// <summary>a working shield in the off hand, not disabled (whether or not the main hand is busy).</summary>
    public bool CanBlockWhenFree => !OnCooldown("shield") && _bot.Inventory.Inv.OffHand.Is("shield") && !_bot.Inventory.Inv.OffHand.WornOut;

    public void StartBlock()
    {
        if (IsBlocking || !CanBlock) return;
        BlockStartTick = _bot.TickCount;
        _bot.Inventory.FlushSelected();
        _bot.Send(PlayPackets.UseItem(1, _bot.NextSequence(), _bot.Body.YRot, _bot.Body.XRot));
        IsBlocking = true;
    }

    public void StopBlock()
    {
        if (!IsBlocking) return;
        _bot.Send(PlayPackets.PlayerAction(PlayPackets.ActionReleaseUseItem, 0, 0, 0, 0, 0));
        IsBlocking = false;
    }

    public void StopUse()
    {
        if (_useTicks <= 0) return;
        _bot.Send(PlayPackets.PlayerAction(PlayPackets.ActionReleaseUseItem, 0, 0, 0, 0, 0));
        _useTicks = 0;
    }

    /// <summary>ticks for a full strength hit with the current weapon (Player.getCurrentItemAttackStrengthDelay).</summary>
    public double AttackDelay
    {
        get
        {
            var info = _bot.Inventory.Inv.MainHand.Info;
            return 20.0 / Math.Max(0.5, 4.0 + (info?.AttackSpeed ?? 0));
        }
    }

    public float AttackStrength => (float)Math.Clamp((_attackTicker + 0.5) / AttackDelay, 0, 1);

    /// <summary>ticks until the next hit is at full strength (0 = ready now).</summary>
    public double TicksToFull => Math.Max(0, AttackDelay - (_attackTicker + 0.5));

    /// <summary>closest distance from our eyes to the entity's box (what the server checks against 3 blocks).</summary>
    public double ReachTo(TrackedEntity e)
    {
        var eye = _bot.Body.EyePosition;
        var b = e.BoundingBox;
        double dx = Math.Max(Math.Max(b.MinX - eye.X, 0), eye.X - b.MaxX);
        double dy = Math.Max(Math.Max(b.MinY - eye.Y, 0), eye.Y - b.MaxY);
        double dz = Math.Max(Math.Max(b.MinZ - eye.Z, 0), eye.Z - b.MaxZ);
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>hits the entity if it is in reach. returns true when the attack was sent.</summary>
    public bool Attack(TrackedEntity e)
    {
        if (e.IsItem || e.IsExperienceOrb || e.Id == _bot.EntityId || e.TypeName is "arrow" or "spectral_arrow" or "trident") return false;
        if (ReachTo(e) > 2.95) return false;
        StopBlock();   // a raised shield has to come down to swing
        _bot.Inventory.FlushSelected();
        _bot.Send(PlayPackets.Attack(e.Id));
        _bot.Send(PlayPackets.Punch());
        _attackTicker = 0;
        AttackCount++;
        // what the client does after a sprinting hit on something alive (Player.attack): sprint off and slowed. the
        // server turns our sprint off too, and without doing the same here the bot never sent "start sprinting" again,
        // so only the first hit of a fight knocked back
        var body = _bot.Body;
        if (body.Sprinting && (e.IsPlayer || e.Health > 0 || e.IsMonster))
        {
            body.Sprinting = false;
            body.Velocity = new Util.Vec3(body.Velocity.X * 0.6, body.Velocity.Y, body.Velocity.Z * 0.6);
        }
        return true;
    }

    /// <summary>an attack packet sent by hand (a dragon part): same cooldown and count as <see cref="Attack"/>.</summary>
    public void NoteExternalAttack()
    {
        _attackTicker = 0;
        AttackCount++;
    }

    public void Reset()
    {
        IsBlocking = false;
        _useTicks = 0;
        _attackTicker = 100;
    }
}
