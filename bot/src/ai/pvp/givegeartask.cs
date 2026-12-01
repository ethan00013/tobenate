using Tobenate.Ai.Tasks;
using Tobenate.Manage;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;
using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;

namespace Tobenate.Ai.Pvp;

/// <summary>
/// takes a spare piece of gear over to a teammate and throws it at their feet, the way a player hands kit over: walk
/// up to them, look at them, drop it. the fleet is told it is theirs (<see cref="Coordinator.NoteGift"/>) so nobody
/// else picks it up, and they come for it (<see cref="War.WarTask"/>).
/// </summary>
public sealed class GiveGearTask : BotTask
{
    private readonly string _to;
    private readonly string _item;
    private readonly string _role;
    private int _thrownAt = -1;

    private readonly int _count;
    /// <summary>how far the mate may be before the hand-over is given up (blocks).</summary>
    public double MaxRange { get; init; } = Constants.GiveRange * 1.5;

    /// <param name="count">how many to hand over (0: the whole stack).</param>
    public GiveGearTask(string to, string item, string role, int count = 0)
    {
        _to = to;
        _item = item;
        _role = role;
        _count = count;
    }

    public override string Name => $"giving {_item.Replace('_', ' ')} to {_to}";

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (_thrownAt >= 0)
        {
            // a moment for the throw to go out before anything else picks the bag up
            return Age - _thrownAt > 20 ? TaskStatus.Done : TaskStatus.Running;
        }
        if (Age > Constants.GiveTimeoutTicks * Math.Max(1, MaxRange / (Constants.GiveRange * 1.5))) return Fail($"could not get to {_to}");
        var mate = bot.Entities.PlayerNamed(_to);
        var at = mate?.Position ?? Coordinator.KitPos(_to);
        if (at == null) return Fail($"{_to} is not around");
        double d = at.Value.DistanceTo(bot.Body.Pos);
        if (d > MaxRange) return Fail($"{_to} went too far");
        if (mate == null || d > Constants.GiveThrowDistance)
        {
            var goal = new GoalNear(World.BlockPos.Of(at.Value), 2);
            if (bot.Nav.Goal is not GoalNear g || Math.Abs(g.X - goal.X) + Math.Abs(g.Z - goal.Z) > 2 || !bot.Nav.Active)
                bot.Nav.GoTo(goal, new NavOptions { MaxNodes = 8000 });
            bot.Nav.Tick(ref input);
            return TaskStatus.Running;
        }
        bot.Nav.Stop();
        input = PlayerInput.None;
        if (bot.Inventory.Busy) return TaskStatus.Running;
        int slot = bot.Inventory.Inv.FindSlot(s => s.Name == _item && !s.WornOut);
        if (slot < 0) return Fail($"no {_item} left to give");
        // look at their feet: a throw goes where we look and lands about two blocks out
        bot.Look.LookAtPoint(mate.Position.Add(0, 0.2, 0));
        if (bot.Look.RemainingDegrees > 8) return TaskStatus.Running;
        Coordinator.NoteGift(bot.Config.Username, _to, _item, _role, mate.Position, thrown: true);
        brain.Bag.RecentDrops.Add((bot.Body.EyePosition, bot.TickCount, _item));   // (so we do not pick it back up)
        int have = bot.Inventory.Inv[slot].Count;
        bot.Inventory.Run("give " + _item, _count > 0 && _count < have ? bot.Inventory.DropSome(slot, _count) : bot.Inventory.DropStack(slot));
        brain.Say($"{_to}, take this {_item.Replace('_', ' ')}", important: false);
        Log.Info($"[fleet] {bot.Config.Username} gave {_item} to {_to}");
        _thrownAt = Age;
        return TaskStatus.Running;
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        brain.Bot.Nav.Stop();
    }
}
