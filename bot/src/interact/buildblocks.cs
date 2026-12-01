using Tobenate.Ai.Planning;
using Tobenate.Core;
using Tobenate.Data;
using Tobenate.Items;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Interact;

/// <summary>
/// what the bot may build with (pillar up, bridge, wall in), worked out from the game's own data instead of a list:
/// terrain (the blocks of <see cref="Constants.BuildBlockTags"/> and what breaking them drops: stone gives
/// cobblestone) that is a full cube, does nothing when clicked, does not fall and does not hurt. which of them to
/// use, and which to go and get, comes from the planner: the cheapest to obtain, by the time it says it takes.
/// </summary>
public sealed class BuildBlocks
{
    private readonly Bot _bot;
    private readonly Dictionary<string, (double PerBlock, long Tick)> _cost = new();
    private (string? Item, long Tick) _cheapest = (null, long.MinValue);

    public BuildBlocks(Bot bot) => _bot = bot;

    // ------------------------------------------------------------------ what counts, from the data

    private static HashSet<string>? _candidates;

    /// <summary>every item that may be built with.</summary>
    public static HashSet<string> Candidates => _candidates ??= Derive();

    public static bool IsCandidate(string item) => Candidates.Contains(item);

    private static HashSet<string> Derive()
    {
        var reg = BlockRegistry.Instance;
        var items = new HashSet<string>();
        foreach (var b in GameData.BlocksById)
        {
            if (!Constants.BuildBlockTags.Any(t => GameData.Tags.BlockHas(t, b.Name))) continue;
            if (b.Item != null) items.Add(b.Item);
            foreach (var drop in GameData.Loot.BlockDrops(b.Name).Keys) items.Add(drop);
        }

        var set = new HashSet<string>();
        foreach (var item in items)
        {
            var b = GameData.Block(item);   // the block of the same name (cobblestone, cobbled_deepslate...)
            if (b == null || b.Unbreakable || !IsFullCube(reg.Shape(b.DefaultState))) continue;
            if (Placer.IsInteractable(b.Name) || Hazards.Hurts(b.DefaultState)) continue;
            if (Constants.FallingBlocks.Contains(b.Name) || GameData.Tags.BlockHas("falling_blocks", b.Name)) continue;
            set.Add(item);
        }
        return set;
    }

    private static bool IsFullCube(Aabb[] shape) =>
        shape.Length == 1 && shape[0].MinX <= 0.001 && shape[0].MinY <= 0.001 && shape[0].MinZ <= 0.001
        && shape[0].MaxX >= 0.999 && shape[0].MaxY >= 0.999 && shape[0].MaxZ >= 0.999;

    // ------------------------------------------------------------------ what is in the bag

    /// <summary>blocks in the bag that may be built with.</summary>
    public int Count()
    {
        var inv = _bot.Inventory.Inv;
        int n = 0;
        foreach (int s in inv.StorageSlots())
        {
            var st = inv[s];
            if (!st.IsEmpty && s != Inventory.PlayerInventory.Offhand && Candidates.Contains(st.Name)) n += st.Count;
        }
        return n;
    }

    public bool Has => Count() > 0;

    /// <summary>how much a stack is wanted for building: the cheaper a block is to replace, the sooner it goes into the wall.</summary>
    public double Preference(ItemStack s) => -CostPerBlock(s.Name) + s.Count / 64.0;

    // ------------------------------------------------------------------ what to get

    /// <summary>seconds the planner says one more block of this takes to obtain (cached for a while).</summary>
    public double CostPerBlock(string item)
    {
        long now = _bot.TickCount;
        if (_cost.TryGetValue(item, out var c) && now - c.Tick < Constants.BuildCostTtlTicks) return c.PerBlock;
        double per = 0;
        if (_bot.Brain?.Planner is { } planner)
        {
            int n = Constants.BuildProbeCount;
            var node = planner.Plan(item, _bot.Inventory.Inv.Count(item) + n);
            per = node.Possible ? node.Seconds / n : Planner.Never;
        }
        _cost[item] = (per, now);
        return per;
    }

    /// <summary>the block to go and get when a route needs some: the one the planner finds quickest to obtain. null when none is possible.</summary>
    public string? CheapestToGet()
    {
        long now = _bot.TickCount;
        if (now - _cheapest.Tick < Constants.BuildCostTtlTicks && _cheapest.Item != null) return _cheapest.Item;
        string? best = null;
        double bestCost = Planner.Never;
        foreach (var item in Candidates)
        {
            double c = CostPerBlock(item);
            if (c < bestCost) { bestCost = c; best = item; }
        }
        _cheapest = (best, now);
        return best;
    }
}
