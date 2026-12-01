using System.Text.Json;
using Tobenate.Data;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Web;

/// <summary>
/// the blocks around the bot for the dashboard's 3D view: a box of cells centred on the feet, each an index into a
/// palette of block states (name and properties, so the page picks the game's model for it), and the light of every
/// cell (sky and block, as the server sent it). built on the tick thread only while a page is watching, at most every
/// <see cref="Constants.WebBlocksInterval"/> ticks; a box that has not changed keeps its version, so the page is told
/// "same" and sends nothing more than that.
/// </summary>
public sealed class BlockView
{
    private volatile string _json = "{\"ready\":false,\"v\":0}";
    private volatile int _version;
    private long _wantedUntil, _lastBuild = -1;   // (_wantedUntil: written by the web thread, read by the tick thread)
    private ushort[]? _lastCells;
    private byte[]? _lastLight;
    private int[] _lastOrigin = new int[3];

    /// <summary>the latest box, or a short "same" when the page already has this version.</summary>
    public string Json(int have)
    {
        Interlocked.Exchange(ref _wantedUntil, Environment.TickCount64 + Constants.WebBlocksWatchMs);
        return have == _version && have != 0 ? "{\"same\":true,\"v\":" + have + "}" : _json;
    }

    public void Capture(Core.Bot bot)
    {
        if (Environment.TickCount64 > Interlocked.Read(ref _wantedUntil)) return;
        if (_lastBuild >= 0 && bot.TickCount >= _lastBuild && bot.TickCount - _lastBuild < Constants.WebBlocksInterval) return;
        _lastBuild = bot.TickCount;
        try { Build(bot); }
        catch (Exception e) { Log.Warn("[web] block view failed: " + e.Message); }
    }

    private void Build(Core.Bot bot)
    {
        var level = bot.Level;
        var reg = BlockRegistry.Instance;
        int r = Constants.WebBlocksRadius;
        var feet = BlockPos.Of(bot.Body.Pos);
        int ox = feet.X - r, oz = feet.Z - r;
        int oy = Math.Max(level.MinY, feet.Y - Constants.WebBlocksBelow);
        int sx = 2 * r + 1, sz = 2 * r + 1, sy = Math.Max(1, feet.Y + Constants.WebBlocksAbove - oy + 1);
        int n = sx * sy * sz;
        var cells = new ushort[n];
        var light = new byte[n];
        var palette = new List<object> { new object[] { "", "", 0, 0 } };   // index 0: air
        var byState = new Dictionary<int, ushort>();
        for (int y = 0; y < sy; y++)
        for (int z = 0; z < sz; z++)
        {
            int wz = oz + z, wy = oy + y;
            var chunkRow = -1;
            ChunkColumn? chunk = null;
            for (int x = 0; x < sx; x++)
            {
                int wx = ox + x, i = (y * sz + z) * sx + x;
                if (wx >> 4 != chunkRow) { chunkRow = wx >> 4; chunk = level.GetChunk(wx >> 4, wz >> 4); }
                if (chunk == null) continue;
                int sky = chunk.SkyLight(wx, wy, wz), block = chunk.BlockLight(wx, wy, wz);
                light[i] = (byte)(((sky < 0 ? 15 : sky) << 4) | Math.Max(0, block));
                int st = chunk.Get(wx, wy, wz);
                if (st == 0) continue;
                if (!byState.TryGetValue(st, out var idx))
                {
                    var b = GameData.BlockOfState(st);
                    // a fluid block itself (a waterlogged stair is drawn as the stair)
                    var fluid = b.Name is "water" or "bubble_column" ? FluidKind.Water : b.Name == "lava" ? FluidKind.Lava : FluidKind.None;
                    var shape = reg.Shape(st);
                    bool fullCube = shape.Length == 1 && shape[0].MinX <= 0 && shape[0].MinY <= 0 && shape[0].MinZ <= 0
                                    && shape[0].MaxX >= 1 && shape[0].MaxY >= 1 && shape[0].MaxZ >= 1;
                    // flags: 1 hides the faces against it (an opaque full cube), 2 a fluid, 4 water
                    int flags = (fullCube && !b.SeeThrough ? 1 : 0) | (fluid != FluidKind.None ? 2 : 0) | (fluid == FluidKind.Water ? 4 : 0);
                    idx = (ushort)palette.Count;
                    palette.Add(new object[] { b.Name, GameData.StateProps(st), flags, b.MapColor });
                    byState[st] = idx;
                }
                cells[i] = idx;
            }
        }
        // nothing changed (same place, same blocks, same light): keep the version, the page keeps its mesh
        if (_lastCells != null && _lastOrigin[0] == ox && _lastOrigin[1] == oy && _lastOrigin[2] == oz
            && _lastCells.Length == n && SamePalette(byState) && cells.AsSpan().SequenceEqual(_lastCells) && light.AsSpan().SequenceEqual(_lastLight))
            return;
        _lastCells = cells;
        _lastLight = light;
        _lastOrigin = new[] { ox, oy, oz };
        _lastStates = byState;
        var bytes = new byte[n * 2];
        Buffer.BlockCopy(cells, 0, bytes, 0, bytes.Length);   // little endian, as the page reads it
        int v = _version + 1;
        _json = JsonSerializer.Serialize(new
        {
            ready = true,
            v,
            origin = new[] { ox, oy, oz },
            size = new[] { sx, sy, sz },
            palette,
            cells = Convert.ToBase64String(bytes),
            light = Convert.ToBase64String(light),
        });
        _version = v;
    }

    private Dictionary<int, ushort>? _lastStates;
    private bool SamePalette(Dictionary<int, ushort> now)
    {
        if (_lastStates == null || _lastStates.Count != now.Count) return false;
        foreach (var (k, v) in now) if (!_lastStates.TryGetValue(k, out var o) || o != v) return false;
        return true;
    }
}
