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

/// <summary>play packets: chunks, light and block changes.</summary>
public sealed partial class PlayHandler
{
    // ------------------------------------------------------------------ chunks & blocks

    /// <summary>a chunk packet decoded into its column (with light), or why its light could not be read.</summary>
    public sealed record ParsedChunk(ChunkColumn Chunk, string? LightError);

    /// <summary>
    /// decodes ClientboundLevelChunkWithLightPacket. touches nothing of the bot, so it runs on the network thread
    /// (<see cref="Bot"/>); the column's MinY is set when it goes into the level.
    /// </summary>
    public static ParsedChunk ParseChunk(PacketReader r)
    {
        int cx = r.ReadInt(), cz = r.ReadInt();
        int heightmaps = r.ReadVarInt();
        for (int i = 0; i < heightmaps; i++)
        {
            r.ReadVarInt();      // heightmap type
            r.ReadLongArray();
        }
        byte[] data = r.ReadByteArray();
        var chunk = ChunkColumn.Parse(cx, cz, 0, data);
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
            return new ParsedChunk(chunk, null);
        }
        catch (Exception e)
        {
            return new ParsedChunk(chunk, e.Message);
        }
    }

    private void OnChunk(InboundPacket p)
    {
        var parsed = p.Parsed as ParsedChunk ?? ParseChunk(p.Reader());
        var chunk = parsed.Chunk;
        chunk.MinY = _bot.Level.MinY;
        _bot.Level.PutChunk(chunk);
        _bot.Blocks.OnChunkLoaded(chunk);
        Manage.Atlas.NoteChunk(_bot, chunk);
        if (parsed.LightError != null && !_lightWarned)
        {
            Log.Warn($"[chunk] light of {chunk.ChunkX},{chunk.ChunkZ} not read (light levels will be guesses): {parsed.LightError}");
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

    private void OnBlockUpdate(PacketReader r)
    {
        var p = BlockPos.Unpack(r.ReadLong());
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
}
