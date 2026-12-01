using Tobenate.Ai.Goals;
using Tobenate.Ai.Survival;
using Tobenate.Ai.Tasks;
using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;
using Tobenate.Physics;

namespace Tobenate.Ai.Pvp;

/// <summary>
/// gets a list of items (sword, armor, shield...) before a fight, plus food to heal with. the items go through a
/// <see cref="KitTask"/> in the order a player gets them (stone tools before iron, iron pickaxe before diamonds),
/// so the bot is never wandering around unarmed while it mines for better kit. after fifteen minutes it stops and
/// lets the fight start with what it has.
/// </summary>
public sealed class GearUpTask : BotTask
{
    private readonly string[] _items;
    private readonly int _foodWanted;
    private int _foodFailures, _kitFailures;
    private string _current = "";
    private string? _lastKitFailure;

    private const int TimeLimit = 20 * 60 * 15;

    public GearUpTask(string[] items, int foodWanted = 24)
    {
        _items = items;
        _foodWanted = foodWanted;
    }

    /// <summary>
    /// where the hunt is: a food run that has taken the bot farther than <see cref="FoodRange"/> from here, with some
    /// food already carried, is cut short (two bots were found 500 blocks out looking for cows mid hunt).
    /// </summary>
    public Util.Vec3? Home { get; init; }
    private const double FoodRange = 160;

    protected override bool Interrupts(Brain brain, BotTask child)
    {
        if (Home is not { } home || child is not FoodTask) return false;
        var pos = brain.Bot.Body.Pos;
        double d = Math.Sqrt(Util.Mth.Square(pos.X - home.X) + Util.Mth.Square(pos.Z - home.Z));
        if (d <= FoodRange || brain.Knowledge.FoodPoints() < 6) return false;
        brain.Say("far enough for food, heading back", important: false);
        _foodFailures = 2;
        return true;
    }

    public override string Name => "gearing up" + (_current.Length > 0 ? ": " + _current : "");

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        if (Age > TimeLimit) { brain.Say("that's enough preparing for now", important: false); return TaskStatus.Done; }

        var kit = new KitTask("gear", Progression.WithPrerequisites(_items), new Upkeep { FoodGoal = _foodWanted, FoodMinimum = Math.Clamp(_foodWanted / 2, Constants.GearUpFoodFloor, 20) });
        if (!kit.Complete(brain) && _kitFailures < 2)
        {
            _current = string.Join(", ", kit.Missing(brain).Select(m => m.Item.Replace('_', ' ')));
            Run(kit);
            return TaskStatus.Running;
        }
        if (brain.Knowledge.FoodPoints() < _foodWanted && _foodFailures < 2)
        {
            _current = "food to heal with";
            Run(new FoodTask(_foodWanted + 6));
            return TaskStatus.Running;
        }
        // the kit could not be had: say so (a "done" here had the hunt start it again every 5 s for six minutes)
        if (!kit.Complete(brain) && _kitFailures >= 2) return Fail(_lastKitFailure ?? "cannot get the kit");
        return TaskStatus.Done;
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (status == TaskStatus.Failed)
        {
            if (child is FoodTask) _foodFailures++; else { _kitFailures++; _lastKitFailure = child.FailReason; }
            brain.Say($"{child.Name} failed: {child.FailReason}", important: false);
        }
        return TaskStatus.Running;
    }
}
