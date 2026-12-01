using System.Text.Json;

namespace Tobenate.World;

/// <summary>
/// block state properties (a door's <c>open</c> / <c>facing</c> / <c>half</c>, a ladder's <c>facing</c>...), from
/// <c>data/blockprops.json</c> (made by <c>tools/blockprops</c> from the server's block report). a block's states are
/// numbered from its first state id over its properties in name order, the last one varying fastest
/// (StateDefinition), so a state's values are its offset from the first state in mixed radix.
/// </summary>
public static class BlockProps
{
    private sealed record Def(int First, string[] Names, string[][] Values);

    private static readonly Dictionary<string, Def> Blocks = new();

    public static void Load(string path)
    {
        if (!File.Exists(path))
        {
            // without it no door's facing or open state is known: paths never go through a door
            Util.Log.Warn($"{path} is missing: doors and gates will be treated as walls (make it with tools/blockprops)");
            return;
        }
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var b in doc.RootElement.GetProperty("blocks").EnumerateObject())
        {
            int first = b.Value[0].GetInt32();
            var props = b.Value[1].EnumerateArray().ToList();
            Blocks[b.Name] = new Def(first,
                props.Select(p => p[0].GetString()!).ToArray(),
                props.Select(p => p[1].EnumerateArray().Select(v => v.GetString()!).ToArray()).ToArray());
        }
    }

    public static int Count => Blocks.Count;

    /// <summary>the value of a property of this state ("true", "north", ...), or null when the block has no such property.</summary>
    public static string? Get(int state, string prop)
    {
        if (!Blocks.TryGetValue(Data.GameData.BlockName(state), out var d)) return null;
        int i = state - d.First;
        if (i < 0) return null;
        for (int p = d.Names.Length - 1; p >= 0; p--)
        {
            var vals = d.Values[p];
            if (d.Names[p] == prop) return vals[i % vals.Length];
            i /= vals.Length;
        }
        return null;
    }

    public static bool Is(int state, string prop, string value) => Get(state, prop) == value;

    /// <summary>a horizontal "facing" as a step (north = 0,-1 ...), or (0,0).</summary>
    public static (int X, int Z) Facing(int state) => Get(state, "facing") switch
    {
        "north" => (0, -1),
        "south" => (0, 1),
        "west" => (-1, 0),
        "east" => (1, 0),
        _ => (0, 0),
    };
}
