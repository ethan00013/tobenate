using Tobenate.Ai.Tasks;
using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;
using Tobenate.Inventory;

namespace Tobenate.Ai.Goals;

/// <summary>one thing the bot wants to own: <see cref="Count"/> of <see cref="Item"/>, and why (said in chat).</summary>
/// <param name="Night">comes from night mobs (string from spiders): left for the night while anything else is open.</param>
public sealed record Req(string Item, int Count, string Why, bool Underground = false, bool Night = false);

/// <summary>
/// what a player knows about gearing up: the order tools and armor come in (wood, stone, iron, diamond), that a
/// better tier covers a worse one, how much iron each piece costs, and which items need what first.
/// every long task (nether run, end run, gearing up for a fight) asks this instead of keeping its own rules.
/// </summary>
public static class Progression
{
    public static readonly Req[] StoneKit =
    {
        new("stone_pickaxe", 1, "basic tools"),
        new("stone_sword", 1, "defence"),
        new("stone_axe", 1, "faster wood, hits hard"),
    };

    /// <summary>
    /// the iron kit, full armor ("safe", the default). no iron axe or shovel: the stone axe and a hand / stone shovel do
    /// the little wood and dirt the runs need, and they cost 4 iron.
    /// </summary>
    public static readonly Req[] IronKitSafe =
    {
        new("iron_pickaxe", 1, "iron tools", true),
        new("iron_sword", 1, "iron tools", true),
        new("shield", 1, "blocks hits", true),
        new("iron_chestplate", 1, "iron armor", true),
        new("iron_leggings", 1, "iron armor", true),
        new("iron_helmet", 1, "iron armor", true),
        new("iron_boots", 1, "iron armor", true),
        new("bucket", 1, "for water", true),
    };

    /// <summary>the "fast" gear profile: the two armor pieces that protect most (chestplate, leggings), no helmet or boots.</summary>
    public static readonly Req[] IronKitFast =
    {
        new("iron_pickaxe", 1, "iron tools", true),
        new("iron_sword", 1, "iron tools", true),
        new("shield", 1, "blocks hits", true),
        new("iron_chestplate", 1, "iron armor", true),
        new("iron_leggings", 1, "iron armor", true),
        new("bucket", 1, "for water", true),
    };

    /// <summary>config ai.gearProfile ("safe" or "fast"), set by the brain.</summary>
    public static string GearProfile { get; set; } = "safe";

    public static Req[] IronKit => GearProfile.Equals("fast", StringComparison.OrdinalIgnoreCase) ? IronKitFast : IronKitSafe;

    /// <summary>a bed: sets the spawn by the work (deaths respawn close by) and skips nights. never required.</summary>
    public const string Bed = "white_bed";

    /// <summary>any bed counts as "a bed".</summary>
    public static int BedsHeld(Brain b) => b.Bot.Inventory.Inv.Count(s => s.Name.EndsWith("_bed"));

    public static readonly Req[] NetherKit =
    {
        new("flint_and_steel", 1, "to light the portal"),
        new("diamond_pickaxe", 1, "to mine obsidian", true),
        new("water_bucket", 1, "to make obsidian"),
        new("obsidian", 10, "portal frame", true),
    };

    public static readonly Req[] Supplies =
    {
        new("cobblestone", 64, "building blocks", true),
        new("coal", 12, "fuel", true),
        new("iron_ingot", 6, "spare iron", true),
        new("golden_helmet", 1, "piglins leave me alone", true),
    };

    private static int TierOf(string item) => Data.Tiers.Of(item);

    /// <summary>
    /// how many of the item we effectively own: worn armor counts, worn out tools do not, a better tier of the same
    /// piece counts (an iron sword covers "stone_sword"), a water bucket is still a bucket, obsidian built into our
    /// portal counts.
    /// </summary>
    public static int Have(Brain b, string item)
    {
        var inv = b.Bot.Inventory.Inv;
        int n = inv.CountIncludingWorn(item);
        if (item == "bucket") n += inv.Count("water_bucket") + inv.Count("lava_bucket");
        if (item == "obsidian") n += PortalTask.ObsidianInFrame(b);
        if (item.EndsWith("_bed")) return BedsHeld(b);
        foreach (var better in Data.Tiers.Better(item)) n += inv.CountIncludingWorn(better);
        return n;
    }

    public static bool Has(Brain b, Req r) => Have(b, r.Item) >= r.Count;

    /// <summary>iron ingots an item takes (for mining all the iron at once), from its recipe.</summary>
    public static int IronCost(string item) => Data.Tiers.CraftCost(item, "iron_ingot");

    /// <summary>diamonds an item takes, from its recipe.</summary>
    public static int DiamondCost(string item) => Data.Tiers.CraftCost(item, "diamond");

    /// <summary>prerequisites that make a requirement sensible to start (no diamond hunting with a stone pickaxe).</summary>
    public static bool Ready(Brain b, string item)
    {
        if (item == "obsidian") return Have(b, "diamond_pickaxe") > 0 && Have(b, "water_bucket") > 0;
        if (item == "water_bucket") return Have(b, "bucket") > 0;
        int t = TierOf(item);
        if (t >= 4) return Have(b, "iron_pickaxe") > 0;                                       // diamonds need iron
        if (t == 3 || IronCost(item) > 0) return Have(b, "stone_pickaxe") > 0 && Have(b, "stone_sword") > 0;   // stone kit first
        return true;
    }

    /// <summary>
    /// a list of items to get, put in the order a player would get them: whatever tier comes before the asked ones
    /// is added in front (asking for an iron sword with nothing means a stone pickaxe and sword first).
    /// </summary>
    public static Req[] WithPrerequisites(IEnumerable<string> items)
    {
        var list = items.Select(i => new Req(i, 1, "gear", TierOf(i) >= 3 || IronCost(i) > 0)).ToList();
        int maxTier = list.Count == 0 ? -1 : list.Max(r => Math.Max(TierOf(r.Item), IronCost(r.Item) > 0 ? 3 : -1));
        var pre = new List<Req>();
        if (maxTier >= 3) pre.AddRange(StoneKit.Where(s => s.Item != "stone_axe"));
        if (maxTier >= 4) pre.Add(new Req("iron_pickaxe", 1, "to mine diamonds", true));
        return pre.Where(p => list.All(l => l.Item != p.Item)).Concat(list.OrderBy(r => Math.Max(TierOf(r.Item), IronCost(r.Item) > 0 ? 3 : 0))).ToArray();
    }
}

/// <summary>
/// the background chores of a long task, checked between its steps: keep food in the bag (hunt what is around,
/// cook raw meat), replace a pickaxe or sword before it breaks. each chore that fails a few times is dropped for a
/// while so it cannot stall the real goal.
/// </summary>
public sealed class Upkeep
{
    private BotTask? _given;
    private string _givenChore = "";
    private long _sleptDay = -1;

    public int FoodGoal { get; init; } = 40;       // hunger points to carry (~ 5 steaks)
    public int FoodMinimum { get; init; } = 20;
    /// <summary>may a night be slept away (with a bed in the bag)? the end run says no while it hunts endermen.</summary>
    public bool SleepAllowed { get; set; } = true;
    /// <summary>what the last chore handed out was, for status lines.</summary>
    public string Current { get; private set; } = "";

    /// <summary>three strikes, then a rest (see <see cref="Memory.Failures.Strike"/>).</summary>
    private static bool Allowed(Brain b, string chore) => b.Failures.Allowed("Chore:" + chore);

    private BotTask Give(string chore, string what, BotTask task)
    {
        _given = task;
        _givenChore = chore;
        Current = what;
        return task;
    }

    /// <summary>the chore to do now, or null.</summary>
    public BotTask? Next(Brain brain)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory.Inv;
        int food = brain.Knowledge.FoodPoints();
        bool hungry = bot.Status.Food <= 16;
        bool equipped = Progression.Have(brain, "stone_sword") > 0 && Progression.Have(brain, "stone_pickaxe") > 0;

        // must eat soon and carry (almost) nothing: get food now, searching if needed
        if (hungry && food < FoodMinimum && Allowed(brain, "food"))
            return Give("food", "food", new FoodTask(FoodMinimum + 10));

        // raw meat in the bag and a furnace (or the stone for one): cook it, it is worth twice as much
        // (only with the fuel for it in the bag: a cook chore without fuel became a smelt that failed, then a hunt for
        // more raw meat, then four minutes exploring for sheep, run 6)
        if (food < FoodGoal && !bot.Level.DimensionName.EndsWith("the_nether") && Allowed(brain, "cook") && Knowledge.Cookable.Any(c => inv.Count(c.Key) >= 4) &&
            (Furnaces.FindFree(brain) != null || inv.Has("furnace") || inv.Count("cobblestone") + inv.Count("cobbled_deepslate") >= 8)
            && Knowledge.FuelOnHand(inv.Summary()) >= Knowledge.Cookable.Where(c => inv.Count(c.Key) >= 4).Select(c => inv.Count(c.Key)).First())
        {
            var (raw, cooked) = Knowledge.Cookable.First(c => inv.Count(c.Key) >= 4);
            return Give("cook", "cooking " + raw.Replace('_', ' '), new ObtainTask(cooked, inv.Count(cooked) + inv.Count(raw)));
        }

        // otherwise only top up from animals that are right here, never wander off for them
        if (food < FoodGoal && equipped && Allowed(brain, "food_nearby")
            && HuntTask.Prey(brain, FoodTask.Animals, 16) != null)
            return Give("food_nearby", "food (animals nearby)", new FoodTask(FoodGoal, explore: false));

        // replace the pickaxe / sword before it breaks (the next one is made while the old still works)
        foreach (var kind in new[] { "pickaxe", "sword" })
        {
            var tool = brain.Knowledge.BestTool(kind);
            if (tool == null || !Allowed(brain, "upkeep_" + kind)) continue;
            int low = Math.Max(12, (int)(tool.MaxDamage * 0.12));
            if (tool.DurabilityLeft >= low) continue;
            if (inv.Count(s => s.Info?.ToolKind == kind && !s.WornOut && s.DurabilityLeft >= low) > 0) continue;
            brain.Say($"my {tool.Name.Replace('_', ' ')} is almost broken, making another", important: false);
            return Give("upkeep_" + kind, $"a new {tool.Name.Replace('_', ' ')}", new ObtainTask(tool.Name, inv.CountUsable(tool.Name) + 1));
        }

        // night, a bed in the bag and nothing hostile about: put it down and sleep the night away (once a night;
        // a server that will not let us sleep just means the bed is picked back up)
        long day = bot.Status.DayTicks / 24000;
        if (SleepAllowed && bot.Status.IsNight && day != _sleptDay && Progression.BedsHeld(brain) > 0 && BedTask.Works(brain)
            && !brain.Survival.InCombat && Allowed(brain, "sleep") && bot.Status.Health > 10
            && bot.Entities.Nearest(bot.Body.Pos, 16, e => Data.Mobs.IsEnemy(e.TypeName)) == null)
        {
            _sleptDay = day;
            return Give("sleep", "sleeping through the night", new BedTask(obtain: false, pickUp: true));
        }
        Current = "";
        return null;
    }

    /// <summary>
    /// call from the parent's OnChildDone: true when the finished child was a chore from <see cref="Next"/> (its
    /// result is recorded; a chore failing three times rests for three minutes).
    /// </summary>
    public bool OnDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (!ReferenceEquals(child, _given)) return false;
        _given = null;
        Current = "";
        if (status == TaskStatus.Failed) brain.Failures.Strike("Chore:" + _givenChore, child.FailReason);
        else brain.Failures.Clear("Chore:" + _givenChore);
        return true;
    }
}
