using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>walks to a container block (crafting table, furnace, chest) and right clicks it until its screen opens.</summary>
public sealed class OpenBlockTask : BotTask
{
    private readonly BlockPos _pos;
    private readonly Func<string, bool> _menuOk;
    private int _clickTicks;
    private int _clicks, _unusable;

    public OpenBlockTask(BlockPos pos, Func<string, bool> menuOk)
    {
        _pos = pos;
        _menuOk = menuOk;
    }

    public override string Name => "opening " + _pos;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (!bot.CanEdit(_pos)) return Fail($"{_pos} is inside spawn protection (cannot open it)");
        var open = bot.Inventory.Open;
        if (open != null && _menuOk(open.MenuType) && open.ContentsReceived) return TaskStatus.Done;
        if (open != null && !_menuOk(open.MenuType)) bot.Inventory.CloseContainer();

        double reach = Math.Sqrt(_pos.DistSqr(bot.Body.EyePosition));
        if (reach > 4.3)
        {
            Run(new GoToTask(new GoalReach(_pos, 3.8), "container", timeoutTicks: 20 * 90));
            return TaskStatus.Running;
        }
        if (_clickTicks > 0) { _clickTicks--; return TaskStatus.Running; }
        if (!bot.Placer.Use(_pos))
        {
            // the click never went out (not looking at it yet, nothing to click from here): not for ever
            if (++_unusable > 20 * 20) return Fail("cannot click the container at " + _pos);
            return TaskStatus.Running;
        }
        _unusable = 0;
        _clickTicks = 15;
        if (++_clicks > 5) return Fail("container at " + _pos + " does not open");
        return TaskStatus.Running;
    }
}
