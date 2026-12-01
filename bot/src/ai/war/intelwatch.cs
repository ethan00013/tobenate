using Tobenate.Data;
using Tobenate.Manage;
using Tobenate.World;

namespace Tobenate.Ai.War;

/// <summary>
/// what every bot of the fleet notices about the enemy as it goes about its work (not only on the war: a bot getting
/// wood that sees a player at their furnaces is the one that finds their base). once a second: every enemy player in
/// sight warms up the spot they stand on; every few seconds the blocks around them are looked over for chests,
/// furnaces, beds and the rest of a base (<see cref="Coordinator.NoteBaseBlocks"/>).
/// </summary>
public static class IntelWatch
{
    private static string[]? _kinds;

    /// <summary>every block that makes a base, beds and shulker boxes of every colour included.</summary>
    public static string[] Kinds => _kinds ??= Coordinator.BaseBlockKinds
        .Concat(GameData.BlocksById.Where(b => b.Name.EndsWith("_bed") || b.Name.EndsWith("shulker_box")).Select(b => b.Name))
        .Distinct().ToArray();

    /// <summary>
    /// part of something the world built, not a player: a village (a bell within <see cref="Constants.VillageRadius"/>),
    /// a dungeon (a spawner close by). the chests, beds and smokers of a village house look just like a base.
    /// </summary>
    public static bool Natural(Core.Bot bot, BlockPos p) =>
        bot.Blocks.FindNearest(Bell, p.Center, Constants.VillageRadius, 1, loadedOnly: true).Count > 0
        || bot.Blocks.FindNearest(Spawner, p.Center, 10, 1, loadedOnly: true).Count > 0;

    private static readonly string[] Bell = { "bell" }, Spawner = { "spawner" };

    public static void Observe(Brain brain, ref long nextScan)
    {
        var bot = brain.Bot;
        if (!Coordinator.IsMember(bot.Config.Username)) return;
        string server = Coordinator.ServerOf(bot), dim = bot.Level.DimensionName;
        bool scan = bot.TickCount >= nextScan;
        if (scan) nextScan = bot.TickCount + Constants.BaseScanTicks;
        foreach (var e in bot.Entities.Within(bot.Body.Pos, 128, e => e.IsPlayer && e.Id != bot.Entities.SelfId && e.Health is not (>= 0 and <= 0.01f)))
        {
            string name = bot.Entities.NameOf(e);
            if (name.Length == 0 || Coordinator.IsMember(name)) continue;
            if (bot.Players.GetByName(name) is { GameMode: 1 or 3 }) continue;   // (creative / spectator: not a resident)
            Coordinator.NoteEnemyAt(server, dim, name, e.Position);
            // what they wear and how hurt they are, from every pair of eyes in the fleet: only a hunt's first look at its
            // own target used to update it, and two players nobody hunted joined a fight still "unarmed" from when
            // they logged in; the strike stayed on them at odds it did not have for a minute and a half
            Coordinator.Report(name, e.Position, dim.Replace("minecraft:", ""), e.Motion, Entities.GearScore.Of(e), e.Health,
                bot.Config.Username, Ai.Pvp.FightModel.Of(e).WithHealth(20));
            if (!scan) continue;
            double r = Constants.BaseRadius + 8;
            var found = bot.Blocks.FindNearest(Kinds, e.Position, r, 96, loadedOnly: true);
            Coordinator.NoteBaseBlocks(server, dim, e.Position, r,
                found.Select(p => (p, GameData.BlockName(bot.Level.GetState(p.X, p.Y, p.Z)))), p => bot.Level.HasChunk(p.X, p.Z), p => Natural(bot, p));
        }
        // the locator bar: where every player in this dimension is, to the block inside view distance and to the chunk
        // out to 332 blocks, seen or not. their haunts warm up from it too (a base 200 blocks off is found without
        // walking there), and a fresh fix is a sighting the hunts and the raids can use
        string shortDim = dim.Replace("minecraft:", "");
        foreach (var (uuid, loc) in bot.Entities.Locators)
        {
            if (loc.Kind == Entities.LocatorKind.Azimuth || bot.Players.Get(uuid) is not { } pi) continue;
            if (pi.Name.Equals(bot.Config.Username, StringComparison.OrdinalIgnoreCase) || Coordinator.IsMember(pi.Name) || pi.GameMode is 1 or 3) continue;
            if (bot.Entities.PlayerNamed(pi.Name) != null) continue;   // (in sight: done above, exactly)
            long age = bot.TickCount - loc.Tick;
            if (age > 20 * 120) continue;
            Coordinator.NoteEnemyAt(server, dim, pi.Name, loc.Pos);
            // a block fix is inside our view distance: their surroundings are loaded, look them over like a sighting
            if (scan && loc.Kind == Entities.LocatorKind.Block)
            {
                double r = Constants.BaseRadius + 8;
                var found = bot.Blocks.FindNearest(Kinds, loc.Pos, r, 96, loadedOnly: true);
                Coordinator.NoteBaseBlocks(server, dim, loc.Pos, r,
                    found.Select(p => (p, GameData.BlockName(bot.Level.GetState(p.X, p.Y, p.Z)))), p => bot.Level.HasChunk(p.X, p.Z), p => Natural(bot, p));
            }
            if (age <= 100 && (Coordinator.LastSeen(pi.Name) is not { } s || Environment.TickCount64 - s.At > 5000))
                Coordinator.Report(pi.Name, loc.Pos, shortDim, Util.Vec3.Zero, by: bot.Config.Username + " (locator)");
        }
    }
}
