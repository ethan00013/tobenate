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

/// <summary>handles clientbound packets of the play state. runs on the tick thread.</summary>
public sealed class PlayHandler
{
    private readonly Bot _bot;

    public PlayHandler(Bot bot) => _bot = bot;

    public void Handle(InboundPacket p)
    {
        var r = p.Reader();
        switch (p.Id)
        {
            case ClientboundPlay.Login: OnLogin(r); break;
            case ClientboundPlay.Respawn: OnRespawn(r); break;
            case ClientboundPlay.PlayerPosition: OnPlayerPosition(r); break;
            case ClientboundPlay.PlayerRotation: OnPlayerRotation(r); break;
            case ClientboundPlay.KeepAlive: _bot.Send(PlayPackets.KeepAlive(r.ReadLong())); break;
            case ClientboundPlay.Ping: _bot.Send(PlayPackets.Pong(r.ReadInt())); break;
            case ClientboundPlay.ChunkBatchFinished:
                // vanilla answers every batch with its desired rate; 25 chunks/tick is what an idle client reports
                _bot.Send(PlayPackets.ChunkBatchReceived(25.0f));
                break;
            case ClientboundPlay.LevelChunkWithLight: OnChunk(r); break;
            case ClientboundPlay.ForgetLevelChunk: OnForgetChunk(r); break;
            case ClientboundPlay.LightUpdate: OnLightUpdate(r); break;
            case ClientboundPlay.BlockUpdate: OnBlockUpdate(r); break;
            case ClientboundPlay.SectionBlocksUpdate: OnSectionBlocksUpdate(r); break;
            case ClientboundPlay.AddEntity: OnAddEntity(r); break;
            case ClientboundPlay.RemoveEntities: OnRemoveEntities(r); break;
            case ClientboundPlay.SetEquipment: OnSetEquipment(r); break;
            case ClientboundPlay.InitializeBorder:
            {
                double cx = r.ReadDouble(), cz = r.ReadDouble(), oldSize = r.ReadDouble(), newSize = r.ReadDouble();
                long lerp = r.ReadVarLong();
                _bot.Level.Border.Initialize(cx, cz, oldSize, newSize, lerp);
                Log.Info($"[border] center {cx:F0} {cz:F0} size {newSize:F0}" + (lerp > 0 ? $" (from {oldSize:F0} over {lerp} ticks)" : ""));
                break;
            }
            case ClientboundPlay.SetBorderCenter: _bot.Level.Border.SetCenter(r.ReadDouble(), r.ReadDouble()); break;
            case ClientboundPlay.SetBorderSize: _bot.Level.Border.SetSize(r.ReadDouble()); break;
            case ClientboundPlay.SetBorderLerpSize:
            {
                double from = r.ReadDouble(), to = r.ReadDouble();
                _bot.Level.Border.Lerp(from, to, r.ReadVarLong());
                break;
            }
            case ClientboundPlay.MoveEntityPos: OnMoveEntity(r, hasPos: true, hasRot: false); break;
            case ClientboundPlay.MoveEntityPosRot: OnMoveEntity(r, hasPos: true, hasRot: true); break;
            case ClientboundPlay.MoveEntityRot: OnMoveEntityRot(r); break;
            case ClientboundPlay.TeleportEntity: OnTeleportEntity(r); break;
            case ClientboundPlay.EntityPositionSync: OnEntityPositionSync(r); break;
            case ClientboundPlay.RotateHead: OnRotateHead(r); break;
            case ClientboundPlay.SetEntityMotion: OnSetEntityMotion(r); break;
            case ClientboundPlay.PlayerInfoUpdate: OnPlayerInfoUpdate(r); break;
            case ClientboundPlay.PlayerInfoRemove: OnPlayerInfoRemove(r); break;
            case ClientboundPlay.Waypoint: OnWaypoint(r); break;
            case ClientboundPlay.SystemChat: OnSystemChat(r); break;
            case ClientboundPlay.PlayerChat: OnPlayerChat(r); break;
            case ClientboundPlay.DisguisedChat: OnDisguisedChat(r); break;
            case ClientboundPlay.SetHealth: OnSetHealth(r); break;
            case ClientboundPlay.ContainerSetContent: OnContainerSetContent(r); break;
            case ClientboundPlay.ContainerSetSlot: OnContainerSetSlot(r); break;
            case ClientboundPlay.SetCursorItem:
                if (TryReadItem(r, "cursor") is { } cursor) _bot.Inventory.OnSetCursor(cursor);
                break;
            case ClientboundPlay.SetPlayerInventory:
            {
                int slot = r.ReadVarInt();
                if (TryReadItem(r, "inventory slot " + slot) is { } item) _bot.Inventory.OnSetPlayerInventory(slot, item);
                break;
            }
            case ClientboundPlay.SetHeldSlot: _bot.Inventory.OnHeldSlot(r.ReadVarInt()); break;
            case ClientboundPlay.OpenScreen: OnOpenScreen(r); break;
            case ClientboundPlay.ContainerClose: _bot.Inventory.OnContainerClose(r.ReadVarInt()); break;
            case ClientboundPlay.ContainerSetData:
            {
                int id = r.ReadVarInt();
                int prop = r.ReadShort();
                int value = r.ReadShort();
                _bot.Inventory.OnContainerData(id, prop, value);
                break;
            }
            case ClientboundPlay.SetEntityData: OnSetEntityData(r); break;
            case ClientboundPlay.SetTime: OnSetTime(r); break;
            case ClientboundPlay.TakeItemEntity: OnTakeItem(r); break;
            case ClientboundPlay.DamageEvent: OnDamageEvent(r); break;
            case ClientboundPlay.UpdateMobEffect: OnUpdateMobEffect(r); break;
            case ClientboundPlay.RemoveMobEffect: OnRemoveMobEffect(r); break;
            case ClientboundPlay.GameEvent: OnGameEvent(r); break;
            case ClientboundPlay.BlockChangedAck: _bot.Placer.OnAck(r.ReadVarInt()); break;
            case ClientboundPlay.Animate:
            {
                int id = r.ReadVarInt();
                int action = r.ReadByte();
                if (action is 0 or 3 && _bot.Entities.Get(id) is { } swinger) swinger.LastSwingTick = _bot.TickCount;   // swing main / off hand
                break;
            }
            case ClientboundPlay.Cooldown:
            {
                // an item cooldown group: "minecraft:shield" after an axe hit disabled it
                string group = r.ReadString();
                int ticks = r.ReadVarInt();
                _bot.Items.SetCooldown(group, ticks);
                break;
            }
            case ClientboundPlay.SetDefaultSpawnPosition:
            {
                // LevelData.RespawnData: GlobalPos (dimension key, block pos), yaw, pitch
                string dim = r.ReadString();
                var spawn = UnpackBlockPos(r.ReadLong());
                _bot.SpawnProtection.SetSpawn(dim, spawn);
                Log.Info($"[spawn] world spawn {spawn} in {dim}");
                break;
            }
            case ClientboundPlay.EntityEvent:
            {
                int id = r.ReadInt();
                int ev = r.ReadByte();
                if (ev == 18 && _bot.Entities.Get(id) is { } loved) loved.LoveTick = _bot.TickCount;   // EntityEvent.IN_LOVE_HEARTS
                // EntityEvent.PERMISSION_LEVEL_ALL (24) .. PERMISSION_LEVEL_OWNERS (28): our op level
                if (id == _bot.EntityId && ev is >= 24 and <= 28)
                {
                    _bot.SpawnProtection.PermissionLevel = ev - 24;
                    Log.Info($"[spawn] op level {ev - 24}" + (ev > 24 ? " (spawn protection does not apply)" : ""));
                }
                break;
            }
            case ClientboundPlay.Disconnect:
                _bot.Disconnect("kicked: " + TextComponent.ToPlain(NbtReader.ReadNetwork(r)));
                break;
            case ClientboundPlay.StartConfiguration:
                _bot.Send(PlayPackets.ConfigurationAcknowledged());
                _bot.ResetWorldState();
                Log.Info("server restarted configuration");
                break;
            default:
                break;   // everything else (sounds, particles, scoreboard, inventory...) is irrelevant to this bot
        }
    }

    // ------------------------------------------------------------------ login / world

    private void OnLogin(PacketReader r)
    {
        int playerId = r.ReadInt();
        r.ReadBool();                       // hardcore
        int levels = r.ReadVarInt();
        for (int i = 0; i < levels; i++) r.ReadString();
        r.ReadVarInt();                     // max players
        int chunkRadius = r.ReadVarInt();
        r.ReadVarInt();                     // simulation distance
        r.ReadBool(); r.ReadBool(); r.ReadBool();   // reduced debug info, show death screen, limited crafting
        // CommonPlayerSpawnInfo
        int dimensionType = r.ReadVarInt();
        string dimension = r.ReadString();

        _bot.EntityId = playerId;
        _bot.Entities.SelfId = playerId;
        _bot.Level.SetDimension(dimension);
        _bot.Blocks.SetDimension(dimension);
        _bot.Memory.Dimension = Ai.Memory.WorldMemory.ShortDim(dimension);
        _bot.Send(PlayPackets.ClientInformation(_bot.Config.Language, _bot.Config.ViewDistance));
        Log.Info($"joined world: entity id {playerId}, dimension {dimension} (type {dimensionType}), chunk radius {chunkRadius}");
    }

    private void OnRespawn(PacketReader r)
    {
        int dimensionType = r.ReadVarInt();
        string dimension = r.ReadString();
        if (dimension != _bot.Level.DimensionName)
        {
            _bot.Level.SetDimension(dimension);
            _bot.Blocks.SetDimension(dimension);
            _bot.OnDimensionChanged(dimension);
        }
        _bot.Status.Dead = false;
        _bot.Entities.Clear();
        _bot.Loaded = false;
        _bot.Movement.Reset();
        _bot.Body.Velocity = Vec3.Zero;
        Log.Info($"respawned in {dimension}");
    }

    private void OnPlayerPosition(PacketReader r)
    {
        int id = r.ReadVarInt();
        var pos = new Vec3(r.ReadDouble(), r.ReadDouble(), r.ReadDouble());
        var delta = new Vec3(r.ReadDouble(), r.ReadDouble(), r.ReadDouble());
        float yRot = r.ReadFloat(), xRot = r.ReadFloat();
        int rel = r.ReadInt();
        bool Is(int bit) => (rel & (1 << bit)) != 0;

        var b = _bot.Body;
        // PositionMoveRotation.calculateAbsolute
        var newPos = new Vec3(
            (Is(0) ? b.Pos.X : 0) + pos.X, (Is(1) ? b.Pos.Y : 0) + pos.Y, (Is(2) ? b.Pos.Z : 0) + pos.Z);
        float newYRot = (Is(3) ? b.YRot : 0f) + yRot;
        float newXRot = Mth.Clamp((Is(4) ? b.XRot : 0f) + xRot, -90f, 90f);
        var newVel = new Vec3(
            (Is(5) ? b.Velocity.X : 0) + delta.X, (Is(6) ? b.Velocity.Y : 0) + delta.Y, (Is(7) ? b.Velocity.Z : 0) + delta.Z);

        b.Pos = newPos;
        b.Velocity = newVel;
        b.YRot = newYRot;
        b.XRot = newXRot;
        _bot.Send(PlayPackets.AcceptTeleportation(id, b.Pos.X, b.Pos.Y, b.Pos.Z, b.YRot, b.XRot));

        if (!_bot.Spawned)
        {
            _bot.Spawned = true;
            Log.Info($"spawned at {b.Pos}");
        }
    }

    private void OnPlayerRotation(PacketReader r)
    {
        float yRot = r.ReadFloat();
        bool relY = r.ReadBool();
        float xRot = r.ReadFloat();
        bool relX = r.ReadBool();
        var b = _bot.Body;
        b.YRot = (relY ? b.YRot : 0f) + yRot;
        b.XRot = Mth.Clamp((relX ? b.XRot : 0f) + xRot, -90f, 90f);
        _bot.Send(PlayPackets.MoveRot(b.YRot, b.XRot, false, false));
    }

    private (Guid From, float Before, long Tick)? _pendingHit;

    private void OnSetHealth(PacketReader r)
    {
        float health = r.ReadFloat();
        int food = r.ReadVarInt();
        float saturation = r.ReadFloat();
        var st = _bot.Status;
        _bot.Physics.FoodLevel = food;
        if (health < st.Health - 0.01f) st.LastDamagedTick = _bot.TickCount;
        if (_pendingHit is { } ph && _bot.TickCount - ph.Tick <= 3 && health < ph.Before - 0.01f)
        {
            var me = Ai.Pvp.FightModel.Of(_bot.Inventory.Inv, ph.Before);
            Manage.Coordinator.NoteHit(ph.From, Ai.Pvp.FightModel.RawDamage(ph.Before - Math.Max(0, health), me.Armor, me.Toughness));
            _pendingHit = null;
        }
        st.LastHealth = st.Health;
        st.Health = health;
        st.Food = food;
        st.Saturation = saturation;
        if (health <= 0f && !st.Dead)
        {
            st.Dead = true;
            st.DeathCount++;
            Log.Info($"died at {_bot.Body.Pos} (last damage: {st.LastDamageType}), respawning");
            _bot.OnDeath();
            _bot.ScheduleRespawn();
        }
        else if (health > 0f) st.Dead = false;
    }

    // ------------------------------------------------------------------ chunks & blocks

    private void OnChunk(PacketReader r)
    {
        int cx = r.ReadInt(), cz = r.ReadInt();
        int heightmaps = r.ReadVarInt();
        for (int i = 0; i < heightmaps; i++)
        {
            r.ReadVarInt();      // heightmap type
            r.ReadLongArray();
        }
        byte[] data = r.ReadByteArray();
        var chunk = ChunkColumn.Parse(cx, cz, _bot.Level.MinY, data);
        _bot.Level.PutChunk(chunk);
        _bot.Blocks.OnChunkLoaded(chunk);
        Manage.Atlas.NoteChunk(_bot, chunk);
        // light: after the block entities. a misread costs only light (mob spawn checks), never the chunk
        try
        {
            int bes = r.ReadVarInt();
            for (int i = 0; i < bes; i++)
            {
                r.ReadByte(); r.ReadShort(); r.ReadVarInt();   // packed xz, y, type
                Nbt.NbtReader.ReadNetwork(r);
            }
            ReadLight(r, chunk);
        }
        catch (Exception e)
        {
            if (!_lightWarned) Log.Warn($"[chunk] light of {cx},{cz} not read (light levels will be guesses): {e.Message}");
            _lightWarned = true;
        }
    }

    private bool _lightWarned;

    private void OnLightUpdate(PacketReader r)
    {
        int cx = r.ReadVarInt(), cz = r.ReadVarInt();
        if (_bot.Level.GetChunk(cx, cz) is { } chunk) ReadLight(r, chunk);
    }

    /// <summary>ClientboundLightUpdatePacketData: four bitsets (as byte arrays), then the sky and block nibble arrays.</summary>
    private static void ReadLight(PacketReader r, World.ChunkColumn chunk)
    {
        byte[] skyMask = r.ReadByteArray(), blockMask = r.ReadByteArray(), emptySky = r.ReadByteArray(), emptyBlock = r.ReadByteArray();
        static bool Bit(byte[] m, int i) => i >> 3 < m.Length && (m[i >> 3] >> (i & 7) & 1) != 0;
        int sections = chunk.SectionCount + 2;
        for (int pass = 0; pass < 2; pass++)
        {
            bool sky = pass == 0;
            var mask = sky ? skyMask : blockMask;
            var empty = sky ? emptySky : emptyBlock;
            int n = r.ReadVarInt();
            int next = 0;
            for (int k = 0; k < n; k++)
            {
                var data = r.ReadByteArray();
                while (next < sections && !Bit(mask, next)) next++;
                chunk.SetLight(sky, next++, data);
            }
            for (int i = 0; i < sections; i++) if (Bit(empty, i)) chunk.SetLight(sky, i, null);
        }
    }

    private void OnForgetChunk(PacketReader r)
    {
        long packed = r.ReadLong();   // ChunkPos: x in the low 32 bits, z in the high 32 bits
        _bot.Level.RemoveChunk((int)packed, (int)(packed >> 32));
        _bot.Blocks.OnChunkUnloaded((int)packed, (int)(packed >> 32));
    }

    /// <summary>BlockPos packing: x 26 bits | z 26 bits | y 12 bits (all signed).</summary>
    private static BlockPos UnpackBlockPos(long pos) =>
        new((int)(pos >> 38), (int)(pos << 52 >> 52), (int)(pos << 26 >> 38));

    private void OnBlockUpdate(PacketReader r)
    {
        var p = UnpackBlockPos(r.ReadLong());
        int state = r.ReadVarInt();
        if (!_bot.Placer.ServerSays(p, state)) _bot.SetBlockLocal(p.X, p.Y, p.Z, state);
    }

    private void OnSectionBlocksUpdate(PacketReader r)
    {
        long sp = r.ReadLong();
        // SectionPos packing: x 22 bits | z 22 bits | y 20 bits (all signed)
        int sx = (int)(sp >> 42), sy = (int)(sp << 44 >> 44), sz = (int)(sp << 22 >> 42);
        int count = r.ReadVarInt();
        for (int i = 0; i < count; i++)
        {
            long packed = r.ReadVarLong();
            int local = (int)(packed & 4095L);
            int state = (int)(packed >>> 12);
            int lx = (local >> 8) & 15, lz = (local >> 4) & 15, ly = local & 15;
            var at = new BlockPos(sx * 16 + lx, sy * 16 + ly, sz * 16 + lz);
            if (!_bot.Placer.ServerSays(at, state)) _bot.SetBlockLocal(at.X, at.Y, at.Z, state);
        }
    }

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

    // ------------------------------------------------------------------ tab list

    private void OnPlayerInfoUpdate(PacketReader r)
    {
        // action set: fixed bitset over the 8 Action enum values
        var actions = r.ReadFixedBitSet(8);
        int count = r.ReadVarInt();
        for (int i = 0; i < count; i++)
        {
            var uuid = r.ReadUuid();
            string? name = null;
            int gameMode = 0, latency = 0;

            if (actions[0])   // ADD_PLAYER: name + profile properties
            {
                name = r.ReadString();
                int props = r.ReadVarInt();
                for (int k = 0; k < props; k++)
                {
                    r.ReadString(); r.ReadString();
                    if (r.ReadBool()) r.ReadString();
                }
            }
            if (actions[1] && r.ReadBool())   // INITIALIZE_CHAT: session id + public key data
            {
                r.ReadUuid(); r.ReadLong(); r.ReadByteArray(); r.ReadByteArray();
            }
            if (actions[2]) gameMode = r.ReadVarInt();
            if (actions[3]) r.ReadBool();                       // listed
            if (actions[4]) latency = r.ReadVarInt();
            if (actions[5] && r.ReadBool()) NbtReader.ReadNetwork(r);   // display name
            if (actions[6]) r.ReadVarInt();                     // list order
            if (actions[7]) r.ReadBool();                       // show hat

            if (name != null)
            {
                _bot.Players.Add(new PlayerInfo(uuid, name) { GameMode = gameMode, Latency = latency });
            }
            else if (_bot.Players.Get(uuid) is { } existing)
            {
                if (actions[2]) existing.GameMode = gameMode;
                if (actions[4]) existing.Latency = latency;
            }
        }
    }

    private void OnPlayerInfoRemove(PacketReader r)
    {
        int n = r.ReadVarInt();
        for (int i = 0; i < n; i++) _bot.Players.Remove(r.ReadUuid());
    }

    // ------------------------------------------------------------------ locator bar

    /// <summary>
    /// ClientboundTrackedWaypointPacket: operation (0 track, 1 untrack, 2 update), then the waypoint: identifier (bool, then
    /// uuid when true else a name), icon (style string, optional rgb as 3 bytes), type, and the type's data.
    /// </summary>
    private void OnWaypoint(PacketReader r)
    {
        int op = r.ReadVarInt();
        Guid? id = null;
        if (r.ReadBool()) id = r.ReadUuid(); else r.ReadString();   // named waypoints come from commands, not players
        r.ReadString();                     // icon style
        if (r.ReadBool()) r.ReadBytes(3);   // icon colour
        int type = r.ReadVarInt();          // 0 empty, 1 block position, 2 chunk, 3 azimuth
        if (id is not { } uuid) return;

        if (op == 1) { _bot.Entities.Locators.Remove(uuid); return; }
        long now = _bot.TickCount;
        switch (type)
        {
            case 1:
            {
                int x = r.ReadVarInt(), y = r.ReadVarInt(), z = r.ReadVarInt();
                _bot.Entities.Locators[uuid] = Locator.AtBlock(new Vec3(x + 0.5, y, z + 0.5), now);
                break;
            }
            case 2:
            {
                int cx = r.ReadVarInt(), cz = r.ReadVarInt();
                _bot.Entities.Locators[uuid] = Locator.AtChunk(cx, cz, _bot.Body.Pos.Y, now);
                break;
            }
            case 3:
                _bot.Entities.Locators[uuid] = Locator.Bearing(r.ReadFloat(), now);
                break;
        }
    }

    // ------------------------------------------------------------------ chat

    private void OnSystemChat(PacketReader r)
    {
        string text = TextComponent.ToPlain(NbtReader.ReadNetwork(r));
        bool overlay = r.ReadBool();
        if (overlay)
        {
            // action bar. "build.spawn_protection" (with "x, y, z") = the server refused a block in spawn protection
            if (text.StartsWith("build.spawn_protection") || text.StartsWith("Cannot place block or interact with spawn"))
            {
                var nums = System.Text.RegularExpressions.Regex.Matches(text, @"-?\d+").Select(m => int.Parse(m.Value)).ToArray();
                if (nums.Length >= 3) _bot.SpawnProtection.OnRefused(new BlockPos(nums[^3], nums[^2], nums[^1]));
            }
            return;
        }
        _bot.Chat.OnMessage(new ChatMessage(null, text, IsSystem: true));
    }

    private void OnPlayerChat(PacketReader r)
    {
        r.ReadVarInt();                       // global index
        var sender = r.ReadUuid();
        r.ReadVarInt();                       // index
        if (r.ReadBool())                     // optional signature (256 bytes)
        {
            r.Skip(256);
            _bot.Chat.OnSignedMessage();
        }
        string content = r.ReadString();      // SignedMessageBody.Packed.content; the rest is not needed
        string name = _bot.Players.Get(sender)?.Name ?? sender.ToString()[..8];
        _bot.Chat.OnMessage(new ChatMessage(name, content, IsSystem: false));
    }

    private void OnDisguisedChat(PacketReader r)
    {
        string text = TextComponent.ToPlain(NbtReader.ReadNetwork(r));
        _bot.Chat.OnMessage(new ChatMessage(null, text, IsSystem: true));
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
        e.LastPosition = e.Position;
        e.Position = pos;
        e.LastMovedTick = _bot.TickCount;
    }

    // ------------------------------------------------------------------ inventory

    private void OnContainerSetContent(PacketReader r)
    {
        int id = r.ReadVarInt();
        int state = r.ReadVarInt();
        int n = r.ReadVarInt();
        var items = new List<ItemStack>(n);
        try
        {
            for (int i = 0; i < n; i++) items.Add(ItemStackReader.Read(r));
        }
        catch (UnsupportedComponentException ex)
        {
            Log.Warn($"container {id}: slot {items.Count} has an item with component {ex.Component} we cannot decode; " +
                     "later slots of this update keep what we had");
            int known = items.Count;
            while (items.Count < n) items.Add(ItemStack.Empty);
            _bot.Inventory.OnSetContent(id, state, items, null, known);
            return;
        }
        var carried = ItemStackReader.Read(r);
        _bot.Inventory.OnSetContent(id, state, items, carried);
    }

    private void OnContainerSetSlot(PacketReader r)
    {
        int id = r.ReadVarInt();
        int state = r.ReadVarInt();
        int slot = r.ReadShort();
        ItemStack item;
        try { item = ItemStackReader.Read(r); }
        catch (UnsupportedComponentException ex)
        {
            Log.Warn($"slot {slot}: undecodable component {ex.Component}");
            return;
        }
        _bot.Inventory.OnSetSlot(id, state, slot, item);
    }

    /// <summary>an item, or null (logged) when it has a component we cannot decode: the slot then keeps what it had.</summary>
    private static ItemStack? TryReadItem(PacketReader r, string what)
    {
        try { return ItemStackReader.Read(r); }
        catch (UnsupportedComponentException ex)
        {
            Log.Warn($"{what}: undecodable component {ex.Component}");
            return null;
        }
    }

    private void OnOpenScreen(PacketReader r)
    {
        int id = r.ReadVarInt();
        int menu = r.ReadVarInt();
        string title = TextComponent.ToPlain(NbtReader.ReadNetwork(r));
        _bot.Inventory.OnOpenScreen(id, GameData.RegistryName("menu", menu), title);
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
                case 8 when value is byte lf: e.LivingFlags = lf; break;
                case 8 when e.TypeName == "area_effect_cloud" && value is float rad: e.Radius = rad; break;   // AreaEffectCloud.DATA_RADIUS   // LivingEntity flags (using an item)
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

    // ------------------------------------------------------------------ status

    private void OnSetTime(PacketReader r)
    {
        _bot.Status.GameTime = r.ReadLong();
        int n = r.ReadVarInt();
        for (int i = 0; i < n; i++)
        {
            // ClockNetworkState(totalTicks, partialTick, rate), only sent when a clock changes (time set, gamerule)
            int clock = r.ReadVarInt();
            long total = r.ReadVarLong();
            float partial = r.ReadFloat(), rate = r.ReadFloat();
            string name = SyncedRegistries.Name("world_clock", clock);
            if (name.EndsWith("overworld") || n == 1) _bot.Status.SetDayClock(total, partial, rate);
        }
    }

    private void OnTakeItem(PacketReader r)
    {
        int item = r.ReadVarInt();
        int player = r.ReadVarInt();
        int amount = r.ReadVarInt();
        if (player == _bot.EntityId && _bot.Entities.Get(item) is { } e)
            Log.Debug($"picked up {amount}x {e.Item.Name}");
    }

    private void OnDamageEvent(PacketReader r)
    {
        int id = r.ReadVarInt();
        int type = r.ReadVarInt();
        int cause = r.ReadVarInt() - 1;
        r.ReadVarInt();
        if (r.ReadBool()) { r.ReadDouble(); r.ReadDouble(); r.ReadDouble(); }
        if (id == _bot.EntityId)
        {
            _bot.Status.LastDamagedTick = _bot.TickCount;
            _bot.Status.LastDamageSourceEntity = cause;
            _bot.Status.LastDamageType = SyncedRegistries.Name("damage_type", type);
            var src = cause >= 0 ? _bot.Entities.Get(cause) : null;
            // a melee hit from a player: the health update that follows says how hard they really hit
            _pendingHit = src is { IsPlayer: true } && _bot.Status.LastDamageType == "player_attack" && !_bot.Items.ShieldEffective
                ? (src.Uuid, _bot.Status.Health, _bot.TickCount) : null;
            Log.Combat((_bot.Items.ShieldEffective ? "hit through the shield: " : "hurt: ") +
                       $"{_bot.Status.LastDamageType} from {(src == null ? "nothing" : _bot.Entities.NameOf(src))}" +
                       $" hp {_bot.Status.Health:F0} at {_bot.Body.Pos}");
        }
        else if (_bot.Entities.Get(id) is { } e) e.LastHurtTick = _bot.TickCount;
    }

    private void OnUpdateMobEffect(PacketReader r)
    {
        int id = r.ReadVarInt();
        int effect = r.ReadVarInt();
        int amp = r.ReadVarInt();
        int duration = r.ReadVarInt();
        if (id == _bot.EntityId) _bot.Status.Effects[GameData.RegistryName("mob_effect", effect)] = (amp, duration);
    }

    private void OnRemoveMobEffect(PacketReader r)
    {
        int id = r.ReadVarInt();
        int effect = r.ReadVarInt();
        if (id == _bot.EntityId) _bot.Status.Effects.Remove(GameData.RegistryName("mob_effect", effect));
    }

    private void OnGameEvent(PacketReader r)
    {
        int ev = r.ReadByte();
        float param = r.ReadFloat();
        if (ev == 3) _bot.Status.GameMode = (int)param;   // CHANGE_GAME_MODE
    }
}
