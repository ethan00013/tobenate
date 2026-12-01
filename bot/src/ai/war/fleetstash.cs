using Tobenate.Ai.Pvp;
using Tobenate.Ai.Tasks;
using TaskStatus = Tobenate.Ai.Tasks.TaskStatus;
using Tobenate.Data;
using Tobenate.Inventory;
using Tobenate.Manage;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.War;

/// <summary>
/// the fleet's shared chests at home. a bot near home puts in what it does not need (iron past its own kit, diamonds,
/// gold, food past <see cref="Constants.FoodKeepPoints"/>, gear nobody close by is short of) and takes out what its
/// kit lacks (iron, a better piece, food). what each chest holds is noted for the whole fleet every time one of us
/// closes it, so a bot 200 blocks out knows there is iron waiting at home. the first deposit places the chest.
/// a death between the cave and home no longer loses the iron: it went in the chest the last time the bot passed.
/// </summary>
public sealed class FleetStashTask : BotTask
{
    private readonly bool _deposit;
    private readonly Dictionary<string, int> _want;
    private int _phase;
    private BlockPos? _chest;
    private bool _triedObtain;
    private PlaceUtilityTask? _placing;
    private int _moved;
    private bool _walked;

    private FleetStashTask(bool deposit, Dictionary<string, int> want)
    {
        _deposit = deposit;
        _want = want;
    }

    public override string Name => _deposit ? "putting my spare things in the fleet stash" : "taking " + string.Join(", ", _want.Keys.Select(k => k.Replace('_', ' '))) + " from the fleet stash";
    public override bool AllowsDetours => false;

    // ------------------------------------------------------------------ what goes in, what comes out

    /// <summary>valuables a fighter carries no more of than it needs (everything past that is the fleet's).</summary>
    private static readonly string[] Valuables = { "diamond", "gold_ingot", "raw_gold", "emerald", "lapis_lazuli", "redstone", "obsidian" };

    /// <summary>what this bot holds and does not need: item -> how many to put in.</summary>
    public static Dictionary<string, int> Surplus(Brain brain)
    {
        var inv = brain.Bot.Inventory.Inv;
        var put = new Dictionary<string, int>();
        void Add(string item, int n) { if (n > 0) put[item] = put.GetValueOrDefault(item) + n; }
        int ironNeed = WarKit.IronNeeded(inv);
        Add("iron_ingot", inv.Count("iron_ingot") - ironNeed - 2);
        if (ironNeed == 0) Add("raw_iron", inv.Count("raw_iron"));
        foreach (var v in Valuables) Add(v, inv.Count(v));
        Add("coal", inv.Count("coal") - 16);
        // food: keep the best of it up to the keep line, the rest is the fleet's
        int points = 0;
        foreach (var (item, count) in inv.Summary().Where(kv => GameData.Item(kv.Key)?.Food is { } f && f.Nutrition > 0 && !brain.Knowledge.IsJunk(kv.Key))
                     .OrderByDescending(kv => GameData.Item(kv.Key)!.Food!.Nutrition))
        {
            int each = GameData.Item(item)!.Food!.Nutrition;
            int keep = Math.Clamp((Constants.FoodKeepPoints - points + each - 1) / each, 0, count);
            points += keep * each;
            Add(item, count - keep);
        }
        // gear: spare pieces none of us close by would fight better with (those are handed over instead)
        var bot = brain.Bot;
        foreach (var (_, st, _, _) in GearShare.Spares(inv))
            if (Coordinator.NeediestFor(bot.Config.Username, st.Info!, bot.Body.Pos, bot.Level.DimensionName, Constants.GiveRange) == null)
                Add(st.Name, st.Count);
        return put;
    }

    /// <summary>what the stash holds that this bot's kit lacks: item -> how many to take.</summary>
    public static Dictionary<string, int> Wanted(Brain brain, Dictionary<string, int> stash)
    {
        var inv = brain.Bot.Inventory.Inv;
        var take = new Dictionary<string, int>();
        int iron = WarKit.IronNeeded(inv) - inv.Count("iron_ingot");
        if (iron > 0 && stash.GetValueOrDefault("iron_ingot") > 0) take["iron_ingot"] = Math.Min(iron, stash["iron_ingot"]);
        var best = GearShare.Best(inv);
        foreach (var (item, n) in stash)
            if (n > 0 && GearShare.Gain(best, GameData.Item(item)) > 0) take[item] = 1;
        int food = brain.Knowledge.FoodPoints();
        if (food < Constants.ReadyFood + 8)
            foreach (var (item, n) in stash.Where(kv => GameData.Item(kv.Key)?.Food is { Nutrition: >= 2, HasEffects: false }).OrderByDescending(kv => GameData.Item(kv.Key)!.Food!.Nutrition))
            {
                int each = GameData.Item(item)!.Food!.Nutrition;
                int k = Math.Min(n, (Constants.ReadyFood + 16 - food + each - 1) / each);
                if (k <= 0) break;
                take[item] = k;
                food += k * each;
            }
        return take;
    }

    public static FleetStashTask Deposit(Brain brain) => new(true, Surplus(brain));
    public static FleetStashTask Withdraw(Dictionary<string, int> items) => new(false, items);

    /// <summary>take food (any) worth this many points.</summary>
    public static FleetStashTask TakeFood(int points) => new(false, new Dictionary<string, int> { ["*food"] = points });

    // ------------------------------------------------------------------ the errand

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        string server = Coordinator.ServerOf(bot);
        var inv = bot.Inventory;
        if (Age > 20 * 420) return Fail("the stash errand took too long");
        switch (_phase)
        {
            case 0:
            {
                if (_deposit && _want.Count == 0) return TaskStatus.Done;
                var home = Coordinator.HomeOf(server);
                if (home == null) return Fail("no home");
                // the stash chest nearest home that is still there
                foreach (var (p, _) in Coordinator.StashChests(server).OrderBy(c => c.Pos.DistSqr(home.Pos.Center)))
                {
                    if (bot.Level.HasChunk(p.X, p.Z) && GameData.BlockName(bot.Level.GetState(p.X, p.Y, p.Z)) is not ("chest" or "barrel"))
                    {
                        Coordinator.ForgetStash(server, p);
                        continue;
                    }
                    if (!_deposit || !Full(server, p)) { _chest = p; break; }
                }
                if (_chest != null) { _phase = 2; return TaskStatus.Running; }
                if (!_deposit) return Fail("no stash");
                // the first deposit makes the stash: a chest by the home
                if (bot.Body.Pos.DistanceTo(home.Pos.Center) > 6)
                {
                    Run(new GoToTask(new GoalNear(home.Pos, 3), "home", new NavOptions { MaxNodes = 20000 }, 20 * 120));
                    return TaskStatus.Running;
                }
                if (!inv.Inv.Has("chest"))
                {
                    if (_triedObtain) return Fail("no chest for the stash");
                    // (only when a chest is a minute's work: three bots left a strike to explore a superflat for logs)
                    var plan = brain.Planner.Plan("chest", 1);
                    if (!plan.Possible || plan.Seconds > 90) return Fail("a chest is not cheap here");
                    _triedObtain = true;
                    Run(new ObtainTask("chest", 1));
                    return TaskStatus.Running;
                }
                _placing = new PlaceUtilityTask("chest");
                _phase = 1;
                Run(_placing);
                return TaskStatus.Running;
            }
            case 1:
                if (_placing?.Placed is not { } placed) return Fail("could not place the stash chest");
                _chest = placed;
                Coordinator.NoteStash(server, placed, new Dictionary<string, int>());
                brain.Say($"made the fleet's stash at {placed}", important: false);
                _phase = 2;
                return TaskStatus.Running;
            case 2:
                if (inv.Open is { IsChest: true, ContentsReceived: true }) { _phase = 3; return TaskStatus.Running; }
                // far from it: the walk home first, with a search sized for it (opening the chest from 300 blocks out
                // had a short search fail and start again for twenty minutes)
                if (!_walked && bot.Body.Pos.DistanceTo(_chest!.Value.Center) > 12)
                {
                    _walked = true;
                    Run(new GoToTask(new GoalNear(_chest.Value, 3), "the stash", new NavOptions { MaxNodes = 40000 }, 20 * 300));
                    return TaskStatus.Running;
                }
                Run(new OpenBlockTask(_chest!.Value, m => m.StartsWith("generic_9x")));
                return TaskStatus.Running;
            case 3:
            {
                if (inv.Busy) return TaskStatus.Running;
                var open = inv.Open;
                if (open == null || !open.IsChest) { _phase = 2; return TaskStatus.Running; }
                var want = _deposit ? Surplus(brain) : _want;   // (afresh: the bag changed on the way)
                inv.Run(_deposit ? "stash deposit" : "stash withdraw", _deposit ? Put(brain, open, want) : Take(brain, open, want));
                _phase = 4;
                return TaskStatus.Running;
            }
            default:
            {
                if (inv.Busy) return TaskStatus.Running;
                if (inv.Open is { } open)
                {
                    var contents = new Dictionary<string, int>();
                    for (int i = 0; i < open.OwnSlots; i++)
                        if (!open.Slots[i].IsEmpty) contents[open.Slots[i].Name] = contents.GetValueOrDefault(open.Slots[i].Name) + open.Slots[i].Count;
                    Coordinator.NoteStash(server, _chest!.Value, contents);
                    inv.CloseContainer();
                }
                if (_moved > 0)
                    brain.Say(_deposit ? $"put {_moved} things in the fleet stash" : $"took {_moved} things from the fleet stash", important: false);
                return _moved > 0 || _deposit ? TaskStatus.Done : Fail("the stash did not have it any more");
            }
        }
    }

    private static bool Full(string server, BlockPos p) =>
        Coordinator.StashChests(server).FirstOrDefault(c => c.Pos == p).Contents is { } c && c.Count >= 26;

    private IEnumerable<InvStep> Put(Brain brain, ContainerView open, Dictionary<string, int> want)
    {
        var inv = brain.Bot.Inventory.Inv;
        foreach (var (item, n) in want)
        {
            int left = n;
            // whole stacks of it from the bag (shift-click), while the surplus covers them
            for (int s = open.OwnSlots; s < open.Slots.Length && left > 0; s++)
            {
                var st = open.Slots[s];
                if (st.IsEmpty || st.Name != item || st.Count > left && st.MaxStack > 1) continue;
                left -= st.Count;
                _moved += st.Count;
                yield return new ClickStep(s, 0, ClickMode.QuickMove);
            }
        }
    }

    private IEnumerable<InvStep> Take(Brain brain, ContainerView open, Dictionary<string, int> want)
    {
        var inv = brain.Bot.Inventory.Inv;
        int foodLeft = want.GetValueOrDefault("*food");
        for (int i = 0; i < open.OwnSlots; i++)
        {
            var st = open.Slots[i];
            if (st.IsEmpty || inv.RoomFor(st.Name) <= 0) continue;
            bool food = foodLeft > 0 && st.Info?.Food is { Nutrition: >= 2, HasEffects: false };   // (raw meat too: it is what the stash mostly holds)
            if (!food && want.GetValueOrDefault(st.Name) <= 0) continue;
            if (food) foodLeft -= st.Count * st.Info!.Food!.Nutrition;
            else want[st.Name] -= st.Count;
            _moved += st.Count;
            yield return new ClickStep(i, 0, ClickMode.QuickMove);
        }
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (status == TaskStatus.Failed)
        {
            if (child is OpenBlockTask && _chest is { } c) Coordinator.ForgetStash(Coordinator.ServerOf(brain.Bot), c);
            return Fail(child.FailReason);
        }
        return TaskStatus.Running;
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        if (brain.Bot.Inventory.Open != null && !brain.Bot.Inventory.Busy) brain.Bot.Inventory.CloseContainer();
    }
}
