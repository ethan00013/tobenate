namespace Tobenate.Data;

/// <summary>
/// tool and armor materials in the order a player gets them (<see cref="Constants.MaterialTiers"/>), read off item
/// names: "iron_sword" is the sword piece at the iron tier. golden gear is left out of the ladder (it is weaker than
/// iron and never worth making), though it mines like wood (<see cref="ItemInfo.Tier"/>).
/// </summary>
public static class Tiers
{
    public static IReadOnlyList<string> Materials => Constants.MaterialTiers;

    /// <summary>tier index of a tiered item (0 wood .. 5 netherite), -1 for anything else (golden too).</summary>
    public static int Of(string item)
    {
        for (int i = 0; i < Materials.Count; i++)
            if (item.Length > Materials[i].Length && item.StartsWith(Materials[i]) && item[Materials[i].Length] == '_') return i;
        return -1;
    }

    /// <summary>the same piece in every better material that exists ("stone_sword" -> iron_sword, diamond_sword...).</summary>
    public static IEnumerable<string> Better(string item)
    {
        int t = Of(item);
        if (t < 0) yield break;
        string piece = item[(Materials[t].Length + 1)..];
        for (int i = t + 1; i < Materials.Count; i++)
            if (GameData.Item(Materials[i] + "_" + piece) != null) yield return Materials[i] + "_" + piece;
    }

    /// <summary>a piece in every material that exists, worst first ("pickaxe" -> wooden_pickaxe .. netherite_pickaxe).</summary>
    public static IEnumerable<string> Ladder(string piece) =>
        Materials.Select(m => m + "_" + piece).Where(n => GameData.Item(n) != null);

    /// <summary>
    /// how many of <paramref name="ingredient"/> one craft of the item takes (from its crafting recipe): 3 iron ingots
    /// for an iron pickaxe, 1 for a shield. 0 when the item is not crafted from it.
    /// </summary>
    public static int CraftCost(string item, string ingredient)
    {
        if (!Costs.TryGetValue((item, ingredient), out int n))
        {
            var r = GameData.RecipesFor(item).FirstOrDefault(x => x.IsCrafting && !Ai.Planning.Planner.IsReverseRecipe(x));
            n = r == null ? 0 : r.AllIngredients().Count(opts => opts.Contains(ingredient));
            Costs[(item, ingredient)] = n;
        }
        return n;
    }

    // (concurrent: every bot runs on its own thread, and two filling a plain dictionary at once corrupted it; the
    // crash ended whatever task the bot was on, "could not finish hunting everyone" with no reason)
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, string), int> Costs = new();
}
