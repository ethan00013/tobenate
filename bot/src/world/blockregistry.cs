using System.Text.Json;
using Tobenate.Util;

namespace Tobenate.World;

public readonly record struct BlockInfo(string Name, float Friction, float SpeedFactor, float JumpFactor);

public enum FluidKind : byte { None = 0, Water = 1, Lava = 2, Other = 3 }

/// <summary>
/// block state data (collision shapes, friction, fluids) dumped from the real 26.3 game by tools/blockdump
/// into data/blocks.json. state ids match the ids the server sends in chunks and block updates.
/// </summary>
public sealed class BlockRegistry
{
    private static readonly Aabb[] NoShape = Array.Empty<Aabb>();

    private readonly Aabb[][] _shapes;
    private readonly int[] _stateShape;
    private readonly int[] _stateBlock;
    private readonly byte[] _fluidKind;
    private readonly byte[] _fluidAmount;
    private readonly byte[] _flags;
    private readonly BlockInfo[] _blocks;

    public int StateCount { get; }
    public string Version { get; }

    public static BlockRegistry Instance { get; private set; } = null!;

    private BlockRegistry(JsonElement root)
    {
        Version = root.GetProperty("version").GetString() ?? "?";
        StateCount = root.GetProperty("stateCount").GetInt32();

        var shapes = root.GetProperty("shapes");
        _shapes = new Aabb[shapes.GetArrayLength()][];
        int si = 0;
        foreach (var shape in shapes.EnumerateArray())
        {
            var boxes = new List<Aabb>();
            foreach (var b in shape.EnumerateArray())
            {
                double[] v = b.EnumerateArray().Select(e => e.GetDouble()).ToArray();
                boxes.Add(new Aabb(v[0], v[1], v[2], v[3], v[4], v[5]));
            }
            _shapes[si++] = boxes.ToArray();
        }

        var blocks = root.GetProperty("blocks");
        _blocks = new BlockInfo[blocks.GetArrayLength()];
        int bi = 0;
        foreach (var b in blocks.EnumerateArray())
            _blocks[bi++] = new BlockInfo(b.GetProperty("name").GetString()!, b.GetProperty("friction").GetSingle(),
                b.GetProperty("speed").GetSingle(), b.GetProperty("jump").GetSingle());

        _stateShape = ReadInts(root.GetProperty("stateShape"));
        _stateBlock = ReadInts(root.GetProperty("stateBlock"));
        _fluidKind = ReadBytes(root.GetProperty("fluidKind"));
        _fluidAmount = ReadBytes(root.GetProperty("fluidAmount"));
        _flags = ReadBytes(root.GetProperty("flags"));
    }

    private static int[] ReadInts(JsonElement e) => e.EnumerateArray().Select(x => x.GetInt32()).ToArray();
    private static byte[] ReadBytes(JsonElement e) => e.EnumerateArray().Select(x => (byte)x.GetInt32()).ToArray();

    public static void Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Instance = new BlockRegistry(doc.RootElement);
    }

    private bool Valid(int s) => (uint)s < (uint)StateCount;

    public Aabb[] Shape(int state) => Valid(state) ? _shapes[_stateShape[state]] : NoShape;
    public BlockInfo Block(int state) => Valid(state) ? _blocks[_stateBlock[state]] : _blocks[0];
    public FluidKind Fluid(int state) => Valid(state) ? (FluidKind)_fluidKind[state] : FluidKind.None;
    public int FluidAmount(int state) => Valid(state) ? _fluidAmount[state] : 0;
    public bool FluidFalling(int state) => Valid(state) && (_flags[state] & 1) != 0;
    public bool IsAir(int state) => !Valid(state) || (_flags[state] & 2) != 0;
    public bool IsClimbable(int state) => Valid(state) && (_flags[state] & 4) != 0;
}
