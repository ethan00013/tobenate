using Tobenate.Items;
using Tobenate.Nbt;
using Tobenate.Net.Io;

namespace Tobenate.Entities;

/// <summary>
/// decodes one SynchedEntityData value by its serializer id (registration order in
/// network/syncher/EntityDataSerializers.java). values the bot does not need are still read to stay in sync.
/// </summary>
public static class EntityDataReader
{
    public static object? Read(PacketReader r, int serializer)
    {
        switch (serializer)
        {
            case 0: return r.ReadByte();                                  // BYTE
            case 1: return r.ReadVarInt();                                // INT
            case 2: return r.ReadVarLong();                               // LONG
            case 3: return r.ReadFloat();                                 // FLOAT
            case 4: return r.ReadString();                                // STRING
            case 5: return NbtReader.ReadNetwork(r);                      // COMPONENT
            case 6: return r.ReadBool() ? NbtReader.ReadNetwork(r) : null;   // OPTIONAL_COMPONENT
            case 7: return ItemStackReader.Read(r);                       // ITEM_STACK
            case 8: return r.ReadBool();                                  // BOOLEAN
            case 9: r.ReadFloat(); r.ReadFloat(); r.ReadFloat(); return null;   // ROTATIONS
            case 10: return r.ReadLong();                                 // BLOCK_POS
            case 11: return r.ReadBool() ? r.ReadLong() : null;           // OPTIONAL_BLOCK_POS
            case 12: return r.ReadVarInt();                               // DIRECTION
            case 13: return r.ReadBool() ? r.ReadUuid() : null;           // OPTIONAL_LIVING_ENTITY_REFERENCE
            case 14: return r.ReadVarInt();                               // BLOCK_STATE
            case 15: return r.ReadVarInt();                               // OPTIONAL_BLOCK_STATE (0 = none)
            case 16: throw new NotSupportedException("particle");         // PARTICLE
            case 17:                                                      // PARTICLES
            {
                int n = r.ReadVarInt();
                if (n != 0) throw new NotSupportedException("particles");
                return null;
            }
            case 18: r.ReadVarInt(); r.ReadVarInt(); r.ReadVarInt(); return null;   // VILLAGER_DATA
            case 19: return r.ReadVarInt();                               // OPTIONAL_UNSIGNED_INT
            case 20: return r.ReadVarInt();                               // POSE
            case >= 21 and <= 32: return r.ReadVarInt();                  // mob variants (holder registry ids)
            case 33:                                                      // OPTIONAL_GLOBAL_POS
                if (r.ReadBool()) { r.ReadString(); r.ReadLong(); }
                return null;
            case 34:                                                      // PAINTING_VARIANT (holder)
                if (r.ReadVarInt() == 0) throw new NotSupportedException("inline painting");
                return null;
            case 35: case 36: case 37: case 38: return r.ReadVarInt();    // sniffer / armadillo / copper golem / weathering
            case 39: r.ReadFloat(); r.ReadFloat(); r.ReadFloat(); return null;               // VECTOR3
            case 40: r.ReadFloat(); r.ReadFloat(); r.ReadFloat(); r.ReadFloat(); return null; // QUATERNION
            case 41: throw new NotSupportedException("profile");          // RESOLVABLE_PROFILE
            case 42: case 43: return r.ReadVarInt();                      // HUMANOID_ARM, DYE_COLOR
            default: throw new NotSupportedException("serializer " + serializer);
        }
    }
}
