using System.Text.Json;
using Tobenate.Ai.Pvp;
using Tobenate.Util;

namespace Tobenate.Web;

/// <summary>
/// everything the website shows of one bot: the full state (<see cref="Snapshot"/>), the blocks around it, the live
/// movement feed, and a small <see cref="Summary"/> for the fleet page. owned by the managed bot, so it outlives
/// reconnects. the game side only writes into it from the tick thread; the web side only reads strings.
/// </summary>
public sealed class BotView
{
    public BlockView Blocks { get; } = new();
    public LiveFeed Live { get; } = new();
    public Snapshot Full { get; }

    /// <summary>the fleet page's line for this bot, rebuilt every few ticks. empty until the bot has spawned.</summary>
    public volatile BotSummary? Summary;

    public BotView() => Full = new Snapshot(Blocks);

    /// <summary>called every tick from the brain: the summary every <see cref="Constants.FleetSummaryInterval"/> ticks, the rest only when watched.</summary>
    public void Capture(Ai.Brain brain)
    {
        var bot = brain.Bot;
        if (bot.TickCount % Constants.FleetSummaryInterval == 0)
        {
            Summary = BotSummary.Of(brain);
        }
        Full.Capture(brain);
        Live.Capture(bot);
    }

    public void Offline(string why)
    {
        Full.Offline(why);
        Summary = null;
    }
}

/// <summary>one line of a plan for the fleet's plans view: a task in the chain, or a milestone of the end run.</summary>
public sealed record PlanStep(string Label, string Status);

/// <summary>a bot in one line: enough for a card on the fleet page and for the squad (who is where).</summary>
public sealed record BotSummary(
    double X, double Y, double Z, string Dimension, float Health, int Food, int Armor, bool Dead,
    string Doing, string? Target, long Tick, string[] Players, double Gear, string? Assigned,
    PlanStep[] Chain, PlanStep[]? Roadmap, string? Reflex)
{
    /// <summary>the task running and the chain of children under it, top to bottom.</summary>
    private static PlanStep[] ChainOf(Ai.Brain brain)
    {
        var list = new List<PlanStep>();
        int depth = 0;
        for (var t = brain.Current; t != null && depth < 12; t = t.Child, depth++)
            list.Add(new PlanStep(t.Name, t.Child == null ? "active" : "running"));
        return list.ToArray();
    }

    /// <summary>
    /// tells the other bots where the real players are (they are the targets): a sighting from any of us helps all of us.
    /// (on the summary's cadence, by <see cref="BotView.Capture"/>; building the summary itself changes nothing.)
    /// </summary>
    public static void ReportSightings(Ai.Brain brain)
    {
        var bot = brain.Bot;
        string dim = bot.Level.DimensionName.Replace("minecraft:", "");
        foreach (var e in bot.Entities.Within(bot.Body.Pos, 160, e => e.IsPlayer && e.Id != bot.EntityId))
        {
            string who = bot.Entities.NameOf(e);
            // (what they wear too: the fleet splits its hunters by how dangerous each target is)
            if (who.Length > 0) Manage.Coordinator.Report(who, e.Position, dim, e.Motion, Entities.GearScore.Of(e), e.Health, bot.Config.Username,
                    Ai.Pvp.FightModel.Of(e).WithHealth(20));
        }
    }

    public static BotSummary Of(Ai.Brain brain)
    {
        var bot = brain.Bot;
        var pos = bot.Body.Pos;
        string dim = bot.Level.DimensionName.Replace("minecraft:", "");
        string? target = brain.Current?.CombatTarget;
        var names = bot.Players.All.Select(p => p.Name).ToArray();

        return new BotSummary(Math.Round(pos.X, 1), Math.Round(pos.Y, 1), Math.Round(pos.Z, 1), dim,
            (float)Math.Round(bot.Status.Health, 1), bot.Status.Food, (int)Math.Round(brain.Survival.Armor()), bot.Status.Dead,
            brain.Describe(), target, bot.TickCount, names, Math.Round(Ai.Pvp.Loadout.MyScore(bot.Inventory.Inv), 1),
            Manage.Coordinator.AssignmentOf(bot.Config.Username),
            ChainOf(brain),
            brain.Current is Ai.Goals.EndRunTask run
                ? run.Roadmap(brain).Select(m => new PlanStep(m.Label + (m.Detail.Length > 0 ? " · " + m.Detail : ""), m.Status)).ToArray()
                : null,
            brain.Survival.State.Length > 0 ? brain.Survival.State : null);
    }
}
