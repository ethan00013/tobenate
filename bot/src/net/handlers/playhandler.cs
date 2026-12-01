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
public sealed partial class PlayHandler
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
                _bot.Send(PlayPackets.ChunkBatchReceived(Constants.ChunkBatchRate));
                break;
            case ClientboundPlay.LevelChunkWithLight: OnChunk(p); break;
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
                var spawn = BlockPos.Unpack(r.ReadLong());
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
        // a new player entity: the old one's effects are gone (the server sends no removal for them on death; after a
        // dimension change it sends the ones that are still on again)
        _bot.Status.Effects.Clear();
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
}
