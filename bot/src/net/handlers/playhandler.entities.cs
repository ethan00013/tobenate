using Tobenate.Chat;
using Tobenate.Core;
using Tobenate.Entities;
using Tobenate.Net.Io;
using Tobenate.Net.Packets;
using Tobenate.Net.Protocol;
using Tobenate.Nbt;
using Tobenate.Text;
using Tobenate.Util;
using Tobenate.World;
using Tobenate.Data;
using Tobenate.Items;

namespace Tobenate.Net.Handlers;

/// <summary>play packets: entities (spawn, movement, equipment, synched data).</summary>
public sealed partial class PlayHandler
{
    // ------------------------------------------------------------------ entities

    /// <summary>Vec3.LP_STREAM_CODEC / LpVec3.read: variable length packed vector (used for entity motion).</summary>
    private static Vec3 ReadLpVec3(PacketReader r)
    {
        int lowest = r.ReadByte();
        if (lowest == 0) return Vec3.Zero;
        int middle = r.ReadByte();
        long highest = (uint)r.ReadInt();
        long buffer = highest << 16 | (long)middle << 8 | (long)lowest;
        long scale = lowest & 3;
        if ((lowest & 4) == 4) scale |= (long)(uint)r.ReadVarInt() << 2;
        static double Unpack(long v) => Math.Min(v & 32767L, 32766.0) * 2.0 / 32766.0 - 1.0;
        return new Vec3(Unpack(buffer >> 3) * scale, Unpack(buffer >> 18) * scale, Unpack(buffer >> 33) * scale);
    }

    private void OnAddEntity(PacketReader r)
    {
        int id = r.ReadVarInt();
        var uuid = r.ReadUuid();
        int type = r.ReadVarInt();
        var pos = new Vec3(r.ReadDouble(), r.ReadDouble(), r.ReadDouble());
        var motion = ReadLpVec3(r);          // initial movement (an arrow's flight)
        sbyte xRot = r.ReadSByte(), yRot = r.ReadSByte(), head = r.ReadSByte();
        r.ReadVarInt();                      // data

        var e = new TrackedEntity(id, uuid, type, pos)
        {
            XRot = Mth.UnpackDegrees(xRot),
            YRot = Mth.UnpackDegrees(yRot),
            HeadYRot = Mth.UnpackDegrees(head),
            SpawnTick = _bot.TickCount,
            LastMovedTick = _bot.TickCount,
            Velocity = motion
        };
        _bot.Entities.Add(e);
        if (e.IsPlayer) Log.Debug($"player entity {_bot.Entities.NameOf(e)} (#{id}, type {type}) at {pos}");
    }

    /// <summary>what a nearby entity wears: entity id, then (slot byte, item) pairs while the slot byte's top bit is set.</summary>
    private void OnSetEquipment(PacketReader r)
    {
        int id = r.ReadVarInt();
        var e = _bot.Entities.Get(id);
        if (e == null || !e.IsPlayer) return;
        try
        {
            while (true)
            {
                int slotByte = r.ReadByte();
                var item = ItemStackReader.Read(r);
                e.Equipment[slotByte & 127] = item;
                if ((slotByte & 128) == 0) break;
            }
        }
        catch (Exception ex)
        {
            Log.Debug("equipment of " + id + " not fully read: " + ex.Message);   // an item with a component we cannot decode
        }
        _bot.Entities.NoteGear(e.Uuid, GearScore.Of(e), _bot.TickCount);
    }

    private void OnRemoveEntities(PacketReader r)
    {
        int n = r.ReadVarInt();
        for (int i = 0; i < n; i++) _bot.Entities.Remove(r.ReadVarInt());
    }

    private static long EncodeDelta(double v) => (long)Math.Floor(v * 4096.0 + 0.5);
    private static double DecodeDelta(long v) => v / 4096.0;

    /// <summary>VecDeltaCodec.decode: apply a 1/4096 block delta to a base position, axis by axis.</summary>
    private static Vec3 ApplyDelta(Vec3 b, long xa, long ya, long za)
    {
        if (xa == 0 && ya == 0 && za == 0) return b;
        return new Vec3(
            xa == 0 ? b.X : DecodeDelta(EncodeDelta(b.X) + xa),
            ya == 0 ? b.Y : DecodeDelta(EncodeDelta(b.Y) + ya),
            za == 0 ? b.Z : DecodeDelta(EncodeDelta(b.Z) + za));
    }

    private void OnMoveEntity(PacketReader r, bool hasPos, bool hasRot)
    {
        int id = r.ReadVarInt();
        int props = r.ReadVarInt();
        int steps = props >>> 1;
        var e = _bot.Entities.Get(id);

        // VecDelta: either one linear delta (3 shorts), or `steps` chained deltas (varint ticks + 3 shorts each)
        var pos = e?.Position ?? Vec3.Zero;
        if (steps <= 0)
        {
            pos = ApplyDelta(pos, r.ReadShort(), r.ReadShort(), r.ReadShort());
        }
        else
        {
            for (int i = 0; i < steps; i++)
            {
                r.ReadVarInt();
                pos = ApplyDelta(pos, r.ReadShort(), r.ReadShort(), r.ReadShort());
            }
        }

        sbyte yRot = 0, xRot = 0;
        if (hasRot) { yRot = r.ReadSByte(); xRot = r.ReadSByte(); }
        if (e == null) return;
        Moved(e, pos);
        if (hasRot) { e.YRot = Mth.UnpackDegrees(yRot); e.XRot = Mth.UnpackDegrees(xRot); }
    }

    private void OnMoveEntityRot(PacketReader r)
    {
        int id = r.ReadVarInt();
        r.ReadBool();                        // on ground
        sbyte yRot = r.ReadSByte(), xRot = r.ReadSByte();
        var e = _bot.Entities.Get(id);
        if (e == null) return;
        e.YRot = Mth.UnpackDegrees(yRot);
        e.XRot = Mth.UnpackDegrees(xRot);
    }

    private void OnTeleportEntity(PacketReader r)
    {
        int id = r.ReadVarInt();
        var pos = new Vec3(r.ReadDouble(), r.ReadDouble(), r.ReadDouble());
        r.ReadDouble(); r.ReadDouble(); r.ReadDouble();   // delta movement
        float yRot = r.ReadFloat(), xRot = r.ReadFloat();
        int rel = r.ReadInt();
        r.ReadBool();                        // on ground
        var e = _bot.Entities.Get(id);
        if (e == null) return;
        bool Is(int bit) => (rel & (1 << bit)) != 0;
        Moved(e, new Vec3((Is(0) ? e.Position.X : 0) + pos.X, (Is(1) ? e.Position.Y : 0) + pos.Y, (Is(2) ? e.Position.Z : 0) + pos.Z));
        e.YRot = (Is(3) ? e.YRot : 0f) + yRot;
        e.XRot = (Is(4) ? e.XRot : 0f) + xRot;
    }

    private void OnEntityPositionSync(PacketReader r)
    {
        int id = r.ReadVarInt();
        // PositionPath: type 0 = linear (one vec3), 1 = stepped (list of vec3 + varint ticks); we only need the end position
        int type = r.ReadVarInt();
        Vec3 end;
        if (type == 0) end = new Vec3(r.ReadDouble(), r.ReadDouble(), r.ReadDouble());
        else
        {
            int n = r.ReadVarInt();
            end = Vec3.Zero;
            for (int i = 0; i < n; i++)
            {
                end = new Vec3(r.ReadDouble(), r.ReadDouble(), r.ReadDouble());
                r.ReadVarInt();
            }
        }
        float yRot = r.ReadFloat(), xRot = r.ReadFloat();
        var e = _bot.Entities.Get(id);
        if (e == null) return;
        Moved(e, end);
        e.YRot = yRot;
        e.XRot = xRot;
    }

    private void OnRotateHead(PacketReader r)
    {
        int id = r.ReadVarInt();
        sbyte head = r.ReadSByte();
        var e = _bot.Entities.Get(id);
        if (e != null) e.HeadYRot = Mth.UnpackDegrees(head);
    }

    private void OnSetEntityMotion(PacketReader r)
    {
        int id = r.ReadVarInt();
        var motion = ReadLpVec3(r);
        if (id == _bot.EntityId) _bot.Body.Velocity = motion;   // knockback, explosions, etc.
        else if (_bot.Entities.Get(id) is { } e) e.Velocity = motion;
    }

    private void Moved(TrackedEntity e, Vec3 pos)
    {
        long dt = _bot.TickCount - e.LastMovedTick;
        var step = pos - e.Position;
        if (dt is >= 1 and <= 10 && step.LengthSqr < 100)
        {
            var inst = step.Scale(1.0 / dt);
            e.Motion = e.Motion.Scale(0.4) + inst.Scale(0.6);
        }
        else if (dt > 10) e.Motion = Vec3.Zero;
        e.Position = pos;
        e.LastMovedTick = _bot.TickCount;
    }

    // ------------------------------------------------------------------ entity data

    /// <summary>ClientboundSetEntityDataPacket: (index ubyte, serializer varint, value)* terminated by 0xff.</summary>
    private void OnSetEntityData(PacketReader r)
    {
        int id = r.ReadVarInt();
        bool self = id == _bot.EntityId;
        var e = self ? null : _bot.Entities.Get(id);
        while (true)
        {
            int index = r.ReadByte();
            if (index == 0xFF) break;
            int serializer = r.ReadVarInt();
            object? value;
            try { value = EntityDataReader.Read(r, serializer); }
            catch (NotSupportedException) { return; }   // an exotic serializer: keep what we have
            catch (UnsupportedComponentException) { return; }

            if (self)
            {
                if (index == 1 && value is int air) _bot.Status.Air = air;
                continue;
            }
            if (e == null) continue;
            switch (index)
            {
                case 0 when value is byte flags: e.SharedFlags = flags; break;
                case 8 when e.IsItem && value is ItemStack st: e.Item = st; break;
                case 8 when value is byte lf: e.LivingFlags = lf; break;   // LivingEntity flags (using an item)
                case 8 when e.TypeName == "area_effect_cloud" && value is float rad: e.Radius = rad; break;   // AreaEffectCloud.DATA_RADIUS
                case 9 when !e.IsItem && value is float hp: e.Health = hp; break;
                // AgeableMob.DATA_BABY_ID (Entity 0-7, LivingEntity 8-14, Mob 15). "creature" mobs are AgeableMobs except
                // the allay (16 = dancing) and the tadpole (a fish)
                case 16 when e.Type?.IsAnimal == true && e.TypeName is not ("allay" or "tadpole") && value is bool baby:
                    e.IsBaby = baby;
                    break;
                case 16 when e.TypeName == "creeper" && value is int swell: e.CreeperSwell = swell; break;
                case 16 when e.TypeName == "blaze" && value is byte bf: e.Charged = (bf & 1) != 0; break;   // Blaze.DATA_FLAGS_ID
                case 16 when e.TypeName == "ghast" && value is bool gc: e.Charged = gc; break;                // Ghast.DATA_IS_CHARGING
                case 17 when e.TypeName == "enderman" && value is bool angry: e.Angry = angry; break;      // EnderMan.DATA_CREEPY
                case 16 when e.TypeName == "ender_dragon" && value is int phase: e.DragonPhase = phase; break; // EnderDragon.DATA_PHASE
                case 18 when e.TypeName == "creeper" && value is bool ignited: e.CreeperIgnited = ignited; break;
            }
        }
    }
}
