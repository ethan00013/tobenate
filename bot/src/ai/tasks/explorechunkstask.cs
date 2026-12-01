using Tobenate.Pathing;
using Tobenate.Physics;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// explores by heading for land it has never loaded: every chunk the server sends is scanned by the block index
/// (underground included), so walking toward unseen chunks is the fastest way to find a structure such as a nether
/// fortress. each leg is ~64 blocks; directions that keep showing new chunks win, blocked ones are turned away from.
/// </summary>
public sealed class ExploreChunksTask : BotTask
{
    private readonly Func<bool> _found;
    private readonly string _what;
    private readonly int _maxLegs;
    private int _legs;
    private double _heading = double.NaN;
    private readonly List<double> _blocked = new();   // headings whose leg failed (last few)

    public ExploreChunksTask(string what, Func<bool> found, int maxLegs = 16)
    {
        _what = what;
        _found = found;
        _maxLegs = maxLegs;
    }

    public override string Name => $"exploring for {_what} (leg {_legs}/{_maxLegs})";

    /// <summary>toward the most never-loaded chunks (the shared coverage map, see <see cref="ExploreCoverage"/>).</summary>
    private double PickHeading(Brain brain) => ExploreCoverage.PickHeading(brain.Bot, scanned: true, _heading, _blocked);

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        if (_found()) return TaskStatus.Done;
        if (_legs >= _maxLegs) return Fail($"explored {_legs} legs but found no {_what}");
        _legs++;
        var bot = brain.Bot;
        var p = bot.Body.Pos;
        _heading = PickHeading(brain);
        var (x, z) = bot.Level.Border.ClampInto(p.X + Math.Cos(_heading) * 64, p.Z + Math.Sin(_heading) * 64, 8);
        Run(new GoToTask(new GoalXZ((int)x, (int)z, 6), _what == "" ? "new land" : "new land (" + _what + ")",
            new NavOptions { MaxNodes = 30000 }, 20 * 100));
        return TaskStatus.Running;
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (status == TaskStatus.Failed)
        {
            // blocked (lava sea, cliff): steer away from that direction for the next legs
            _blocked.Add(_heading);
            if (_blocked.Count > 4) _blocked.RemoveAt(0);
        }
        return _found() ? TaskStatus.Done : TaskStatus.Running;
    }
}
