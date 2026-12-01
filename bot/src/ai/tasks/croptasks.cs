using Tobenate.Data;
using Tobenate.Interact;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>the crops a player farms: the block, the age it is ripe at, and what plants it again.</summary>
public static class Crops
{
    public sealed record Crop(string Block, int RipeAge, string Seed);

    /// <summary>
    /// wheat (bread, and the seeds chickens breed on), carrots and potatoes (eaten as they are, potatoes baked; pigs
    /// breed on them), beetroot. each plants again from its own harvest. a village farm is a field of these.
    /// </summary>
    public static readonly Crop[] All =
    {
        new("wheat", 7, "wheat_seeds"), new("carrots", 7, "carrot"), new("potatoes", 7, "potato"), new("beetroots", 3, "beetroot_seeds"),
    };

    public static Crop? Of(string block) => All.FirstOrDefault(c => c.Block == block);

    public static bool IsCrop(string block) => Of(block) != null;

    /// <summary>a crop at this age (or older) is ripe.</summary>
    public static bool Ripe(Core.Bot bot, BlockPos p)
    {
        int st = bot.Level.GetState(p.X, p.Y, p.Z);
        if (Of(GameData.BlockName(st)) is not { } c) return false;
        return int.TryParse(GameData.StateProp(st, "age"), out int age) && age >= c.RipeAge;
    }

    /// <summary>a seed we carry to plant: the one asked for, else the first we have (wheat first: its harvest brings the most seeds back).</summary>
    public static string? SeedToPlant(Core.Bot bot, string? prefer = null)
    {
        var inv = bot.Inventory.Inv;
        if (prefer != null && inv.Count(prefer) > 0) return prefer;
        return All.Select(c => c.Seed).FirstOrDefault(s => inv.Count(s) > 0);
    }

    /// <summary>ripe crops within range, nearest first.</summary>
    public static List<BlockPos> FindRipe(Brain brain, double range, int limit = 32) =>
        brain.Bot.Blocks.FindNearest(All.Select(c => c.Block), brain.Bot.Body.Pos, range, limit,
            (p, st) => Of(GameData.BlockName(st)) is { } c && int.TryParse(GameData.StateProp(st, "age"), out int a) && a >= c.RipeAge
                       && brain.Bot.CanEdit(p) && !brain.Failures.BlockBanned(p),
            loadedOnly: true);
}

/// <summary>
/// harvests ripe crops round here (a village's fields, our farm) and plants each cell again from the harvest, the way
/// a player takes a village's carrots: food that is standing still, and comes back.
/// </summary>
public sealed class HarvestCropsTask : BotTask
{
    private readonly double _range;
    private readonly Func<bool>? _enough;
    private BlockPos? _cell;
    private string? _seed;
    private int _cellTicks, _done;
    private bool _broken;

    public HarvestCropsTask(double range, Func<bool>? enough = null)
    {
        _range = range;
        _enough = enough;
    }

    public override string Name => $"harvesting crops ({_done})";

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (Age > 20 * 180) return TaskStatus.Done;
        if (_cell is not { } c)
        {
            if (_enough != null && _enough()) return TaskStatus.Done;
            var ripe = Crops.FindRipe(brain, _range, 1);
            if (ripe.Count == 0) return _done > 0 ? TaskStatus.Done : Fail("no ripe crops");
            _cell = ripe[0];
            _seed = Crops.Of(GameData.BlockName(bot.Level.GetState(ripe[0].X, ripe[0].Y, ripe[0].Z)))?.Seed;
            _cellTicks = 0;
            _broken = false;
            return TaskStatus.Running;
        }
        if (++_cellTicks > 20 * 30)
        {
            brain.Failures.BanBlock(c, "crop out of reach", 20 * 300);
            _cell = null;
            return TaskStatus.Running;
        }
        string block = GameData.BlockName(bot.Level.GetState(c.X, c.Y, c.Z));
        if (!_broken)
        {
            if (!Crops.Ripe(bot, c)) { _cell = null; return TaskStatus.Running; }   // (someone else took it)
            _broken = true;
            Run(new MineBlockTask(c, collect: true));
            return TaskStatus.Running;
        }
        // planted again from what came off it (the farmland under it stays)
        var below = c.Below;
        if (GameData.BlockName(bot.Level.GetState(below.X, below.Y, below.Z)) != "farmland" || Crops.IsCrop(block)
            || !Registry.IsAir(bot.Level.GetState(c.X, c.Y, c.Z)) || Crops.SeedToPlant(bot, _seed) is not { } seed)
        {
            _done++;
            _cell = null;
            return TaskStatus.Running;
        }
        if (bot.Body.EyePosition.DistanceTo(below.Center) > 4.2)
        {
            var goal = new GoalNear(below, 2);
            if (bot.Nav.Goal is not GoalNear g || g.X != goal.X || g.Z != goal.Z || !bot.Nav.Active)
                bot.Nav.GoTo(goal, new NavOptions { MaxNodes = 3000, AllowBreak = false, Thrifty = true });
            bot.Nav.Tick(ref input);
            return TaskStatus.Running;
        }
        bot.Nav.Stop();
        if (bot.Hotbar.HoldItem(seed) && bot.Inventory.Inv.MainHand.Is(seed) && _cellTicks % 5 == 0) bot.Placer.Use(below, Face.Up);
        return TaskStatus.Running;
    }

    private static BlockRegistry Registry => BlockRegistry.Instance;

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status) => TaskStatus.Running;

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        brain.Bot.Nav.Stop();
    }
}
