using Tobenate.Data;
using Tobenate.World;

namespace Tobenate.Manage;

/// <summary>
/// one chunk as the map shows it: per block column the map colour of the top block (MapColor, as the game's own
/// maps pick it), its height and, for water, how deep it is. the shading is worked out when a tile is drawn
/// (<see cref="AtlasWorld"/>), so a column only stores what it saw.
/// </summary>
public sealed class ChunkTile
{
    /// <summary>0xRRGGBB of each column (index z * 16 + x); 0 = nothing with a colour all the way down (the void).</summary>
    public readonly int[] Rgb = new int[256];
    public readonly short[] Height = new short[256];
    public readonly byte[] Depth = new byte[256];
    /// <summary>when a bot last loaded the chunk (unix ms).</summary>
    public long SeenMs;
}

/// <summary>
/// reads the top of a block column the way MapItem.update does: down from the top to the first block with a map
/// colour; water is drawn as water, with its depth counted. a dimension with a ceiling (DimensionType.hasCeiling) is
/// the one change: the game draws noise there, we look under the roof, which is what someone reading the map wants.
/// </summary>
internal static class ColumnScan
{
    private static int[]? _color;
    private static bool[]? _water;
    public static int WaterColor { get; private set; }

    private static void Init()
    {
        int n = BlockRegistry.Instance.StateCount;
        var color = new int[n];
        var water = new bool[n];
        WaterColor = GameData.Block("water")?.MapColor ?? 0;
        for (int st = 0; st < n; st++)
        {
            var b = GameData.BlockOfState(st);
            color[st] = b.MapColor;
            // a block with water in it (the fluid itself, a waterlogged block, kelp and seagrass that are drawn as water)
            water[st] = b.Name is "water" or "bubble_column" || GameData.StateProp(st, "waterlogged") == "true"
                        || b.MapColor != 0 && b.MapColor == WaterColor;
        }
        _water = water;
        _color = color;
    }

    private static int Color(int st) => (uint)st < (uint)_color!.Length ? _color[st] : 0;
    private static bool Water(int st) => (uint)st < (uint)_water!.Length && _water[st];

    /// <summary>scans one column into (colour, height, depth).</summary>
    public static (int Rgb, short Height, byte Depth) Column(ChunkColumn c, bool ceiling, int lx, int lz)
    {
        if (_color == null) Init();
        int minY = c.MinY, y = minY + c.SectionCount * 16 - 1;
        if (ceiling)
        {
            while (y > minY && c.Get(lx, y, lz) == 0) y--;   // the air over the roof
            while (y > minY && c.Get(lx, y, lz) != 0) y--;   // the roof
        }
        int st = c.Get(lx, y, lz);
        while (Color(st) == 0 && y > minY) st = c.Get(lx, --y, lz);
        int rgb = Color(st);
        byte depth = 0;
        if (rgb != 0 && Water(st))
        {
            rgb = WaterColor;
            int d = 1, below = y - 1;
            while (below > minY && d < 255 && Water(c.Get(lx, below, lz))) { d++; below--; }
            depth = (byte)d;
        }
        return (rgb, (short)y, depth);
    }
}
