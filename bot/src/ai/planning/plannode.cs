using System.Text;
using Tobenate.Data;
using Tobenate.World;

namespace Tobenate.Ai.Planning;

public enum PlanMethod { Have, Mine, Craft, Smelt, Kill, FillBucket, CastObsidian, Explore, Loot, Impossible }

/// <summary>
/// one decision of the planner: how to get <see cref="Count"/> of <see cref="Item"/> and roughly how long it takes
/// (seconds), with the prerequisites that have to be obtained first.
/// </summary>
public sealed class PlanNode
{
    public string Item { get; init; } = "";
    /// <summary>how many more are needed (what this node obtains).</summary>
    public int Count { get; init; }
    /// <summary>how many the inventory should hold when this node is done (what was had + <see cref="Count"/>).</summary>
    public int Target { get; set; }
    public PlanMethod Method { get; init; }
    public double Seconds { get; set; }
    public List<PlanNode> Needs { get; } = new();

    // method details
    public string[]? SourceBlocks { get; init; }
    public string? Tool { get; init; }
    public Recipe? Recipe { get; init; }
    public int Times { get; init; }
    public string? Mob { get; init; }
    public string? Fuel { get; init; }
    public int FuelCount { get; init; }
    /// <summary>alternatives that were considered, with their estimated seconds (for explanations).</summary>
    public List<(string What, double Seconds)> Considered { get; } = new();
    public string Note { get; init; } = "";
    /// <summary>a chest to loot (<see cref="PlanMethod.Loot"/>).</summary>
    public BlockPos? Chest { get; init; }
    /// <summary>mining: the seconds of walking / tunnelling in <see cref="Seconds"/> (shared when several sub plans mine the same place).</summary>
    public double Travel { get; init; }
    /// <summary>
    /// seconds of this step itself (the gathering, hunting, crafting, loading), without what <see cref="Needs"/> cost:
    /// what a finished step's real time is compared with to calibrate the planner.
    /// </summary>
    public double OwnSeconds { get; init; }
    /// <summary>the uncalibrated estimate of the calibrated part of <see cref="OwnSeconds"/> (what measurements are divided by).</summary>
    public double CalBase { get; init; }
    /// <summary>calibration key of the step ("Mine:iron_ore", "Kill:cow", "Craft", "Smelt").</summary>
    public string CalKey { get; init; } = "";
    /// <summary>mining: the planner counted known blocks (not "none known, must explore").</summary>
    public bool KnownSource { get; init; }

    public bool Possible => Method != PlanMethod.Impossible && Seconds < 1e8;

    public string Short()
    {
        string how = Method switch
        {
            PlanMethod.Have => "have it",
            PlanMethod.Mine => $"mine {string.Join("/", SourceBlocks!.Take(2))}" + (Tool != null ? $" with {Tool}" : " by hand"),
            PlanMethod.Craft => $"craft x{Times} ({Recipe!.Name})",
            PlanMethod.Smelt => $"smelt {Recipe!.Input![0]} with {Fuel}",
            PlanMethod.Kill => $"hunt {Mob}",
            PlanMethod.FillBucket => "fill a bucket",
            PlanMethod.CastObsidian => "pour water on lava",
            PlanMethod.Explore => "explore for it",
            PlanMethod.Loot => $"loot the chest at {Chest}",
            _ => "no way"
        };
        return $"{Count} {Item}: {how} (~{Fmt(Seconds)})";
    }

    public static string Fmt(double s) => s >= 1e8 ? "never" : s >= 90 ? $"{s / 60:F1}min" : $"{s:F0}s";

    public string Explain(int depth = 0, int maxDepth = 4)
    {
        var sb = new StringBuilder();
        sb.Append(new string(' ', depth * 2)).Append("- ").Append(Short());
        if (Note.Length > 0) sb.Append(" [").Append(Note).Append(']');
        sb.AppendLine();
        if (depth == 0 && Considered.Count > 1)
            sb.Append("  considered: ").AppendLine(string.Join("; ", Considered.OrderBy(c => c.Seconds).Select(c => $"{c.What.Split(':').Last().Trim()}")));
        if (depth < maxDepth)
            foreach (var n in Needs) sb.Append(n.Explain(depth + 1, maxDepth));
        return sb.ToString();
    }

    /// <summary>a one line reason that fits in chat, e.g. why a better tool is made first.</summary>
    public string ChatSummary()
    {
        var s = Short();
        if (Method == PlanMethod.Mine && Considered.Count > 1)
        {
            var alt = Considered.OrderBy(c => c.Seconds).Skip(1).FirstOrDefault();
            if (alt.What != null) s += $"; vs {alt.What}";
        }
        return s;
    }
}
