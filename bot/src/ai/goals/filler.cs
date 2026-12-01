using Tobenate.Ai.Tasks;
using Tobenate.Data;

namespace Tobenate.Ai.Goals;

/// <summary>small jobs worth doing while something else takes its time (a furnace cooking, a stage resting).</summary>
public static class Filler
{
    /// <summary>
    /// something useful to do while waiting <paramref name="ticks"/> for a furnace: stock up on cobblestone, coal or
    /// food nearby. null when nothing is worth it.
    /// </summary>
    public static BotTask? While(Brain brain, long ticks)
    {
        if (ticks < 200) return null;
        var bot = brain.Bot;
        // never while getting food, nor deep in a chain already (a filler inside a filler): waiting on a furnace while
        // getting food started more food, whose cooking waited on a furnace and started more food, three deep
        var chain = brain.Current?.Chain().ToList() ?? new List<BotTask>();
        if (chain.Any(t => t is FoodTask) || chain.Count > 6) return null;
        var inv = bot.Inventory.Inv;
        var pos = bot.Body.Pos;
        bool Near(string[] blocks, double r) => bot.Blocks.FindNearest(blocks, pos, r, 1, (p, _) => !brain.Failures.BlockBanned(p), loadedOnly: true).Count > 0;
        // things the run will need later, cheapest / closest first
        if (!inv.Has("flint") && !inv.Has("flint_and_steel") && Near(new[] { "gravel" }, 32))
            return new ObtainTask("flint", 1);
        if (brain.Knowledge.FoodPoints() < Constants.FoodGoal && HuntTask.Prey(brain, FoodTask.Animals, 24) != null)
            return new FoodTask(Constants.FoodGoal, explore: false);
        if (inv.Count("coal") < 12 && Near(GameData.Tags.Blocks("coal_ores").ToArray(), 32))
            return new ObtainTask("coal", Math.Min(24, inv.Count("coal") + 6));
        var logs = Knowledge.TreeLogs.ToArray();
        if (logs.Sum(inv.Count) + inv.Count(s => GameData.Tags.ItemHas("planks", s.Name)) / 4 < 6 && Near(logs, 24))
        {
            var near = bot.Blocks.FindNearest(logs, pos, 24, 1, loadedOnly: true)[0];
            string log = GameData.BlockName(bot.Level.GetState(near.X, near.Y, near.Z));
            return new ObtainTask(log, inv.Count(log) + 6);
        }
        // (only with stone close by, like the others: on open ground the "16 cobblestone while it cooks" was a
        // 300 block walk away from the furnaces through slimes)
        if (inv.Count("cobblestone") < 48 && Near(new[] { "stone", "cobblestone", "deepslate", "cobbled_deepslate", "andesite", "diorite", "granite", "tuff" }, 24))
            return new ObtainTask("cobblestone", inv.Count("cobblestone") + 16);
        return null;
    }
}
