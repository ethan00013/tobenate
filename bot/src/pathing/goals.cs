using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Pathing;

/// <summary>
/// where a path should end. positions are feet blocks. the navigator treats two goals with the same ToString as the
/// same goal (callers build a new one every tick), so the text must hold every parameter that changes where it ends.
/// </summary>
public interface IGoal
{
    bool IsEnd(int x, int y, int z);
    /// <summary>estimated ticks from (x,y,z) to the goal; must be cheap.</summary>
    double Heuristic(int x, int y, int z);
}

public static class GoalMath
{
    public static double Estimate(double dx, double dy, double dz)
    {
        double h = Math.Sqrt(dx * dx + dz * dz);
        // going up is slower (jumps / pillars) than going down
        double v = dy > 0 ? dy * 9.0 : -dy * 4.0;
        return h * PathContext.SprintCost + v;
    }
}

/// <summary>stand exactly on this block.</summary>
public sealed record GoalBlock(int X, int Y, int Z) : IGoal
{
    public GoalBlock(BlockPos p) : this(p.X, p.Y, p.Z) { }
    public bool IsEnd(int x, int y, int z) => x == X && y == Y && z == Z;
    public double Heuristic(int x, int y, int z) => GoalMath.Estimate(X - x, Y - y, Z - z);
    public override string ToString() => $"block {X} {Y} {Z}";
}

/// <summary>be within <see cref="Radius"/> blocks of a point.</summary>
public sealed record GoalNear(int X, int Y, int Z, double Radius) : IGoal
{
    public GoalNear(BlockPos p, double r) : this(p.X, p.Y, p.Z, r) { }
    public bool IsEnd(int x, int y, int z) => Mth.Square(x - X) + Mth.Square(y - Y) + Mth.Square(z - Z) <= Radius * Radius;
    public double Heuristic(int x, int y, int z)
    {
        double dx = X - x, dy = Y - y, dz = Z - z;
        double d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (d <= Radius) return 0;
        double s = (d - Radius) / d;
        return GoalMath.Estimate(dx * s, dy * s, dz * s);
    }
    public override string ToString() => $"near {X} {Y} {Z} r{Radius}";
}

/// <summary>
/// stand where something at this spot can be fought hand to hand: within <see cref="Radius"/> blocks across and on
/// its level (a block up or down at most), not in its own cell. what a player means by "get to them": up on their
/// platform, down in their hole, inside their walls; not underneath them or on the other side of a floor.
/// </summary>
public sealed record GoalMelee(int X, int Y, int Z, double Radius) : IGoal
{
    public GoalMelee(BlockPos p, double r) : this(p.X, p.Y, p.Z, r) { }
    public bool IsEnd(int x, int y, int z) =>
        Math.Abs(y - Y) <= 1 && !(x == X && z == Z && y == Y) && Mth.Square(x - X) + Mth.Square(z - Z) <= Radius * Radius;
    public double Heuristic(int x, int y, int z)
    {
        double dx = X - x, dz = Z - z, h = Math.Sqrt(dx * dx + dz * dz);
        double over = Math.Max(0, h - Radius), s = h > 0 ? over / h : 0;
        int dy = Y - y, vy = dy > 1 ? dy - 1 : dy < -1 ? dy + 1 : 0;
        // a player far above is reached by pillaring more often than by stairs: up costs about what a pillar block
        // does (a 9 tick guess had every search to a platform 30 up spend its nodes on the flat ground around)
        if (vy > 2) return Math.Sqrt(dx * s * dx * s + dz * s * dz * s) * PathContext.SprintCost + vy * Constants.NavClimbEstimate;
        return GoalMath.Estimate(dx * s, vy, dz * s);
    }
    public override string ToString() => $"melee {X} {Y} {Z} r{Radius}";
}

/// <summary>
/// stand where a block can be reached with the hand (mine it, open it, place against it): eyes within
/// <see cref="Reach"/> of the block centre, not inside the block itself.
/// </summary>
public sealed record GoalReach(int X, int Y, int Z, double Reach = 4.0) : IGoal
{
    public GoalReach(BlockPos p, double reach = 4.0) : this(p.X, p.Y, p.Z, reach) { }
    public bool IsEnd(int x, int y, int z)
    {
        if (x == X && z == Z && (y == Y || y + 1 == Y)) return false;   // standing in it
        double dx = X + 0.5 - (x + 0.5), dy = Y + 0.5 - (y + 1.62), dz = Z + 0.5 - (z + 0.5);
        return dx * dx + dy * dy + dz * dz <= Reach * Reach;
    }
    public double Heuristic(int x, int y, int z)
    {
        double dx = X - x, dy = Y - (y + 1), dz = Z - z;
        double d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (d <= Reach) return 0;
        double s = (d - Reach + 0.5) / d;
        return GoalMath.Estimate(dx * s, dy * s, dz * s);
    }
    public override string ToString() => $"reach {X} {Y} {Z} r{Reach:F1}";
}

/// <summary>
/// reach a block from its own level or above, e.g. the surface of a pool: from below, the ground between us and the
/// fluid blocks the bucket ray even though the distance is fine.
/// </summary>
public sealed record GoalReachFromAbove(int X, int Y, int Z, double Reach = 4.0) : IGoal
{
    private readonly GoalReach _reach = new(X, Y, Z, Reach);
    public GoalReachFromAbove(BlockPos p, double reach = 4.0) : this(p.X, p.Y, p.Z, reach) { }
    public bool IsEnd(int x, int y, int z) => y >= Y && _reach.IsEnd(x, y, z);
    public double Heuristic(int x, int y, int z) => _reach.Heuristic(x, y, z) + (y < Y ? (Y - y) * 9.0 : 0);
    public override string ToString() => $"reach from above {X} {Y} {Z} r{Reach:F1}";
}

/// <summary>any of several goals (e.g. the nearest of several ore blocks).</summary>
public sealed class GoalAny : IGoal
{
    public IReadOnlyList<IGoal> Goals { get; }
    public GoalAny(IEnumerable<IGoal> goals) => Goals = goals.ToList();
    public bool IsEnd(int x, int y, int z)
    {
        foreach (var g in Goals) if (g.IsEnd(x, y, z)) return true;
        return false;
    }
    public double Heuristic(int x, int y, int z)
    {
        double best = double.MaxValue;
        foreach (var g in Goals) best = Math.Min(best, g.Heuristic(x, y, z));
        return best;
    }
    // the navigator treats goals with the same text as the same goal, so list them all
    public override string ToString() => "any of [" + string.Join("; ", Goals) + "]";
}

/// <summary>get to a y level (anywhere).</summary>
public sealed record GoalY(int Y) : IGoal
{
    public bool IsEnd(int x, int y, int z) => y == Y;
    public double Heuristic(int x, int y, int z) => GoalMath.Estimate(0, Y - y, 0);
    public override string ToString() => $"y {Y}";
}

/// <summary>get to a column (any height).</summary>
public sealed record GoalXZ(int X, int Z, double Radius = 1) : IGoal
{
    public bool IsEnd(int x, int y, int z) => Mth.Square(x - X) + Mth.Square(z - Z) <= Radius * Radius;
    public double Heuristic(int x, int y, int z) => GoalMath.Estimate(X - x, 0, Z - z);
    public override string ToString() => $"xz {X} {Z} r{Radius:F0}";
}

/// <summary>get at least <see cref="Distance"/> blocks away from a point (fleeing).</summary>
public sealed record GoalAway(double X, double Y, double Z, double Distance) : IGoal
{
    public bool IsEnd(int x, int y, int z) => Mth.Square(x + 0.5 - X) + Mth.Square(z + 0.5 - Z) >= Distance * Distance;
    public double Heuristic(int x, int y, int z)
    {
        double d = Math.Sqrt(Mth.Square(x + 0.5 - X) + Mth.Square(z + 0.5 - Z));
        return Math.Max(0, Distance - d) * PathContext.SprintCost;
    }
    public override string ToString() => $"away from {X:F0} {Z:F0} d{Distance:F0}";
}

/// <summary>get out of a square (spawn protection): more than <see cref="Radius"/> + margin blocks from the centre on x or z.</summary>
public sealed record GoalOutsideSquare(int X, int Z, int Radius, int Margin = 2) : IGoal
{
    private int Out(int x, int z) => Math.Max(Math.Abs(x - X), Math.Abs(z - Z)) - Radius;
    public bool IsEnd(int x, int y, int z) => Out(x, z) > Margin;
    public double Heuristic(int x, int y, int z) => Math.Max(0, Margin + 1 - Out(x, z)) * PathContext.SprintCost;
    public override string ToString() => $"outside {X} {Z} r{Radius} m{Margin}";
}

/// <summary>reach a block while standing at or above a height (pour into a pool from its shore, not from below).</summary>
public sealed record GoalReachAbove(int X, int Y, int Z, double Reach, int MinFeetY) : IGoal
{
    private readonly GoalReach _reach = new(X, Y, Z, Reach);
    public bool IsEnd(int x, int y, int z) => y >= MinFeetY && _reach.IsEnd(x, y, z);
    public double Heuristic(int x, int y, int z) =>
        Math.Max(_reach.Heuristic(x, y, z), y < MinFeetY ? (MinFeetY - y) * 9.0 : 0);
    public override string ToString() => $"reach {X} {Y} {Z} r{Reach:F1} from y>={MinFeetY}";
}

/// <summary>reach a block while standing outside a set of cells (building a structure from outside it).</summary>
public sealed class GoalReachOutside : IGoal
{
    private readonly GoalReach _reach;
    private readonly HashSet<BlockPos> _outside;
    /// <summary>which cells (order free), for the text: two sets of the same size are not the same goal.</summary>
    private readonly long _cellsHash;
    public GoalReachOutside(BlockPos p, double reach, HashSet<BlockPos> outside)
    {
        _reach = new GoalReach(p, reach);
        _outside = outside;
        const long Mix = unchecked((long)0x9E3779B97F4A7C15UL);
        foreach (var c in outside) _cellsHash += unchecked(c.Pack() * Mix) >>> 7;
    }
    public bool IsEnd(int x, int y, int z) =>
        _reach.IsEnd(x, y, z) && !_outside.Contains(new BlockPos(x, y, z)) && !_outside.Contains(new BlockPos(x, y + 1, z));
    public double Heuristic(int x, int y, int z) => _reach.Heuristic(x, y, z);
    public override string ToString() => $"outside {_outside.Count} cells #{_cellsHash:x}, " + _reach;
}
