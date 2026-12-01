using Tobenate.Ai.Memory;
using Tobenate.Ai.Tasks;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Ai;

/// <summary>
/// notices when the bot is stuck, whatever its tasks think. progress is moving somewhere (<see
/// cref="Constants.StuckMoveDistance"/> from where the last progress was) or gaining something worth carrying.
/// a task running <see cref="Constants.StuckTicks"/> with neither is in a loop: placing a table into water forever,
/// chasing the same cows up a cliff, mining obsidian it cannot reach.
///
/// what it does then, a step further every time it happens again soon after:
/// every task in the chain is noted as failed in this area (<see cref="Failures"/>), so what they try next is
/// something else; the stuck part of the chain is aborted so its parent plans again; and the bot walks away (24,
/// then 48, then 96 blocks), since most stuck places are a place (a flooded hole, a cliff foot, a cramped tunnel).
/// </summary>
public sealed class Watchdog
{
    private readonly Brain _brain;
    private Vec3 _anchor;
    private long _anchorTick = -1;
    private int _value = -1;
    private readonly List<long> _triggers = new();

    public Watchdog(Brain brain) => _brain = brain;

    /// <summary>how many times it fired lately (the dashboard and the log).</summary>
    public int RecentTriggers => _triggers.Count;

    /// <summary>progress was made (or does not matter right now): the clock starts again from here.</summary>
    public void Reset()
    {
        var bot = _brain.Bot;
        _anchor = bot.Body.Pos;
        _anchorTick = bot.TickCount;
        _value = InventoryValue();
    }

    /// <summary>
    /// once a second. returns the walk away to run when the bot is stuck (null otherwise). <paramref name="active"/>
    /// is what runs instead of the brain's task (an emergency), if anything.
    /// </summary>
    public BotTask? Tick(BotTask? active = null)
    {
        var bot = _brain.Bot;
        if (bot.TickCount % 20 != 0) return null;
        var current = active ?? _brain.Current;
        if (_anchorTick < 0 || current == null || current.Chain().Any(t => t.Patient)) { Reset(); return null; }

        if (_brain.Survival.Hiding) { Reset(); return null; }   // waiting out the night / healing on purpose
        int value = InventoryValue();
        if (bot.Body.Pos.DistanceTo(_anchor) >= Constants.StuckMoveDistance || value > _value) { Reset(); return null; }
        // (no lowering of the mark when things are used up or thrown away: throwing junk and picking it back up is
        // not progress, and inside a sealed box it reset this clock forever)
        if (bot.TickCount - _anchorTick < Constants.StuckTicks) return null;
        // a fight is not a loop to break out of (the fight logic decides when to run)
        if (_brain.Survival.InCombat) return null;
        return Fire(current);
    }

    private BotTask Fire(BotTask current)
    {
        var bot = _brain.Bot;
        long now = bot.TickCount;
        _triggers.RemoveAll(t => now - t > Constants.StuckEscalateTicks);
        int level = Math.Min(_triggers.Count, Constants.StuckWalkAway.Length - 1);
        _triggers.Add(now);
        Reset();

        var chain = current.Chain().ToList();
        string dim = bot.Level.DimensionName;
        var feet = _brain.Feet;
        string doing = _brain.Describe();
        // everything that was being tried here failed here
        foreach (var t in chain) _brain.Failures.Note(Failures.Area(t.Key, dim, feet), "stuck: " + doing);
        // the block it was going for, and its neighbours of the same kind (a ledge out over a lake, a pocket behind a
        // flooded wall): the same plan would otherwise pick it again the moment the walk away is over
        foreach (var t in chain)
            if (t is MineBlockTask mb)
            {
                _brain.Failures.BanBlock(mb.Pos, "stuck going for it", 20 * 600);
                string nm = Data.GameData.BlockName(bot.Level.GetState(mb.Pos.X, mb.Pos.Y, mb.Pos.Z));
                foreach (var q in bot.Blocks.FindNearest(new[] { nm }, mb.Pos.Center, 5, 32)) _brain.Failures.BanBlock(q, "stuck near " + mb.Pos, 20 * 600);
            }

        // the part of the chain to give up on: the step under the goal on the first time, the goal's whole current
        // step after that. the goal itself (the root) never: it plans its next step from scratch
        int cut = level == 0 && chain.Count > 2 ? chain.Count - 2 : 1;
        if (cut < chain.Count) chain[cut].Abort($"no progress for {Constants.StuckTicks / 20}s");

        int away = Constants.StuckWalkAway[level];
        Log.Info($"[ai] stuck ({_triggers.Count} lately): {doing} at {feet}. giving up on '{(cut < chain.Count ? chain[cut].Name : "-")}' and walking {away} blocks away");
        _brain.Say(level == 0 ? "i'm stuck, trying somewhere else" : $"stuck again, going {away} blocks away", important: level > 0);
        _brain.Timeline.Stuck(doing, feet, level);
        return new LeaveAreaTask(away);
    }

    /// <summary>what we carry that is worth having: every item up to the amount worth carrying, junk not counted.</summary>
    private int InventoryValue()
    {
        var inv = _brain.Bot.Inventory.Inv;
        int v = 0;
        foreach (var (item, n) in inv.Summary())
            if (!_brain.Knowledge.IsJunk(item)) v += Math.Min(n, Knowledge.KeepLimit(item));
        // (obsidian, blaze rods, pearls and eyes are what whole stages count: each one is progress even where the
        // keep limit or the junk rules would not count it)
        foreach (var key in new[] { "obsidian", "blaze_rod", "ender_pearl", "ender_eye", "diamond", "raw_iron", "iron_ingot" }) v += inv.Count(key);
        for (int s = Inventory.PlayerInventory.Head; s <= Inventory.PlayerInventory.Feet; s++)
            if (!inv[s].IsEmpty) v++;
        return v;
    }
}
