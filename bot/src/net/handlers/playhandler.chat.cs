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

/// <summary>play packets: the tab list, the locator bar and chat.</summary>
public sealed partial class PlayHandler
{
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
}
