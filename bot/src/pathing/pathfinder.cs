using System.Diagnostics;
using Tobenate.World;

namespace Tobenate.Pathing;

public sealed record PathStep(BlockPos Pos, MoveType Move);

public sealed class Path
{
    public List<PathStep> Steps { get; }
    /// <summary>true when the last step satisfies the goal; false for a partial path towards it.</summary>
    public bool ReachesGoal { get; }
    public double Cost { get; }
    public Path(List<PathStep> steps, bool reaches, double cost)
    {
        Steps = steps;
        ReachesGoal = reaches;
        Cost = cost;
    }
    public BlockPos End => Steps[^1].Pos;
    public override string ToString() => $"{Steps.Count} steps, {Cost / 20:F1}s{(ReachesGoal ? "" : " (partial)")}";
}

/// <summary>
/// A* over feet positions using <see cref="Moves"/>. runs incrementally: <see cref="Step"/> expands a bounded
/// number of nodes so a long search spreads over several ticks instead of freezing the bot. when the node budget
/// runs out it returns the best partial path (the explored node closest to the goal), like Baritone does.
/// </summary>
public sealed class PathSearch
{
    private sealed class Node
    {
        public int X, Y, Z;
        public double G, H;
        public Node? Parent;
        public MoveType Move;
        public int HeapIndex = -1;
        public bool Closed;
        public double F => G + H * Weight;
    }

    private const double Weight = 1.4;
    private readonly PathContext _ctx;
    private readonly IGoal _goal;
    private readonly int _maxNodes;
    private readonly Dictionary<long, Node> _nodes;
    private readonly List<Node> _heap;
    private readonly List<Move> _scratch = new(32);
    private Node? _best;
    private int _expanded;
    private readonly Stopwatch _watch = new();

    public bool Done { get; private set; }
    public Path? Result { get; private set; }
    public int Expanded => _expanded;
    public double ElapsedMs => _watch.Elapsed.TotalMilliseconds;
    public IGoal Goal => _goal;
    /// <summary>where the search starts.</summary>
    public BlockPos Start { get; }

    public PathSearch(PathContext ctx, BlockPos start, IGoal goal, int maxNodes = 60000)
    {
        _ctx = ctx;
        _goal = goal;
        Start = start;
        _maxNodes = maxNodes;
        // sized up front: a search sees a few nodes per expansion, growing the tables over and over was most of its garbage
        _nodes = new Dictionary<long, Node>(Math.Clamp(maxNodes, 1024, 16384));
        _heap = new List<Node>(Math.Clamp(maxNodes / 4, 256, 4096));
        var n = new Node { X = start.X, Y = start.Y, Z = start.Z, G = 0, H = goal.Heuristic(start.X, start.Y, start.Z), Move = MoveType.Start };
        _nodes[PathContext.Pack(start)] = n;
        Push(n);
        _best = n;
    }

    /// <summary>expands nodes until finished or the time budget is used. returns true when done.</summary>
    public bool Step(double budgetMs)
    {
        if (Done) return true;
        _watch.Start();
        var sw = Stopwatch.StartNew();
        try
        {
            while (_heap.Count > 0)
            {
                if ((_expanded & 63) == 0 && sw.Elapsed.TotalMilliseconds > budgetMs) return false;
                var cur = Pop();
                cur.Closed = true;
                if (_goal.IsEnd(cur.X, cur.Y, cur.Z))
                {
                    Finish(cur, true);
                    return true;
                }
                if (++_expanded > _maxNodes) break;
                if (cur.H < _best!.H || (cur.H == _best.H && cur.G < _best.G)) _best = cur;

                _scratch.Clear();
                Moves.Neighbors(_ctx, cur.X, cur.Y, cur.Z, _scratch);
                foreach (var m in _scratch)
                {
                    if (double.IsInfinity(m.Cost) || double.IsNaN(m.Cost)) continue;
                    long key = PathContext.Pack(m.X, m.Y, m.Z);
                    double g = cur.G + m.Cost;
                    if (_nodes.TryGetValue(key, out var n))
                    {
                        if (n.Closed || g >= n.G - 1e-6) continue;
                        n.G = g;
                        n.Parent = cur;
                        n.Move = m.Type;
                        Update(n);
                    }
                    else
                    {
                        n = new Node { X = m.X, Y = m.Y, Z = m.Z, G = g, H = _goal.Heuristic(m.X, m.Y, m.Z), Parent = cur, Move = m.Type };
                        _nodes[key] = n;
                        Push(n);
                    }
                }
            }
            // exhausted or out of nodes: best effort
            Finish(_best!, false);
            return true;
        }
        finally
        {
            _watch.Stop();
        }
    }

    private void Finish(Node end, bool reached)
    {
        Done = true;
        var steps = new List<PathStep>();
        for (var n = end; n != null; n = n.Parent) steps.Add(new PathStep(new BlockPos(n.X, n.Y, n.Z), n.Move));
        steps.Reverse();
        Result = steps.Count > 1 || reached ? new Path(steps, reached, end.G) : null;
    }

    // ------------------------------------------------------------------ binary heap on F

    private void Push(Node n)
    {
        n.HeapIndex = _heap.Count;
        _heap.Add(n);
        Up(n.HeapIndex);
    }

    private Node Pop()
    {
        var top = _heap[0];
        var last = _heap[^1];
        _heap.RemoveAt(_heap.Count - 1);
        if (_heap.Count > 0)
        {
            _heap[0] = last;
            last.HeapIndex = 0;
            Down(0);
        }
        top.HeapIndex = -1;
        return top;
    }

    private void Update(Node n)
    {
        if (n.HeapIndex < 0) Push(n);
        else Up(n.HeapIndex);
    }

    private void Up(int i)
    {
        var n = _heap[i];
        while (i > 0)
        {
            int p = (i - 1) >> 1;
            if (_heap[p].F <= n.F) break;
            _heap[i] = _heap[p];
            _heap[i].HeapIndex = i;
            i = p;
        }
        _heap[i] = n;
        n.HeapIndex = i;
    }

    private void Down(int i)
    {
        var n = _heap[i];
        int count = _heap.Count;
        while (true)
        {
            int l = 2 * i + 1;
            if (l >= count) break;
            int r = l + 1;
            int c = r < count && _heap[r].F < _heap[l].F ? r : l;
            if (_heap[c].F >= n.F) break;
            _heap[i] = _heap[c];
            _heap[i].HeapIndex = i;
            i = c;
        }
        _heap[i] = n;
        n.HeapIndex = i;
    }
}
