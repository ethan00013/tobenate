using Tobenate.Core;
using Tobenate.Data;
using Tobenate.Interact;
using Tobenate.Inventory;
using Tobenate.Items;
using Tobenate.Pathing;

namespace Tobenate.Ai;

/// <summary>
/// what the bot knows about its own stuff and about the game's items: tools and their tiers, food and how good it
/// is, what counts as junk, which blocks generate naturally (worth searching for).
/// </summary>
public sealed class Knowledge
{
    private readonly Bot _bot;
    public Knowledge(Bot bot) => _bot = bot;

    private PlayerInventory Inv => _bot.Inventory.Inv;

    // ------------------------------------------------------------------ tools

    /// <summary>best tool of a kind we carry (pickaxe, axe, shovel, sword), or null.</summary>
    public ItemStack? BestTool(string kind)
    {
        ItemStack? best = null;
        foreach (int s in Inv.StorageSlots())
        {
            var st = Inv[s];
            if (st.Info?.ToolKind != kind || st.WornOut) continue;
            if (best == null || st.Info.Tier > best.Info!.Tier) best = st;
        }
        return best;
    }


    /// <summary>the tool kind that mines a block fastest (from the mineable/* tags).</summary>
    public static string? ToolKindFor(string block)
    {
        foreach (var k in ItemInfo.ToolKinds)
            if (GameData.Tags.BlockHas("mineable/" + k, block)) return k;
        return null;
    }

    /// <summary>lowest tier (0 wood .. 4 diamond) of the right tool kind that harvests the block, or -1 if any/no tool works.</summary>
    public static int MinTierFor(BlockData block)
    {
        if (!block.NeedsTool) return -1;
        var kind = ToolKindFor(block.Name);
        if (kind == null) return -1;
        foreach (var tool in Tiers.Ladder(kind))
            if (GameData.Item(tool)?.Tool is { } t && t.CorrectFor(block.Name)) return Tiers.Of(tool);
        return 99;
    }

    public bool CanHarvest(BlockData block)
    {
        if (!block.NeedsTool) return true;
        foreach (int s in Inv.StorageSlots())
            if (MiningSpeed.CanHarvest(Inv[s].Info, block) && !Inv[s].WornOut) return true;
        return false;
    }

    /// <summary>the tool item names of a kind from wood to diamond (netherite is an upgrade, not a craft).</summary>
    public static IEnumerable<string> ToolLadder(string kind) => Tiers.Ladder(kind).Where(n => Tiers.Of(n) < Tiers.Materials.Count - 1);

    // ------------------------------------------------------------------ food

    /// <summary>how much we like eating this (0 = never). raw chicken / rotten flesh / spider eyes are emergency only.</summary>
    public static double FoodValue(ItemInfo? info, bool starving)
    {
        if (info?.Food == null) return 0;
        string n = info.Name;
        if (Constants.NeverEat.Contains(n)) return 0;
        if (Constants.SaveFood.Contains(n)) return starving ? 1 : 0.1;
        double v = info.Food.Nutrition + info.Food.Saturation * 0.6;
        if (Constants.EmergencyFood.Contains(n)) v = starving ? v * 0.3 : 0;
        if (info.Food.HasEffects && n != "honey_bottle") v *= 0.5;
        return v;
    }

    public ItemStack? BestFood(bool starving)
    {
        ItemStack? best = null;
        double bv = 0;
        foreach (int s in Inv.StorageSlots())
        {
            if (s == PlayerInventory.Offhand) continue;   // (hold cannot take it from there: eating would stall)
            var st = Inv[s];
            double v = FoodValue(st.Info, starving);
            if (v > bv) { bv = v; best = st; }
        }
        return best;
    }

    /// <summary>total hunger points of food we carry; raw meat counts as what it gives once cooked, halved.</summary>
    public int FoodPoints()
    {
        int n = 0;
        foreach (int s in Inv.StorageSlots())
        {
            var st = Inv[s];
            if (st.IsEmpty) continue;
            if (FoodValue(st.Info, false) > 0) n += st.Info!.Food!.Nutrition * st.Count;
            else if (Cookable.TryGetValue(st.Name, out var cooked) && GameData.Item(cooked)?.Food is { } f) n += f.Nutrition * st.Count / 2;
        }
        return n;
    }

    private static Dictionary<string, string>? _cookable;
    /// <summary>food a furnace makes better (raw meat to cooked, potato to baked): from the smelting recipes.</summary>
    public static IReadOnlyDictionary<string, string> Cookable => _cookable ??= GameData.Recipes
        .Where(r => r.IsSmelting && r.Input is { Length: 1 } && GameData.Item(r.Result)?.Food is { } f
                    && GameData.Item(r.Input[0])?.Food is { } raw && f.Nutrition > raw.Nutrition)
        .GroupBy(r => r.Input![0]).ToDictionary(g => g.Key, g => g.First().Result);

    // ------------------------------------------------------------------ fuel

    /// <summary>items smelted per fuel item (its burn time from the game's cooking_fuel component / the 200 tick smelt).</summary>
    public static double FuelValue(string item) => GameData.FuelTicks.GetValueOrDefault(item) / 200.0;

    private static string[]? _coals, _woodFuels;

    /// <summary>coal and charcoal (#coals): the fuel to use first.</summary>
    public static IReadOnlyList<string> Coals => _coals ??= GameData.Tags.Items("coals").Where(i => FuelValue(i) > 0).ToArray();

    /// <summary>wood worth burning when there is no coal: planks, logs and sticks (by tag, with a fuel time).</summary>
    public static IReadOnlyList<string> WoodFuels => _woodFuels ??= GameData.Tags.Items("planks").Concat(GameData.Tags.Items("logs_that_burn"))
        .Append("stick").Where(i => FuelValue(i) > 0).Distinct().ToArray();

    /// <summary>
    /// fuel the furnace loader really burns: coal first, then wood. the planner counts fuel with the same list
    /// (counting every burnable item, wooden tools and saplings included, made the planner think it had fuel the
    /// loader refused: "no fuel" loops for half an hour in run 6).
    /// </summary>
    public static IEnumerable<string> BurnableFuels => Coals.Concat(WoodFuels);

    /// <summary>
    /// the most smelting one fuel slot can do from what we carry: a furnace takes one fuel kind at a time, so the
    /// best single kind (not the sum of all of them).
    /// </summary>
    public static double FuelOnHand(IReadOnlyDictionary<string, int> have) =>
        BurnableFuels.Select(f => have.GetValueOrDefault(f) * FuelValue(f)).DefaultIfEmpty(0).Max();

    /// <summary>every log a tree in the overworld grows (#overworld_natural_logs): what to chop for wood.</summary>
    public static IReadOnlyCollection<string> TreeLogs => GameData.Tags.Blocks("overworld_natural_logs");

    // ------------------------------------------------------------------ junk & inventory space

    /// <summary>how many of an item are worth carrying before it is clutter.</summary>
    public static int KeepLimit(string item)
    {
        if (Constants.KeepLimits.TryGetValue(item, out int n)) return n;
        if (item.EndsWith("_sapling") || item.EndsWith("_seeds") || GameData.Tags.ItemHas("flowers", item)) return Constants.KeepSmallStuff;
        return int.MaxValue;
    }

    /// <summary>how readily a stack goes when room is needed (0 = it does not, as clutter).</summary>
    private static int ClutterScore(string item) =>
        Constants.Clutter.TryGetValue(item, out int c) ? c : item.EndsWith("_sapling") ? Constants.Clutter["wheat_seeds"] : 0;

    /// <summary>items not worth picking up at all.</summary>
    public bool IsJunk(string item) => Constants.Junk.Contains(item);

    /// <summary>the stack to throw out when the inventory is full (most surplus clutter first).</summary>
    public int PickDropSlot(ISet<string> keep) => PickDropSlot(keep.Contains, Inv.Summary());

    /// <summary>
    /// <see cref="PickDropSlot(ISet{string})"/> keeping one item: what the pick up checks ask for every item lying about,
    /// every tick, when the bag is full (the bag's totals are worked out once a tick for it).
    /// </summary>
    public int PickDropSlot(string keep)
    {
        if (_totals == null || _totalsTick != _bot.TickCount)
        {
            _totals = Inv.Summary();
            _totalsTick = _bot.TickCount;
        }
        return PickDropSlot(n => n == keep, _totals);
    }

    private Dictionary<string, int>? _totals;
    private long _totalsTick = -1;

    private int PickDropSlot(Func<string, bool> keep, Dictionary<string, int> totals)
    {
        int best = -1;
        double bestScore = 0;
        foreach (int s in Inv.StorageSlots())
        {
            var st = Inv[s];
            if (st.IsEmpty || keep(st.Name) || s == PlayerInventory.Offhand) continue;
            if (Constants.NeverDrop.Contains(st.Name) && !st.WornOut) continue;
            double score = 0;
            if (Constants.Junk.Contains(st.Name) || st.WornOut) score = 1000;
            else if (Superseded(st)) score = 500;
            else
            {
                int limit = KeepLimit(st.Name);
                if (totals[st.Name] > limit) score = 100 + totals[st.Name] - limit;
                else if (ClutterScore(st.Name) is > 0 and var c) score = c + (64 - st.Count) / 64.0;   // smaller stacks first
                // last resort: dirt beyond what bridging and pillaring need
                else if (st.Is("dirt") && totals["dirt"] > 32) score = 10;
            }
            if (score > bestScore) { bestScore = score; best = s; }
        }
        return best;
    }

    /// <summary>a wooden / stone / gold tool we have a better working one of (a wooden pickaxe next to an iron one).</summary>
    private bool Superseded(ItemStack st)
    {
        var info = st.Info;
        // only starter tools: iron and up are part of the nether run's kit even next to a diamond one
        if (info?.ToolKind == null || info.Tier > 1) return false;
        foreach (int s in Inv.StorageSlots())
        {
            var o = Inv[s];
            if (o.IsEmpty || ReferenceEquals(o, st) || o.WornOut || o.Info?.ToolKind != info.ToolKind) continue;
            if (o.Info.Tier > info.Tier) return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ world

    private static readonly string[] NaturalTags =
        { "ores", "logs", "leaves", "base_stone_overworld", "base_stone_nether", "dirt", "sand", "crops", "ice" };

    /// <summary>blocks that generate in the world and are worth searching / exploring for.</summary>
    public static bool IsNatural(string block) =>
        Constants.NaturalBlocks.Contains(block) || NaturalTags.Any(t => GameData.Tags.BlockHas(t, block));

    /// <summary>the y level to look for an ore (or obsidian / lava) at when none is known (overworld levels).</summary>
    public static int OreLevel(string ore) => Constants.OreLevels.GetValueOrDefault(ore.Replace("deepslate_", ""), Constants.DefaultOreLevel);

    /// <summary>
    /// the y level to look for it at in <paramref name="dim"/>. the nether has no deep ore layers: its floor is at 0
    /// and below its lava sea (31) it is lava, so ancient debris is dug for at 15 inside the netherrack and the rest
    /// (quartz, nether gold, lava, obsidian) at 40, above the sea. the end has no ores at all.
    /// </summary>
    public static int OreLevel(string ore, string dim)
    {
        if (dim.EndsWith("the_nether")) return ore == "ancient_debris" ? 15 : 40;
        if (dim.EndsWith("the_end")) return 60;
        return OreLevel(ore);
    }

    /// <summary>blocks that only generate in the nether (on top of #base_stone_nether).</summary>
    private static readonly HashSet<string> NetherOnly = new()
    {
        "nether_quartz_ore", "nether_gold_ore", "ancient_debris", "glowstone", "soul_sand", "soul_soil", "crimson_nylium",
        "warped_nylium", "crimson_stem", "warped_stem", "nether_wart_block", "warped_wart_block", "shroomlight", "nether_bricks",
    };

    /// <summary>blocks of the overworld that the nether has too.</summary>
    private static readonly HashSet<string> AlsoInNether = new() { "gravel", "lava", "magma_block", "obsidian", "crying_obsidian", "bone_block" };

    private static readonly HashSet<string> EndBlocks = new() { "end_stone", "chorus_plant", "chorus_flower", "obsidian" };

    /// <summary>
    /// may this block generate in <paramref name="dim"/>? what exploring for an unseen block hinges on: there is no
    /// stone or iron to find in the nether, no quartz in the overworld, only end stone in the end.
    /// </summary>
    public static bool NaturalIn(string block, string dim)
    {
        bool nether = NetherOnly.Contains(block) || GameData.Tags.BlockHas("base_stone_nether", block);
        if (dim.EndsWith("the_nether")) return nether || AlsoInNether.Contains(block);
        if (dim.EndsWith("the_end")) return EndBlocks.Contains(block);
        return !nether && !EndBlocks.Contains(block) || block == "obsidian";
    }

    public bool HasThrowaway(int n = 1) => _bot.Build.Count() >= n;
    public int ThrowawayCount => _bot.Build.Count();
}
