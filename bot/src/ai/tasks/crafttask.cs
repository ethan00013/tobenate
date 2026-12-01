using Tobenate.Data;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// crafts a recipe: in the 2x2 inventory grid when it fits, otherwise at a crafting table (a known one nearby, or
/// one placed from the inventory). ingredients must already be in the inventory.
/// </summary>
public sealed class CraftTask : BotTask
{
    private readonly Recipe _recipe;
    private readonly int _times;
    private int _phase;
    private int _before;
    private BlockPos? _table;
    private bool _placedTable;

    public CraftTask(Recipe recipe, int times)
    {
        _recipe = recipe;
        _times = Math.Max(1, times);
    }

    public override string Name => $"crafting {_recipe.Count * _times} {_recipe.Result.Replace('_', ' ')}";

    protected override void Start(Brain brain) => _before = brain.Bot.Inventory.Inv.Count(_recipe.Result);

    public static BlockPos? NearbyTable(Brain brain, double range = Constants.TableRadius) =>
        Workstations.Table(brain.Bot, brain.Bot.Body.Pos, range);

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory;
        switch (_phase)
        {
            case 0:
                // a full bag: free a slot BEFORE a crafting table is opened (making room does nothing with a window open,
                // so a table recipe with a full bag never finished)
                if (inv.Inv.EmptySlotCount() == 0 && inv.Inv.RoomFor(_recipe.Result) < _recipe.Count * _times)
                {
                    if (Age > 20 * 30) return Fail("inventory full, cannot craft");
                    if (inv.Open != null) inv.CloseContainer();
                    else if (!inv.Busy) brain.Bag.MakeRoom(force: true);
                    return TaskStatus.Running;
                }
                if (!_recipe.NeedsTable)
                {
                    if (inv.Open != null) { inv.CloseContainer(); return TaskStatus.Running; }
                    _phase = 3;
                    return TaskStatus.Running;
                }
                _table = NearbyTable(brain);
                if (_table == null)
                {
                    if (!inv.Inv.Has("crafting_table")) return Fail("no crafting table");
                    var place = new PlaceUtilityTask("crafting_table");
                    Run(place);
                    _placedTable = true;
                    _phase = 1;
                    return TaskStatus.Running;
                }
                _phase = 2;
                return TaskStatus.Running;
            case 1:
                _table = NearbyTable(brain, 8);
                if (_table == null) return Fail("table vanished");
                _phase = 2;
                return TaskStatus.Running;
            case 2:
                if (inv.Open is { IsCraftingTable: true, ContentsReceived: true })
                {
                    bot.Memory.Remember("crafting_table", _table!.Value, ours: false);
                    _phase = 3;
                    return TaskStatus.Running;
                }
                Run(new OpenBlockTask(_table!.Value, m => m == "crafting"));
                return TaskStatus.Running;
            case 3:
                if (inv.Busy) return TaskStatus.Running;
                // the result needs somewhere to go (a full inventory leaves it, and half the recipe, in the grid)
                // (an empty slot is not needed when the result merges into a stack we already hold: sticks, planks, arrows)
                if (inv.Inv.EmptySlotCount() == 0 && inv.Inv.RoomFor(_recipe.Result) < _recipe.Count * _times)
                {
                    if (Age > 20 * 30) return Fail("inventory full, cannot craft");
                    brain.Bag.MakeRoom(force: true);
                    return TaskStatus.Running;
                }
                inv.Run("craft " + _recipe.Result, inv.Craft(_recipe, _times));
                _phase = 4;
                return TaskStatus.Running;
            case 4:
                if (inv.Busy) return TaskStatus.Running;
                if (inv.LastScriptFailed)
                {
                    if (inv.Open != null) inv.CloseContainer();
                    return Fail("crafting failed: " + inv.LastError);
                }
                _phase = 5;
                return TaskStatus.Running;
            case 6:
                return TaskStatus.Done;
            default:
                if (inv.Open != null) inv.CloseContainer();
                int now = inv.Inv.Count(_recipe.Result);
                if (now <= _before && Age < 40) return TaskStatus.Running;   // updates still arriving
                if (now <= _before) return Fail($"crafted nothing ({_recipe.Result})");
                bot.Memory.Count("crafted_" + _recipe.Result, now - _before);
                // a table we put down just for this goes back in the bag, like a player carrying one around
                if (_placedTable && _table is { } t && Tobenate.Data.GameData.BlockName(bot.Level.GetState(t.X, t.Y, t.Z)) == "crafting_table")
                {
                    _placedTable = false;
                    _phase = 6;
                    bot.Memory.Forget(t);
                    Run(new MineBlockTask(t));
                    return TaskStatus.Running;
                }
                return TaskStatus.Done;
        }
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (_phase == 6) return TaskStatus.Done;   // picking the table back up is a bonus; the craft is done
        return base.OnChildDone(brain, child, status);
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        if (brain.Bot.Inventory.Open != null && !brain.Bot.Inventory.Busy) brain.Bot.Inventory.CloseContainer();
    }
}
