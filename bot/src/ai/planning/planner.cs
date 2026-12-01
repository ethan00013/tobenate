using Tobenate.Core;
using Tobenate.Data;
using Tobenate.Interact;
using Tobenate.Items;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai.Planning;

/// <summary>
/// works out how to obtain items and how long each way takes, using what the bot carries, what it knows about the
/// world (block positions it has seen, mobs around) and the game's recipes / drops / tool speeds:
/// <list type="bullet">
/// <item>mining compares tools: "64 logs by hand ~3 min, with a stone axe ~1.2 min including making it" -> make the axe;
/// durability decides how many copies are needed</item>
/// <item>crafting recurses into ingredients (cheapest alternative of every ingredient tag) and a crafting table</item>
/// <item>smelting adds fuel and a furnace</item>
/// <item>mob drops count expected drops per kill</item>
/// </list>
/// costs are rough seconds; the point is to pick the best method, and the executor re-plans after every step.
/// </summary>
public sealed class Planner
{
    private readonly Bot _bot;
    private readonly Dictionary<string, PlanNode> _memo = new();
    private readonly Dictionary<string, List<BlockPos>> _foundCache = new();
    private Dictionary<string, int> _have = new();
    private Vec3 _pos;
    private int _budget;

    public const double Never = 1e9;
    public const int MaxDepth = 7;

    private readonly Memory.Failures _failures;

    public Planner(Bot bot, Memory.Failures failures)
    {
        _bot = bot;
        _failures = failures;
    }

    /// <summary>
    /// known-block lookups kept across plans for a few seconds (the executor plans again after every step, and most
    /// of a plan's time went into the same searches): keyed by blocks + limit + position rounded to 8 blocks, dropped
    /// when a block is given up on, the dimension changes, or after <see cref="KnownCacheTicks"/>.
    /// </summary>
    private readonly Dictionary<string, (long Tick, List<BlockPos> Found)> _knownCache = new();
    private int _knownFailures = -1;
    private string _knownDim = "";
    public const int KnownCacheTicks = 60;

    /// <summary>forgets the cached block lookups (after the executor found the world disagrees with a plan).</summary>
    public void InvalidateCache()
    {
        _knownCache.Clear();
        _chests = null;
    }

    /// <summary>
    /// the best way to have <paramref name="count"/> of <paramref name="item"/>. <paramref name="skip"/> rules out ways
    /// of getting the item itself (not its ingredients) that failed lately, so the plan moves on to the next best way;
    /// when every way is ruled out the best of them is returned anyway (the caller's own strike count decides).
    /// </summary>
    public PlanNode Plan(string item, int count, Func<PlanNode, bool>? skip = null)
    {
        _memo.Clear();
        _foundCache.Clear();
        _debit.Clear();
        _skip = skip;
        _budgetOut = false;
        // (only block bans change what the cached searches find: entity bans, detours and goal strikes do not)
        if (_knownFailures != _failures.BlockVersion || _knownDim != _bot.Level.DimensionName)
        {
            _knownCache.Clear();
            _knownFailures = _failures.BlockVersion;
            _knownDim = _bot.Level.DimensionName;
        }
        _have = _bot.Inventory.Inv.Summary(usableOnly: true);
        // worn armor counts as had
        for (int s = Inventory.PlayerInventory.Head; s <= Inventory.PlayerInventory.Feet; s++)
        {
            var st = _bot.Inventory.Inv[s];
            if (!st.IsEmpty) _have[st.Name] = _have.GetValueOrDefault(st.Name) + st.Count;
        }
        _pos = _bot.Body.Pos;
        _budget = 4000;
        if (_chests != null && _chests.Count > 0 && _chests[0].DistSqr(_pos) > 64 * 64) _chests = null;
        var plan = PlanItem(item, count, 0, new Dictionary<string, int>());
        if (_budgetOut && _bot.Config.Ai.Debug)
            Log.Info($"[ai] planning {count} {item} ran out of its budget: some ways were not looked at ({(plan.Possible ? plan.Short() : "no plan")})");
        return plan;
    }

    private Func<PlanNode, bool>? _skip;
    private bool _budgetOut;

    /// <summary>
    /// what a craft or smelt being planned has already counted of the bag for an earlier ingredient (the sticks of a
    /// pickaxe cannot use the planks its head already takes): taken off <see cref="Have"/> while its later ingredients
    /// are planned.
    /// </summary>
    private readonly Dictionary<string, int> _debit = new();

    private int Have(string item) => Math.Max(0, _have.GetValueOrDefault(item) - _debit.GetValueOrDefault(item));

    /// <summary>counts <paramref name="q"/> of the bag's <paramref name="opts"/> as used (the ones held most first); undone by <see cref="Release"/>.</summary>
    private void Reserve(IEnumerable<string> opts, int q, List<(string Item, int N)> log)
    {
        foreach (var o in opts.OrderByDescending(Have))
        {
            if (q <= 0) break;
            int n = Math.Min(q, Have(o));
            if (n <= 0) break;
            _debit[o] = _debit.GetValueOrDefault(o) + n;
            log.Add((o, n));
            q -= n;
        }
    }

    private void Release(List<(string Item, int N)> log)
    {
        foreach (var (o, n) in log)
        {
            int left = _debit.GetValueOrDefault(o) - n;
            if (left > 0) _debit[o] = left; else _debit.Remove(o);
        }
        log.Clear();
    }

    private PlanNode PlanItem(string item, int count, int depth, Dictionary<string, int> stack)
    {
        int have = Have(item);
        // the target is in real bag terms: what a sibling ingredient already counted of the bag comes on top
        int debit = _debit.GetValueOrDefault(item);
        if (have >= count) return new PlanNode { Item = item, Count = count, Target = count + debit, Method = PlanMethod.Have, Seconds = 0 };
        int need = count - have;
        // (what is had is part of the key: with part of the bag counted for a sibling the same need is a different plan)
        string key = item + "|" + need + "|" + have;
        if (_memo.TryGetValue(key, out var cached)) return cached;
        // re-entering an item is fine when less of it is needed (bootstrapping: punch 3 logs to make the axe
        // that cuts the other 61); needing the same or more again would be a real loop
        bool reentry = stack.TryGetValue(item, out int outerNeed);
        if (depth > MaxDepth || (reentry && need >= outerNeed) || --_budget < 0)
        {
            if (_budget < 0) _budgetOut = true;
            return new PlanNode { Item = item, Count = need, Method = PlanMethod.Impossible, Seconds = Never, Note = _budget < 0 ? "planning budget ran out" : "" };
        }

        stack[item] = need;
        var options = new List<PlanNode>();
        try
        {
            options.AddRange(MineOptions(item, need, depth, stack));
            options.AddRange(CraftOptions(item, need, depth, stack));
            options.AddRange(SmeltOptions(item, need, depth, stack));
            options.AddRange(KillOptions(item, need, depth, stack));
            options.AddRange(SpecialOptions(item, need, depth, stack));
            options.AddRange(LootOptions(item, need));
        }
        finally
        {
            if (reentry) stack[item] = outerNeed; else stack.Remove(item);
        }

        // the asked item's ways that failed here lately are passed over while another way exists
        bool skipped = false;
        var usable = options.Where(o => o.Possible).ToList();
        if (depth == 0 && _skip != null && usable.Count > 1)
        {
            var fresh = usable.Where(o => !_skip(o)).ToList();
            if (fresh.Count > 0 && fresh.Count < usable.Count) { usable = fresh; skipped = true; }
        }
        PlanNode best = usable.OrderBy(o => o.Seconds).FirstOrDefault()
                        ?? new PlanNode { Item = item, Count = need, Method = PlanMethod.Impossible, Seconds = Never, Note = "no known way" };
        best.Target = count + debit;
        if (best.Considered.Count == 0)
            foreach (var o in options.OrderBy(o => o.Seconds).Take(4)) best.Considered.Add((o.Short(), o.Seconds));
        // impossible results may only be impossible from this branch (a loop cut); do not reuse them elsewhere (nor a
        // pick made with failed ways passed over: deeper down the same item is planned without that filter)
        if (best.Possible && !skipped) _memo[key] = best;
        return best;
    }

    // ------------------------------------------------------------------ mining

    private List<BlockPos> Known(string[] blocks, int limit)
    {
        string key = string.Join(",", blocks) + "|" + limit;
        if (_foundCache.TryGetValue(key, out var l)) return l;
        string wide = key + "|" + (Mth.Floor(_pos.X) >> 3) + "," + (Mth.Floor(_pos.Y) >> 3) + "," + (Mth.Floor(_pos.Z) >> 3);
        long now = _bot.TickCount;
        if (_knownCache.TryGetValue(wide, out var c) && now - c.Tick <= KnownCacheTicks)
            l = c.Found;
        else
        {
            // the same search and filter the gather task uses: what is planned with is what will be gone for
            l = _bot.Blocks.FindNearest(blocks, _pos, Constants.MineSearchRadius, limit, (p, st) => Tasks.GatherTask.Minable(_bot, _failures, p, st));
            if (_knownCache.Count > 256) _knownCache.Clear();
            _knownCache[wide] = (now, l);
        }
        _foundCache[key] = l;
        return l;
    }

    private static readonly (int, int, int)[] Faces = { (1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1) };

    /// <summary>no air on any side: getting to it means digging (it is not on a cave wall or the surface).</summary>
    public static bool Buried(Level lv, BlockPos p)
    {
        var reg = BlockRegistry.Instance;
        foreach (var (dx, dy, dz) in Faces)
            if (reg.IsAir(lv.GetState(p.X + dx, p.Y + dy, p.Z + dz))) return false;
        return true;
    }

    private bool Buried(BlockPos p) => Buried(_bot.Level, p);

    /// <summary>
    /// the correction factor learned for a step (actual / estimated seconds of finished steps, see ObtainTask), the
    /// method's general one when this item has none yet.
    /// </summary>
    private double Cal(string key)
    {
        var mem = _bot.Memory;
        if (mem.HasCalibration(key)) return mem.Calibration(key);
        int colon = key.IndexOf(':');
        return colon > 0 && mem.HasCalibration(key[..colon]) ? mem.Calibration(key[..colon]) : 1.0;
    }

    public static string MineKey(string block) => "Mine:" + block.Replace("deepslate_", "");

    private IEnumerable<PlanNode> MineOptions(string item, int need, int depth, Dictionary<string, int> stack)
    {
        var sources = GameData.Loot.BlocksDropping(item)
            .Where(s => s.Count > 0.05 && Knowledge.IsNatural(s.Source))
            .ToList();
        if (sources.Count == 0) yield break;

        // group sources that need the same tool (iron_ore + deepslate_iron_ore)
        foreach (var group in sources.GroupBy(s => (Knowledge.ToolKindFor(s.Source), Knowledge.MinTierFor(GameData.Block(s.Source)!))))
        {
            var blocks = group.Select(g => g.Source).ToArray();
            double perBlock = group.Max(g => g.Count);
            // some sources are "the item itself" (logs drop logs) and some a by-product (leaves drop sticks)
            int k = (int)Math.Ceiling(need / perBlock);
            if (k > 2000) continue;
            var known = Known(blocks, Math.Min(k, 48));
            double travel;
            string note;
            int tunnelUses = 0;   // blocks dug on the way there wear the same tool
            if (known.Count > 0)
            {
                // the first block to go for: exposed ore (on a cave wall, the surface) is walked to, buried ore is
                // tunnelled to; of the nearest few, the cheapest to get to
                int firstIdx = 0;
                double firstCost = double.MaxValue;
                for (int i = 0; i < Math.Min(known.Count, 12); i++)
                {
                    double di = Math.Sqrt(known[i].DistSqr(_pos));
                    double ci = Buried(known[i]) ? di * 0.9 + 6 : di * 0.3;
                    if (ci < firstCost) { firstCost = ci; firstIdx = i; }
                }
                double d0 = Math.Sqrt(known[firstIdx].DistSqr(_pos));
                double dk = Math.Sqrt(known[^1].DistSqr(_pos));
                bool buried = Buried(known[firstIdx]);
                double speed = buried ? 0.9 : 0.3;   // seconds per block of distance (tunnelling vs walking)
                double spacing = known.Count > 1 ? Math.Max(1.5, (dk - d0) / known.Count) : 6;
                int missing = Math.Max(0, k - known.Count);
                travel = d0 * speed + k * spacing * speed * 0.6 + missing * 4;
                if (buried) tunnelUses = (int)(d0 * 2 + k * spacing * 1.2);
                note = $"{known.Count} known, nearest {d0:F0}m{(buried ? " underground" : "")}";
            }
            else
            {
                // none seen: only worth exploring for where it generates (no stone in the nether, no quartz at home)
                string dim = _bot.Level.DimensionName;
                if (!blocks.Any(b => Knowledge.NaturalIn(b, dim))) continue;
                string b0 = blocks[0];
                if (b0.EndsWith("_ore") || b0 == "ancient_debris")
                {
                    int level = Knowledge.OreLevel(b0, dim);
                    travel = Math.Abs(_pos.Y - level) * 1.2 + 90 + k * 6;
                }
                else travel = 100 + k * 3;
                note = "none known, must explore";
            }

            var block = GameData.Block(blocks[0])!;
            string? kind = Knowledge.ToolKindFor(block.Name);
            int minTier = Knowledge.MinTierFor(block);
            if (minTier == 99) continue;

            // tool options: hand (if allowed), every tier of the right tool from the required tier up
            var toolOptions = new List<(string? Tool, int Copies, double Obtain, double Break)>();
            if (minTier < 0)
                toolOptions.Add((null, 0, 0, k * (MiningSpeed.BreakTicks(block, (ItemInfo?)null) + 6) / 20.0));
            if (kind != null)
            {
                foreach (var toolName in Knowledge.ToolLadder(kind))
                {
                    var info = GameData.Item(toolName)!;
                    if (info.Tier < minTier) continue;
                    int dur = Math.Max(1, info.Durability);
                    int copies = (int)Math.Ceiling((k + (info.ToolKind == "pickaxe" ? tunnelUses : 0)) / (double)dur);
                    int haveCopies = Have(toolName);
                    double obtain = 0;
                    if (haveCopies < copies)
                    {
                        var sub = PlanItem(toolName, copies, depth + 1, stack);
                        if (!sub.Possible) continue;
                        obtain = sub.Seconds;
                    }
                    double brk = k * (MiningSpeed.BreakTicks(block, info) + 6) / 20.0;
                    toolOptions.Add((toolName, copies, obtain, brk));
                }
            }
            if (toolOptions.Count == 0) continue;
            var best = toolOptions.OrderBy(t => t.Obtain + t.Break).First();
            // what this kind of gathering really took before (learned), applied to the gathering itself
            string calKey = MineKey(blocks[0]);
            double cal = Cal(calKey);
            double own = (best.Break + travel + k * 0.8 /* pick up */) * cal;
            var node = new PlanNode
            {
                Item = item, Count = need, Method = PlanMethod.Mine, SourceBlocks = blocks, Tool = best.Tool,
                Seconds = best.Obtain + own, Note = note, Travel = travel * cal, OwnSeconds = own, CalKey = calKey, CalBase = own / cal,
                KnownSource = known.Count > 0
            };
            foreach (var t in toolOptions.OrderBy(t => t.Obtain + t.Break).Take(5))
                node.Considered.Add(($"{t.Tool ?? "hand"} ~{PlanNode.Fmt(t.Obtain + t.Break + travel)}", t.Obtain + t.Break + travel));
            // same number of copies the cost was worked out with (tunnel wear included)
            if (best.Tool != null && best.Obtain > 0) node.Needs.Add(PlanItem(best.Tool, best.Copies, depth + 1, stack));
            yield return node;
        }
    }

    // ------------------------------------------------------------------ crafting

    /// <summary>recipes that only exist to undo compression (iron block -> ingots) would loop; skip them.</summary>
    public static bool IsReverseRecipe(Recipe r) =>
        r.Name.Contains("_from_") && (r.Name.EndsWith("_block") || r.Name.Contains("nugget") || r.Name.Contains("_from_raw_"))
        || r.AllIngredients().Any(i => i.Length == 1 && (i[0].EndsWith("_block") && i[0] != "hay_block" || i[0].StartsWith("raw_") && i[0].EndsWith("_block")));

    // the same lookups the tasks use, so the plan matches what they will do
    private bool TableNearby() => Have("crafting_table") > 0 || Tasks.Workstations.Table(_bot, _pos) != null;
    private bool FurnaceNearby() => Have("furnace") > 0 || Tasks.Workstations.FreeFurnace(_bot, _pos) != null;

    /// <summary>every mining step in a plan tree (the node itself included).</summary>
    private static IEnumerable<PlanNode> MineSteps(PlanNode n)
    {
        if (n.Method == PlanMethod.Mine) yield return n;
        foreach (var c in n.Needs)
            foreach (var m in MineSteps(c)) yield return m;
    }

    /// <summary>
    /// several sub plans that mine the same blocks (planks and sticks both from oak logs, a pickaxe's cobblestone
    /// and a furnace's) go to the same place once: the walk is counted for the longest of them only (a bit is kept
    /// for the extra blocks). the sub plans themselves are left as they are (they are shared through the memo).
    /// </summary>
    private static double SharedTravel(IEnumerable<PlanNode> needs)
    {
        double saved = 0;
        foreach (var g in needs.SelectMany(MineSteps).Where(m => m.SourceBlocks is { Length: > 0 }).GroupBy(m => m.SourceBlocks![0]))
        {
            var list = g.Distinct().ToList();
            if (list.Count < 2) continue;
            saved += (list.Sum(m => m.Travel) - list.Max(m => m.Travel)) * 0.8;
        }
        return saved;
    }

    private IEnumerable<PlanNode> CraftOptions(string item, int need, int depth, Dictionary<string, int> stack)
    {
        foreach (var r in GameData.RecipesFor(item))
        {
            if (!r.IsCrafting || IsReverseRecipe(r)) continue;
            var reserved = new List<(string, int)>();
            PlanNode? node;
            try { node = CraftWith(r, item, need, depth, stack, reserved); }
            finally { Release(reserved); }
            if (node != null) yield return node;
        }
    }

    /// <summary>one recipe's plan, or null when an ingredient cannot be had. what the bag holds of each ingredient is
    /// counted as used (<paramref name="reserved"/>) before the next ingredient and the table are planned.</summary>
    private PlanNode? CraftWith(Recipe r, string item, int need, int depth, Dictionary<string, int> stack, List<(string, int)> reserved)
    {
        int times = (int)Math.Ceiling(need / (double)r.Count);
        double ownCraft = (3 + times * 0.4) * Cal("Craft");
        double cost = ownCraft;
        var node = new PlanNode { Item = item, Count = need, Method = PlanMethod.Craft, Recipe = r, Times = times, OwnSeconds = ownCraft, CalKey = "Craft", CalBase = 3 + times * 0.4 };
        // ingredient groups: identical option sets share a total
        foreach (var grp in r.AllIngredients().GroupBy(i => string.Join(",", i)))
        {
            var opts = grp.First();
            int q = grp.Count() * times;
            int haveTotal = opts.Sum(Have);
            if (haveTotal >= q) { Reserve(opts, q, reserved); continue; }
            int deficit = q - haveTotal;
            // evaluate the alternatives: ones we partly have first, then the rest. (it used to look at only the
            // four shortest names: "oak, birch, acacia, cherry" planks, so in a spruce or jungle forest the bot could
            // not plan a wooden pickaxe at all: 314 "gear failed: cannot get stone sword" on 2026-11-11, "could not
            // find oak_log" under it. plans are memoized, a dozen options is cheap)
            var candidates = opts.OrderByDescending(Have).ThenBy(o => o.Length).Take(Math.Min(opts.Length, 12));
            PlanNode? bestSub = null;
            foreach (var o in candidates)
            {
                if (stack.TryGetValue(o, out int sn) && sn <= deficit) continue;
                var sub = PlanItem(o, Have(o) + deficit, depth + 1, stack);
                if (sub.Possible && (bestSub == null || sub.Seconds < bestSub.Seconds)) bestSub = sub;
            }
            if (bestSub == null) return null;
            cost += bestSub.Seconds;
            node.Needs.Add(bestSub);
            Reserve(opts, haveTotal, reserved);   // (all of it goes in; the rest is what the sub plan gets)
        }
        if (r.NeedsTable && !TableNearby() && item != "crafting_table")
        {
            var t = PlanItem("crafting_table", 1, depth + 1, stack);
            if (!t.Possible) return null;
            cost += t.Seconds + 2;
            node.Needs.Add(t);
        }
        cost -= SharedTravel(node.Needs);
        node.Seconds = Math.Max(cost, ownCraft);
        return node;
    }

    // ------------------------------------------------------------------ smelting

    /// <summary>fuel we carry, as "items it can smelt".</summary>
    public double FuelOnHand(Dictionary<string, int>? have = null)
    {
        have ??= _bot.Inventory.Inv.Summary();
        return Knowledge.FuelOnHand(have);
    }

    private IEnumerable<PlanNode> SmeltOptions(string item, int need, int depth, Dictionary<string, int> stack)
    {
        foreach (var r in GameData.RecipesFor(item))
        {
            if (r.Kind != RecipeKind.Smelting) continue;
            var reserved = new List<(string, int)>();
            PlanNode? node;
            try { node = SmeltWith(r, item, need, depth, stack, reserved); }
            finally { Release(reserved); }
            if (node != null) yield return node;
        }
    }

    /// <summary>fuel kinds worth planning for: coal, planks (made from any log), and the other wood we already carry.</summary>
    private IEnumerable<string> FuelCandidates() =>
        Knowledge.Coals.Concat(GameData.Tags.Items("planks"))
            .Concat(Knowledge.WoodFuels.Where(f => Have(f) > 0))
            .Where(i => Knowledge.FuelValue(i) > 0).Distinct();

    /// <summary>one smelting recipe's plan, or null. the input held is counted as used before the fuel is planned.</summary>
    private PlanNode? SmeltWith(Recipe r, string item, int need, int depth, Dictionary<string, int> stack, List<(string, int)> reserved)
    {
        int times = (int)Math.Ceiling(need / (double)r.Count);
        var needs = new List<PlanNode>();
        // the furnace cooks while the bot does other things (mines the rest, the next item): a big batch costs
        // mostly the loading and collecting, not the whole cook time in a row
        double cook = times * r.CookTicks / 20.0;
        double overlap = times >= 8 ? 0.3 : times >= 3 ? 0.6 : 1.0;
        double ownSmelt = (4 + times * 0.5) * Cal("Smelt") + cook * overlap;
        double cost = ownSmelt;
        // input
        var opts = r.Input!;
        int haveIn = opts.Sum(Have);
        if (haveIn < times)
        {
            PlanNode? bestSub = null;
            // (a dozen alternatives like the crafting side: with four, charcoal from logs found no way in a forest of
            // the fifth kind of tree)
            foreach (var o in opts.OrderByDescending(Have).ThenBy(o => o.Length).Take(12))
            {
                if (stack.TryGetValue(o, out int sn2) && sn2 <= times - haveIn) continue;
                var sub = PlanItem(o, Have(o) + (times - haveIn), depth + 1, stack);
                if (sub.Possible && (bestSub == null || sub.Seconds < bestSub.Seconds)) bestSub = sub;
            }
            if (bestSub == null) return null;
            cost += bestSub.Seconds;
            needs.Add(bestSub);
        }
        Reserve(opts, Math.Min(haveIn, times), reserved);   // (the logs going in are not also the fuel)
        // fuel: coal if we have it, else wood (the same kinds the furnace loader burns)
        double fuelHave = Knowledge.BurnableFuels.Select(f => Have(f) * Knowledge.FuelValue(f)).DefaultIfEmpty(0).Max();
        string fuel = "coal";
        int fuelCount = 0;
        if (fuelHave < times)
        {
            PlanNode? pick = null;
            foreach (var fuelItem in FuelCandidates())
            {
                // enough of this one kind for the whole batch (the fuel slot holds one kind)
                double missing = times - Have(fuelItem) * Knowledge.FuelValue(fuelItem);
                int units = (int)Math.Ceiling(missing / Knowledge.FuelValue(fuelItem));
                var f = PlanItem(fuelItem, Have(fuelItem) + units, depth + 1, stack);
                if (f.Possible && (pick == null || f.Seconds < pick.Seconds)) pick = f;
            }
            if (pick == null) return null;
            fuel = pick.Item;
            fuelCount = pick.Count;
            cost += pick.Seconds;
            needs.Add(pick);
        }
        if (!FurnaceNearby())
        {
            var f = PlanItem("furnace", 1, depth + 1, stack);
            if (!f.Possible) return null;
            cost += f.Seconds + 2;
            needs.Add(f);
        }
        cost -= SharedTravel(needs);
        var node = new PlanNode
        {
            Item = item, Count = need, Method = PlanMethod.Smelt, Recipe = r, Times = times, Seconds = Math.Max(cost, ownSmelt),
            Fuel = fuel, FuelCount = fuelCount, OwnSeconds = ownSmelt, CalKey = "Smelt", CalBase = 4 + times * 0.5
        };
        node.Needs.AddRange(needs);
        return node;
    }

    // ------------------------------------------------------------------ mobs

    /// <summary>
    /// mobs that spawn naturally (they have a spawn rule in the game) and are reasonable to hunt for their drops: food
    /// animals, plain monsters (not neutral ones, not bosses or anything formidable) and fish / squid; not the ones
    /// Constants says are not hunted.
    /// </summary>
    public static bool Huntable(string mob) =>
        Data.GameData.SpawnRules.ContainsKey(mob) && !Data.Mobs.Formidable(mob) && !Data.Mobs.IsNeutral(mob)
        && !Constants.NotHunted.Contains(mob)
        && (Data.Mobs.IsFoodAnimal(mob) || Data.Mobs.IsEnemy(mob)
            || Data.GameData.EntityType(mob)?.Category is "water_creature" or "water_ambient");

    private IEnumerable<PlanNode> KillOptions(string item, int need, int depth, Dictionary<string, int> stack)
    {
        foreach (var (mob, perKill) in GameData.Loot.EntitiesDropping(item))
        {
            if (perKill < 0.3) continue;
            var type = GameData.EntityType(mob);
            if (type == null || !Huntable(mob)) continue;
            int kills = (int)Math.Ceiling(need / perKill);
            if (kills > 40) continue;
            // the ones the hunt task would go for (grown, not given up on): a plan counting the cows up the cliff is a plan that fails
            var seen = _bot.Entities.Within(_pos, Constants.HuntSearchRadius, e => e.TypeName == mob && !e.IsBaby && e.Health != 0 && !_failures.EntityBanned(e.Id))
                .OrderBy(e => e.Position.DistanceToSqr(_pos)).ToList();
            double cost;
            string note;
            if (seen.Count > 0)
            {
                double d0 = seen[0].Position.DistanceTo(_pos);
                cost = d0 * 0.3 + kills * 7 + Math.Max(0, kills - seen.Count) * 40;
                note = $"{seen.Count} {mob} around";
            }
            else
            {
                // nobody has seen one: wandering around looking is slow and may fail
                cost = 300 + kills * 40;
                note = $"no {mob} seen";
            }
            if (type.IsMonster) cost += kills * 6 + (_bot.Status.IsNight ? 0 : 120);   // monsters are around at night
            string key = "Kill:" + mob;
            double killBase = cost;
            cost *= Cal(key);
            yield return new PlanNode { Item = item, Count = need, Method = PlanMethod.Kill, Mob = mob, Seconds = cost, Note = note, Times = kills,
                OwnSeconds = cost, CalKey = key, CalBase = killBase };
        }
    }

    // ------------------------------------------------------------------ chests

    private List<BlockPos>? _chests;
    private long _chestsTick = -1000;

    /// <summary>
    /// loot from a known, unopened chest out in the world (ruined portals, villages, dungeons, shipwrecks...). which
    /// structure a chest belongs to is not known, so an item counts only if chest loot commonly has it, with a modest
    /// average per chest; only as many chests as are known nearby. looting is a walk and a few clicks: cheap but not
    /// free, and a chest that held nothing is not opened again (the plan moves on to the next way).
    /// </summary>
    private IEnumerable<PlanNode> LootOptions(string item, int need)
    {
        double per = GameData.Loot.PerChest(item);
        if (per < Constants.MinChestLoot) yield break;
        if (_chests == null || _bot.TickCount - _chestsTick > KnownCacheTicks)
        {
            _chests = Tasks.Chests.Known(_bot, _pos, Constants.LootChestRadius, 6);
            _chestsTick = _bot.TickCount;
        }
        _chests.RemoveAll(c => _bot.Memory.IsLooted(c));
        if (_chests.Count == 0) yield break;
        int chestsNeeded = (int)Math.Ceiling(need / per);
        if (chestsNeeded > _chests.Count) yield break;
        double travel = 0;
        var from = _pos;
        for (int i = 0; i < chestsNeeded; i++)
        {
            travel += Math.Sqrt(_chests[i].DistSqr(from)) * 0.4;
            from = _chests[i].Center;
        }
        double cost = travel + chestsNeeded * 6 + 10;
        yield return new PlanNode
        {
            Item = item, Count = need, Method = PlanMethod.Loot, Chest = _chests[0], Seconds = cost, OwnSeconds = cost,
            Note = $"{_chests.Count} unopened chests known, ~{per:F1} a chest", CalKey = "Loot"
        };
    }

    // ------------------------------------------------------------------ special cases

    private IEnumerable<PlanNode> SpecialOptions(string item, int need, int depth, Dictionary<string, int> stack)
    {
        if (item is "water_bucket" or "lava_bucket")
        {
            string fluid = item == "water_bucket" ? "water" : "lava";
            var bucket = PlanItem("bucket", Have("bucket") + need, depth + 1, stack);
            if (!bucket.Possible) yield break;
            var src = _bot.Blocks.FindNearest(new[] { fluid }, _pos, Constants.FluidSearchRadius, 1, (p, st) => st < 0 || BlockRegistry.Instance.FluidAmount(st) == 8 && !BlockRegistry.Instance.FluidFalling(st));
            double travel = src.Count > 0 ? Math.Sqrt(src[0].DistSqr(_pos)) * 0.5 : 150;
            var n = new PlanNode { Item = item, Count = need, Method = PlanMethod.FillBucket, Seconds = bucket.Seconds + travel + 3 * need, Note = fluid };
            n.Needs.Add(bucket);
            yield return n;
        }
        if (item == "obsidian")
        {
            // pour water on still lava, mine the obsidian with a diamond pickaxe
            var pick = PlanItem("diamond_pickaxe", 1, depth + 1, stack);
            var water = PlanItem("water_bucket", 1, depth + 1, stack);
            if (!pick.Possible || !water.Possible) yield break;
            var lava = _bot.Blocks.FindNearest(new[] { "lava" }, _pos, Constants.LavaPoolRadius, need, (p, st) => st < 0 || BlockRegistry.Instance.FluidAmount(st) == 8);
            double travel = lava.Count > 0 ? Math.Sqrt(lava[0].DistSqr(_pos)) * 0.8 : 200;
            var n = new PlanNode
            {
                Item = item, Count = need, Method = PlanMethod.CastObsidian,
                Seconds = pick.Seconds + water.Seconds + travel + need * 14, Note = lava.Count > 0 ? $"{lava.Count} lava known" : "find lava"
            };
            n.Needs.Add(pick);
            n.Needs.Add(water);
            yield return n;
        }
    }
}

