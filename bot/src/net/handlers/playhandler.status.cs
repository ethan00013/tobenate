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

/// <summary>play packets: time, effects, damage and game events.</summary>
public sealed partial class PlayHandler
{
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
        if (id == _bot.EntityId) _bot.Status.Effects[GameData.RegistryName("mob_effect", effect)] = (amp, duration, _bot.TickCount);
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
