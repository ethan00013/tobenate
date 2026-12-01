using Tobenate.Ai.Planning;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.Util;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// looks for something the bot has not seen yet. surface things: walk out to load new chunks. ores: go down to the
/// level where the ore is common (the chunks around then show what is there) and tunnel along if needed.
/// </summary>
public sealed class ExploreTask : BotTask
{
    private readonly string[] _looking;
    private readonly Func<bool> _found;
    private int _legs;
    /// <summary>NaN until the first update: then where this bot was heading last, or its own slice of the compass.</summary>
    private double _heading = double.NaN;

    public ExploreTask(string[] lookingFor, Func<bool> found)
    {
        _looking = lookingFor;
        _found = found;
    }

    public override string Name => "exploring for " + string.Join("/", _looking.Take(2)).Replace('_', ' ');

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        if (_found()) return TaskStatus.Done;
        if (double.IsNaN(_heading))
        {
            string me = brain.Bot.Config.Username;
            _heading = Manage.Coordinator.LastHeading(me) ?? Manage.Coordinator.SpreadAngle(me);
        }
        if (_legs >= 6) return Fail("explored but found no " + _looking[0]);
        var bot = brain.Bot;
        var pos = bot.Body.Pos;
        _legs++;
        // ores, and what lava makes (obsidian forms where lava meets water, mostly deep down), are looked for underground
        bool ore = _looking.Any(b => b.EndsWith("_ore") || b is "obsidian" or "lava" or "crying_obsidian");
        // coal shows in cliffs and hills: on the surface, walk a leg or two to new ground (its chunks get scanned and
        // outcrops are a walk away) before going down to tunnel for it
        bool coal = _looking.Any(b => b.Contains("coal_ore"));
        bool overworld = bot.Level.DimensionName.EndsWith("overworld");
        if (ore && coal && overworld && _coalSurfaceLegs < 2 && pos.Y > 55)
        {
            _coalSurfaceLegs++;
            return SurfaceLeg(brain, "new land (coal outcrops)");
        }
        if (ore)
        {
            int level = Knowledge.OreLevel(_looking[0].Replace("deepslate_", ""), bot.Level.DimensionName);   // (the nether: never under its floor or in its lava sea)
            // (up to the ore level only through rock: under open sky "going to y 16" from y -60 was a 76 block pillar
            // into the air, and the fall off it killed the bot. out in the open below the level, mine where we are)
            bool openSky = bot.Level.SkyLight(Mth.Floor(pos.X), Mth.Floor(pos.Y + 1.6), Mth.Floor(pos.Z)) >= 14;
            if (level > pos.Y && openSky) level = (int)Math.Floor(pos.Y);
            if (Math.Abs(pos.Y - level) > 6)
            {
                // staircase down / up to the ore level near here
                brain.Say($"going to y {level} to look for {_looking[0].Replace('_', ' ')}");
                Run(new GoToTask(new GoalY(level), $"y {level}", new NavOptions { MaxNodes = 20000 }, 20 * 240));
                return TaskStatus.Running;
            }
            // tunnel in a mostly straight line toward the nearest chunks never loaded (everything in view distance is
            // scanned already: new ore only shows in new chunks), never back over ground that is known
            _heading = Leashed(brain, ExploreCoverage.PickHeading(bot, scanned: true, _heading, _blocked));
            var (cxt, czt) = bot.Level.Border.ClampInto(pos.X + Math.Cos(_heading) * 48, pos.Z + Math.Sin(_heading) * 48, 8);   // never aim past the world border
            int tx = (int)cxt, tz = (int)czt;
            Run(new GoToTask(new GoalNear(tx, level, tz, 4), "a tunnel", new NavOptions { MaxNodes = 20000 }, 20 * 180));
            return TaskStatus.Running;
        }
        // surface things (and mobs, which spawn there at night) are not found by tunnelling: climb out first
        // (straight up first; then any way up to that height: a cave mouth, a staircase dug anywhere. a surface leg
        // walked from deep underground is a 48 block tunnel, which took seven minutes for ten blocks once)
        if (bot.Level.DimensionName.EndsWith("overworld"))
        {
            int fx = (int)Math.Floor(pos.X), fz = (int)Math.Floor(pos.Z);
            int top = SurfaceY(bot, fx, fz);
            if (top > -1000 && pos.Y < top - 6)
            {
                if (_surfaceTries >= 3) return Fail("cannot get up to the surface from here");
                IGoal up = _surfaceTries++ == 0 ? new GoalNear(fx, top + 1, fz, 4) : new GoalY(top - 2);
                Run(new GoToTask(up, "the surface", new NavOptions { MaxNodes = 30000 }, 20 * 150));
                return TaskStatus.Running;
            }
        }
        return SurfaceLeg(brain, "new land");
    }

    /// <summary>a ~48 block walk toward the nearest ground not visited yet, over dry land.</summary>
    private TaskStatus SurfaceLeg(Brain brain, string label)
    {
        var bot = brain.Bot;
        var pos = bot.Body.Pos;
        // surface: toward ground we have not been near yet (mobs are only seen up close), with the most dry land
        _heading = Leashed(brain, PickHeading(brain));
        var (cxs, czs) = bot.Level.Border.ClampInto(pos.X + Math.Cos(_heading) * 48, pos.Z + Math.Sin(_heading) * 48, 8);
        int x = (int)cxs, z = (int)czs;
        Run(new GoToTask(new GoalXZ(x, z, 6), label, new NavOptions { MaxNodes = 15000, Thrifty = true }, 20 * 120));
        return TaskStatus.Running;
    }

    /// <summary>
    /// the brain's leash (the fleet's home on the war): a leg that would end past it bends back toward the centre, and
    /// from out past 80% of it the leg goes straight home-ward. exploring never takes the bot further than that, so the
    /// fleet stays close enough to help each other (on 2026-11-11 nobody knew where half the bots were).
    /// </summary>
    private double Leashed(Brain brain, double heading)
    {
        if (brain.Leash is not { } l0) return heading;
        // (looking for animals the leash is half as long again: ten bots eat the land round a home bare in an evening;
        // twice as long had starving bots 400 blocks out, walking home to the stash at 4 hp)
        var l = _looking.Any(Data.Mobs.IsFoodAnimal) ? (Centre: l0.Centre, Radius: l0.Radius * 1.5) : l0;
        var p = brain.Bot.Body.Pos;
        double dx = l.Centre.X - p.X, dz = l.Centre.Z - p.Z;
        double d = Math.Sqrt(dx * dx + dz * dz);
        double home = Math.Atan2(dz, dx);
        if (d > l.Radius * 0.8) return home + (Random.Shared.NextDouble() - 0.5) * 1.2;
        double ex = p.X + Math.Cos(heading) * 48 - l.Centre.X, ez = p.Z + Math.Sin(heading) * 48 - l.Centre.Z;
        if (Math.Sqrt(ex * ex + ez * ez) <= l.Radius) return heading;
        // ends past the leash: swing it round the home, along the edge
        double side = Math.Atan2(ez, ex) - home;
        return home + Math.PI + (Math.Sin(side) >= 0 ? 1 : -1) * (Math.PI / 2 + 0.3);   // (a tangent, a little inward)
    }

    private int _surfaceTries, _coalSurfaceLegs;
    /// <summary>headings whose leg failed lately (blocked: a lava lake, a cliff).</summary>
    private readonly List<double> _blocked = new();

    /// <summary>the highest block with a collision shape in the column (the surface), or -1000 when not loaded.</summary>
    private static int SurfaceY(Core.Bot bot, int x, int z)
    {
        if (!bot.Level.HasChunk(x, z)) return -1000;
        var reg = World.BlockRegistry.Instance;
        for (int y = 319; y > bot.Level.MinY; y--)
        {
            int st = bot.Level.GetState(x, y, z);
            if (reg.Shape(st).Length > 0 || reg.Fluid(st) != World.FluidKind.None) return y;
        }
        return -1000;
    }

    /// <summary>what is at the surface of a column: 1 = water / lava, 0 = land, 0.4 = unknown (not loaded).</summary>
    private static double Wetness(Core.Bot bot, int x, int z, int fromY)
    {
        if (!bot.Level.HasChunk(x, z)) return 0.4;
        var reg = World.BlockRegistry.Instance;
        for (int y = fromY + 24; y > fromY - 40; y--)
        {
            int st = bot.Level.GetState(x, y, z);
            if (reg.IsAir(st)) continue;
            var fluid = reg.Fluid(st);
            if (fluid != World.FluidKind.None) return 1;
            if (reg.Shape(st).Length == 0) continue;   // grass, flowers
            return 0;
        }
        return 0.6;   // a deep drop
    }

    /// <summary>toward the nearest unvisited ground (the coverage map), away from water.</summary>
    private double PickHeading(Brain brain)
    {
        var bot = brain.Bot;
        var pos = bot.Body.Pos;
        int y = (int)pos.Y;
        double Wet(double a)
        {
            double wet = 0;
            int n = 0;
            for (int d = 12; d <= 64; d += 8, n++)
                wet += Wetness(bot, Mth.Floor(pos.X + Math.Cos(a) * d), Mth.Floor(pos.Z + Math.Sin(a) * d), y);
            return wet / n * 10;
        }
        return ExploreCoverage.PickHeading(bot, scanned: false, _heading, _blocked, Wet);
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (status == TaskStatus.Failed)
        {
            // blocked: steer away from that direction for the next legs
            _blocked.Add(_heading);
            if (_blocked.Count > 4) _blocked.RemoveAt(0);
            _heading += Math.PI / 2;
        }
        return _found() ? TaskStatus.Done : TaskStatus.Running;
    }
}
