using Tobenate.Data;
using Tobenate.Items;
using Tobenate.Util;

namespace Tobenate.Entities;

/// <summary>an entity the server told us about, with the last state we know of.</summary>
public sealed class TrackedEntity
{
    public int Id { get; }
    public Guid Uuid { get; }
    public int TypeId { get; }
    public EntityTypeInfo? Type { get; }
    public Vec3 Position { get; set; }
    /// <summary>where the entity was when it appeared (a thrown eye of ender's flight starts there).</summary>
    public Vec3 SpawnPosition { get; }
    public Vec3 LastPosition { get; set; }
    public Vec3 Velocity { get; set; }
    /// <summary>
    /// how it has actually been moving (blocks a tick), from the position updates: the server sends velocity only for
    /// some entities (and not the dragon), so this is what aiming at a moving target leads with.
    /// </summary>
    public Vec3 Motion { get; set; }
    public float YRot { get; set; }
    public float XRot { get; set; }
    public float HeadYRot { get; set; }
    public bool IsPlayer { get; set; }

    // ---- synched entity data
    public float Health { get; set; } = -1;
    public byte SharedFlags { get; set; }
    /// <summary>the item of an item entity (data index 8).</summary>
    public ItemStack Item { get; set; } = ItemStack.Empty;
    /// <summary>creeper swell direction: 1 = fuse running.</summary>
    public int CreeperSwell { get; set; } = -1;
    public bool CreeperIgnited { get; set; }
    /// <summary>a blaze about to shoot its three fireballs (it glows for 3 s first), or a ghast about to shoot.</summary>
    public bool Charged { get; set; }
    /// <summary>an enderman that is angry (screaming, coming for someone): EnderMan.DATA_CREEPY.</summary>
    public bool Angry { get; set; }
    /// <summary>the ender dragon's phase (EnderDragon.DATA_PHASE; 5-7 sitting on the fountain, 9 dying).</summary>
    public int DragonPhase { get; set; } = -1;
    /// <summary>LivingEntity.DATA_LIVING_ENTITY_FLAGS (bit 0 using an item: drawing a bow, eating, blocking).</summary>
    public byte LivingFlags { get; set; }
    public bool UsingItem => (LivingFlags & 1) != 0;
    /// <summary>arrows, fireballs, tridents...: things that hurt on impact.</summary>
    public bool IsProjectile => Data.Mobs.IsHarmfulProjectile(TypeName);
    public bool IsBaby { get; set; }
    /// <summary>tick of the last "in love" hearts (EntityEvent 18: an animal fed to breed), or -1.</summary>
    public long LoveTick { get; set; } = -1;
    /// <summary>an area effect cloud's radius (dragon breath: 3 growing to 7 from a fireball, 5 from its perched breath).</summary>
    public float Radius { get; set; } = 3;

    /// <summary>what a player wears / holds, by EquipmentSlot ordinal: 0 main hand, 1 off hand, 2 feet, 3 legs, 4 chest, 5 head.</summary>
    public Dictionary<int, ItemStack> Equipment { get; } = new();

    public long SpawnTick { get; set; }
    public long LastMovedTick { get; set; }
    public long LastHurtTick { get; set; } = -1000;
    /// <summary>tick of its last arm swing (ClientboundAnimatePacket): a mob that just swung needs ~20 ticks to swing again.</summary>
    public long LastSwingTick { get; set; } = -1000;

    public TrackedEntity(int id, Guid uuid, int typeId, Vec3 pos)
    {
        Id = id;
        Uuid = uuid;
        TypeId = typeId;
        Type = GameData.EntityType(typeId);
        Position = pos;
        LastPosition = pos;
        SpawnPosition = pos;
    }

    public string TypeName => Type?.Name ?? "#" + TypeId;
    public bool IsItem => TypeName == "item";
    public bool IsExperienceOrb => TypeName == "experience_orb";
    public bool IsMonster => Type?.IsMonster == true;
    public bool IsOnFire => (SharedFlags & 1) != 0;
    public double Width => Type?.Width ?? 0.6;
    public double Height => Type?.Height ?? 1.8;
    public Aabb BoundingBox => Aabb.OfSize(Position, Width, Height);

    /// <summary>standing eye height of a player; used when aiming at other players.</summary>
    public const double PlayerEyeHeight = 1.62;
    public Vec3 EyePosition => Position.Add(0, IsPlayer ? PlayerEyeHeight : Height * 0.85, 0);
    public Vec3 Center => Position.Add(0, Height / 2, 0);
}
