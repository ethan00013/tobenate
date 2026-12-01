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
/// a raid on an enemy base while its owners are away: walk in, look the place over (every chest, barrel, furnace,
/// smoker, shulker box and bed in loaded chunks), open each container one of the other raiders has not taken,
/// take what is worth having (gear, iron, diamonds, food, ores, what a furnace is cooking and its fuel) and break
/// their beds, so the next time they die they wake up at world spawn and walk home to empty chests. the loot then
/// goes round the fleet like any other (spare pieces handed to whoever gains most, the rest in our stash).
/// a raider turns back as soon as an owner comes into sight and the odds where it stands are not ours.
/// </summary>
public sealed class RaidTask : BotTask
{
    private readonly Coordinator.EnemyBase _base;
    private readonly List<BlockPos> _todo = new();
    private BlockPos? _current;
    private int _phase, _taken, _containers, _beds, _scanned, _waited;
    public int Taken => _taken;
    private long _nextThreatCheck;

    public RaidTask(Coordinator.EnemyBase b) => _base = b;

    public override string Name => $"raiding {_base.Label}" + (_taken > 0 ? $" ({_taken} items so far)" : "");
    public override bool AllowsDetours => false;
    public override bool Patient => _phase == 2;

    private static bool IsBed(string kind) => kind.EndsWith("_bed");

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        string server = Coordinator.ServerOf(bot);
        string dim = bot.Level.DimensionName;
        if (Age > Constants.RaidTimeLimit) return Finish(brain, "out of time");
        if (bot.TickCount >= _nextThreatCheck)
        {
            _nextThreatCheck = bot.TickCount + 10;
            if (OwnerComing(brain) is { } who) return Fail($"{who} came home");
        }
        if (bot.Inventory.Inv.EmptySlotCount() == 0 && !brain.Bag.MakeRoom()) return Finish(brain, "my bag is full");

        switch (_phase)
        {
            case 0:
                // there: close enough that the whole base is in loaded chunks
                if (bot.Body.Pos.DistanceTo(_base.Center) > 12)
                {
                    Run(new GoToTask(new GoalNear(BlockPos.Of(_base.Center), 6), "their base", new NavOptions { MaxNodes = 30000 }, 20 * 240));
                    return TaskStatus.Running;
                }
                _phase = 1;
                return TaskStatus.Running;
            case 1:
            {
                // what is here now (they may have built more since anyone of us saw it)
                var kinds = Coordinator.BaseBlockKinds.Concat(GameData.BlocksById.Where(b => b.Name.EndsWith("_bed") || b.Name.EndsWith("shulker_box")).Select(b => b.Name)).Distinct().ToArray();
                double r = Constants.BaseRadius + 8;
                var found = bot.Blocks.FindNearest(kinds, _base.Center, r, 128, loadedOnly: true);
                Coordinator.NoteBaseBlocks(server, dim, _base.Center, r,
                    found.Select(p => (p, GameData.BlockName(bot.Level.GetState(p.X, p.Y, p.Z)))), p => bot.Level.HasChunk(p.X, p.Z), p => IntelWatch.Natural(bot, p));
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var fresh = Coordinator.Bases(server, dim).FirstOrDefault(b => b.Center.DistanceTo(_base.Center) < Constants.BaseRadius) ?? _base;
                _todo.Clear();
                _todo.AddRange(fresh.Lootable(now).Select(b => b.Pos));
                if (Constants.RaidBreakBeds) _todo.AddRange(fresh.Beds.Select(b => b.Pos));
                // (a bed's two halves are one bed: keep the one we see first)
                var kept = new List<BlockPos>();
                foreach (var p in _todo)
                    if (!(IsBed(GameData.BlockName(bot.Level.GetState(p.X, p.Y, p.Z))) && kept.Any(o => o.Manhattan(p) == 1))) kept.Add(p);
                _todo.Clear();
                _todo.AddRange(kept);
                _scanned++;
                if (_scanned == 1) brain.Say($"in {_base.Label}: {_todo.Count} things to go through", important: false);
                _phase = 2;
                return TaskStatus.Running;
            }
            default:
            {
                // the next one: nearest first, one the other raiders have not taken
                var me = bot.Config.Username;
                var pos = bot.Body.Pos;
                _current = null;
                foreach (var p in _todo.OrderBy(p => p.DistSqr(pos)))
                    if (Coordinator.TryClaimRaid(me, p)) { _current = p; break; }
                if (_current is not { } at)
                {
                    // the rest is taken by the other raiders: wait by them a while (a raid that ended and started
                    // again every tick until their claim ran out was a log line a tick)
                    if (_todo.Count > 0 && _waited++ < 20 * 20) { bot.Nav.Stop(); return TaskStatus.Running; }
                    return _scanned < 2 ? Rescan() : Finish(brain, "nothing left");
                }
                _todo.Remove(at);
                string kind = GameData.BlockName(bot.Level.GetState(at.X, at.Y, at.Z));
                if (IsBed(kind))
                {
                    _beds++;
                    Coordinator.ForgetBaseBlock(server, dim, at);
                    Run(new MineBlockTask(at, collect: false));
                    return TaskStatus.Running;
                }
                if (!Coordinator.IsLootable(kind)) return TaskStatus.Running;   // (gone since)
                _containers++;
                Run(new TakeFromContainerTask(at, this));
                return TaskStatus.Running;
            }
        }
    }

    private TaskStatus Rescan()
    {
        _phase = 1;
        return TaskStatus.Running;
    }

    private TaskStatus Finish(Brain brain, string why)
    {
        brain.Say($"raid over ({why}): took {_taken} items from {_containers} containers" + (_beds > 0 ? $", broke {_beds} beds" : ""), important: false);
        Util.Log.Combat($"RAID {_base.Label}: {_taken} items, {_containers} containers, {_beds} beds ({why})");
        brain.Bot.Memory.Count("raids");
        _reported = true;
        return TaskStatus.Done;
    }
    private bool _reported;

    /// <summary>an owner (any enemy) in sight within the abort range whom we would not beat here, or null.</summary>
    private static string? OwnerComing(Brain brain)
    {
        var bot = brain.Bot;
        string dim = bot.Level.DimensionName.Replace("minecraft:", "");
        foreach (var e in bot.Entities.Within(bot.Body.Pos, Constants.RaidAbortRange, e => e.IsPlayer && e.Id != bot.Entities.SelfId && e.Health is not (>= 0 and <= 0.01f)))
        {
            string name = bot.Entities.NameOf(e);
            if (Coordinator.IsMember(name)) continue;
            var ours = Coordinator.SoldiersNear(bot.Config.Username, e.Position, dim, 24);
            ours.Add(FightModel.Of(bot.Inventory.Inv, bot.Status.Health));
            if (FightModel.Odds(ours, FightModel.Of(e)) < FightModel.PlanMargin) return name;
        }
        return null;
    }

    internal void Took(int n) => _taken += n;

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        var bot = brain.Bot;
        if (child is GoToTask && status == TaskStatus.Failed) return Fail("could not get into their base: " + child.FailReason);
        // (a container that would not open, a bed out of reach: on to the next)
        if (_current is { } c) Coordinator.MarkRaided(Coordinator.ServerOf(bot), bot.Level.DimensionName, c);
        return TaskStatus.Running;
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        if (brain.Bot.Inventory.Open != null && !brain.Bot.Inventory.Busy) brain.Bot.Inventory.CloseContainer();
        // called away (a new strike, a fight): what it got so far is still a raid done
        if (!_reported && (_taken > 0 || _beds > 0))
        {
            _reported = true;
            Util.Log.Combat($"RAID {_base.Label}: {_taken} items, {_containers} containers, {_beds} beds (called away)");
            brain.Bot.Memory.Count("raids");
        }
    }
}

/// <summary>opens one container (chest, barrel, furnace, smoker, shulker box) and takes what is worth having.</summary>
public sealed class TakeFromContainerTask : BotTask
{
    private readonly BlockPos _pos;
    private readonly RaidTask? _raid;
    private int _phase, _before;

    public TakeFromContainerTask(BlockPos pos, RaidTask? raid = null)
    {
        _pos = pos;
        _raid = raid;
    }

    public override string Name => "emptying the container at " + _pos;
    public override bool AllowsDetours => false;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory;
        switch (_phase)
        {
            case 0:
                _before = inv.Inv.Summary().Values.Sum();
                _phase = 1;
                Run(new OpenBlockTask(_pos, _ => true));
                return TaskStatus.Running;
            case 1:
            {
                if (inv.Busy) return TaskStatus.Running;
                var open = inv.Open;
                if (open == null || !open.ContentsReceived) { if (Age > 200) return Fail("did not open"); _phase = 0; return TaskStatus.Running; }
                inv.Run("raid container", Take(brain, open));
                _phase = 2;
                return TaskStatus.Running;
            }
            default:
            {
                if (inv.Busy) return TaskStatus.Running;
                if (inv.Open != null) inv.CloseContainer();
                int got = Math.Max(0, inv.Inv.Summary().Values.Sum() - _before);
                _raid?.Took(got);
                bot.Memory.Count("items_raided", got);
                return TaskStatus.Done;
            }
        }
    }

    /// <summary>the most valuable stacks first, while there is room. junk stays (it would only be thrown out again).</summary>
    private static IEnumerable<InvStep> Take(Brain brain, ContainerView open)
    {
        var inv = brain.Bot.Inventory.Inv;
        var slots = Enumerable.Range(0, open.OwnSlots).Where(i => !open.Slots[i].IsEmpty && !brain.Knowledge.IsJunk(open.Slots[i].Name))
            .OrderByDescending(i => Value(open.Slots[i].Info)).ToList();
        foreach (int s in slots)
        {
            var st = open.Slots[s];
            if (inv.RoomFor(st.Name) <= 0) continue;
            yield return new ClickStep(s, 0, ClickMode.QuickMove);
        }
    }

    /// <summary>how much a raider wants an item: kit and the iron for it first, then the rare things, food, the rest.</summary>
    private static double Value(ItemInfo? i)
    {
        if (i == null) return 0;
        if (i.IsArmor) return 100 + i.Armor * 5 + i.Toughness * 3;
        if (i.IsWeapon || i.Name == "shield" || i.Name == "bow" || i.Name == "crossbow") return 90 + i.AttackDamage;
        if (i.Name is "totem_of_undying" or "enchanted_golden_apple" or "golden_apple" or "ender_pearl") return 95;
        if (i.Name is "diamond" or "netherite_ingot" or "netherite_scrap" or "ancient_debris") return 85;
        if (i.Name is "iron_ingot" or "iron_block" or "raw_iron" or "raw_iron_block" or "diamond_block") return 80;
        if (i.IsTool) return 60 + i.Tier * 5;
        if (i.Food != null) return 50 + i.Food.Nutrition;
        if (i.Name is "gold_ingot" or "emerald" or "obsidian" or "arrow" or "coal" or "lapis_lazuli") return 40;
        return 10;
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status) =>
        status == TaskStatus.Failed ? Fail(child.FailReason) : TaskStatus.Running;

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        if (brain.Bot.Inventory.Open != null && !brain.Bot.Inventory.Busy) brain.Bot.Inventory.CloseContainer();
    }
}
