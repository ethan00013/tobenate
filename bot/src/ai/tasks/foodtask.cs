using Tobenate.Data;
using Tobenate.Physics;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// makes sure the bot carries enough food (in hunger points). cooks raw meat when a furnace is available, hunts
/// the animals that are around, otherwise looks for them.
/// </summary>
public sealed class FoodTask : BotTask
{
    private readonly int _points;
    private int _rounds;

    private readonly bool _explore;

    /// <param name="explore">false = only hunt what is already in sight (opportunistic top-up)</param>
    public FoodTask(int points, bool explore = true)
    {
        _points = points;
        _explore = explore;
    }

    public static string[] Animals => Data.Mobs.FoodAnimals;
    public override string Name => $"getting food ({_have}/{_points} hunger points)";
    private int _have;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        var inv = bot.Inventory.Inv;
        _have = brain.Knowledge.FoodPoints();
        if (_have >= _points) return TaskStatus.Done;
        if (++_rounds > 12) return Fail("could not find enough food");

        // raw meat + a furnace and the fuel for it -> cook it (cooked food is worth more than twice as much). without
        // fuel in the bag it is not a cook but a smelt plan with a wood run first, and a starving bot eats the raw meat
        foreach (var (raw, cooked) in Knowledge.Cookable)
        {
            int n = inv.Count(raw);
            if (n >= 3 && Furnaces.CanCook(brain, n))
            {
                Run(new ObtainTask(cooked, inv.Count(cooked) + n));
                return TaskStatus.Running;
            }
        }
        // hunt whatever food animals are around (any kind, the nearest first; big ones count more)
        if (HuntTask.Prey(brain, Animals, _explore ? 64 : 32) != null)
        {
            int goal = _points;
            Run(new HuntTask(Animals, "beef", 0, () => brain.Knowledge.FoodPoints() >= goal, explore: false));
            return TaskStatus.Running;
        }
        // bread from wheat we may have
        if (inv.Count("wheat") >= 3 && !_triedBread)
        {
            _triedBread = true;
            Run(new ObtainTask("bread", inv.Count("bread") + inv.Count("wheat") / 3));
            return TaskStatus.Running;
        }
        // ripe crops in sight (a village's fields, our own farm): food standing still, planted again as it is taken
        if (!_triedCrops && Crops.FindRipe(brain, _explore ? 64 : 32, 1).Count > 0)
        {
            _triedCrops = true;
            _triedBread = false;   // (the wheat that comes in is bread next)
            int goal = _points;
            Run(new HarvestCropsTask(_explore ? 64 : 32, () => brain.Knowledge.FoodPoints() >= goal || inv.Count("wheat") >= 3 * 8));
            return TaskStatus.Running;
        }
        if (!_explore) return _have > 0 ? TaskStatus.Done : Fail("no animals nearby");
        // hurt with an enemy player about: not a walk on our own (two bots were picked off going for food at low hp).
        // go to one of ours first, the hunt goes on from there
        if (bot.Status.Health <= Constants.HurtAloneHp && Pvp.PlayerFight.NearestEnemy(bot, Constants.HurtEnemyRange) != null
            && Pvp.PlayerFight.NearestMate(bot, Constants.FleeToAllyRange) is { } mate && mate.Position.DistanceTo(bot.Body.Pos) > 6
            && ++_toMate <= 3)
        {
            Run(new GoToTask(new Pathing.GoalNear(World.BlockPos.Of(mate.Position), 3), "to " + bot.Entities.NameOf(mate) + " first",
                new Pathing.NavOptions { MaxNodes = 8000 }, 20 * 30));
            return TaskStatus.Running;
        }
        // nothing around: first where animals were seen lately, then look for new ones
        if (Sighting.Next(brain, ref _sightings) is { } back) { Run(back); return TaskStatus.Running; }
        Run(new ExploreTask(Animals, () => HuntTask.Prey(brain, Animals, 48) != null));
        return TaskStatus.Running;
    }

    private int _sightings, _toMate;
    private bool _triedBread, _triedCrops;

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        Sighting.Done(brain, child, Animals);
        return TaskStatus.Running;
    }
}

/// <summary>going back to where food animals were seen lately (WorldMemory.AnimalSightings) before exploring for new ones.</summary>
public static class Sighting
{
    /// <summary>a walk to the newest sighting that is not here (at most 3 per task), or null.</summary>
    public static BotTask? Next(Brain brain, ref int tries)
    {
        var bot = brain.Bot;
        if (tries >= 3) return null;
        var pos = bot.Body.Pos;
        string me = bot.Config.Username;
        bool Near(World.BlockPos p) => p.DistSqr(pos) > 32 * 32 && p.DistSqr(pos) < 320 * 320;
        // our own sightings and the fleet's, the nearest first; a spot another hungry bot is walking to is left to it
        var spots = Manage.Coordinator.AnimalSpots(me, bot.Level.DimensionName, bot.Status.GameTime, Constants.AnimalSightingAge)
            .Select(a => a.Pos)
            .Concat(bot.Memory.AnimalSightings(bot.Status.GameTime, Constants.AnimalSightingAge).Select(w => w.Pos))
            .Where(Near)
            .OrderBy(p => p.DistSqr(pos))
            .ToList();
        if (spots.Count == 0) return null;
        var at = spots[0];
        tries++;
        Manage.Coordinator.ClaimAnimals(me, at);
        return new GoToTask(new Pathing.GoalXZ(at.X, at.Z, 8), $"where animals were seen ({at.X} {at.Z})",
            new Pathing.NavOptions { MaxNodes = 20000, Thrifty = true }, 20 * 150) { Sighting = at };
    }

    /// <summary>after such a walk: no animals there (or the way failed): forget that sighting.</summary>
    public static void Done(Brain brain, BotTask child, string[] animals)
    {
        if (child is not GoToTask { Sighting: { } at }) return;
        var bot = brain.Bot;
        if (bot.Entities.Nearest(bot.Body.Pos, 32, e => animals.Contains(e.TypeName) && !e.IsBaby) == null)
        {
            bot.Memory.ForgetAnimals(at);
            Manage.Coordinator.ForgetAnimals(bot.Level.DimensionName, at);
        }
    }
}
