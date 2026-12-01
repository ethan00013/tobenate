using Tobenate.Ai.Pvp;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Manage;

/// <summary>
/// the war: one plan for the whole fleet instead of each bot deciding on its own whether to run at a player. the fleet
/// is in one of three modes, worked out from both sides' strength the way a group of players decides:
/// <list type="bullet">
/// <item><b>build</b>: not strong enough yet. everyone gets the war kit (full iron, sword, axe, shield, food) and keeps
/// out of fights it would lose. a bot in stone that runs at a player in iron is only a gift of food and tools.</item>
/// <item><b>assault</b>: the kitted bots beat the enemy group by a clear margin (<see cref="Constants.AssaultMargin"/>):
/// they gather and go in together. it is called off when too many of them are down.</item>
/// <item><b>raid</b>: the enemy is offline or far from their base: armed bots go and empty the chests and furnaces
/// there and break the beds, and the loot goes round the fleet.</item>
/// </list>
/// one bot may scout while the fleet builds: it shadows the enemy from out of reach (where they are, what they wear,
/// where they live). every bot on the war reports itself each second (<see cref="ReportSoldier"/>) and asks for the
/// plan (<see cref="War"/>).
/// </summary>
public static partial class Coordinator
{
    public enum WarMode { Build, Assault, Raid, Defend }

    /// <summary>what one bot tells the war each second.</summary>
    public sealed record Soldier(string Bot, string Server, string Dimension, Vec3 Pos, FightModel.Fighter Me, double Readiness,
                                 bool Ready, bool Armed, int FoodPoints, float Health, bool Engaged, string[] EnemiesOnline, long At, bool Surface = false,
                                 double SpawnDist = 1e9);

    /// <summary>the fleet's plan right now.</summary>
    public sealed record WarPlan(WarMode Mode, string Why, int Version, string[] Strike, string[] Targets, EnemyBase? Base,
                                 string[] Raiders, string? Scout, string? ScoutTarget, double Odds, long SinceMs)
    {
        public bool InStrike(string bot) => Strike.Contains(bot, StringComparer.OrdinalIgnoreCase);
        public bool IsRaider(string bot) => Raiders.Contains(bot, StringComparer.OrdinalIgnoreCase);
        public bool IsScout(string bot) => Scout != null && Scout.Equals(bot, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class WarState
    {
        public WarPlan Plan = new(WarMode.Build, "starting", 0, [], [], null, [], null, null, 0, 0);
        public long EvaluatedMs;
        public int StrikeSize;
        public long ScoutSince;
        public long StartedMs = Environment.TickCount64;
    }

    private static readonly Dictionary<string, Soldier> Soldiers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, WarState> Wars = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object WarGate = new();
    private const int SoldierTimeoutMs = 5000;
    /// <summary>a mode is kept at least this long (ms) unless the strike breaks: no flipping on one bad reading.</summary>
    private const int ModeHoldMs = 15_000;
    /// <summary>how close an enemy base may be to a home dug in underground before it moves (blocks; out in the open: Constants.HomeEnemyNear).</summary>
    private const double HideoutEnemyNear = 50;
    /// <summary>a strike turns raid party on a base of the players it just killed when one of it is this close to it (blocks).</summary>
    private const double StrikeRaidReach = 150;

    public static void ReportSoldier(Soldier s)
    {
        lock (WarGate) Soldiers[s.Bot] = s;
    }

    public static void LeaveWar(string bot)
    {
        lock (WarGate) Soldiers.Remove(bot);
    }

    /// <summary>the plan for the war on this server, worked out afresh at most once a second.</summary>
    public static WarPlan War(string server)
    {
        long now = Environment.TickCount64;
        lock (WarGate)
        {
            if (!Wars.TryGetValue(server, out var w)) Wars[server] = w = new WarState();
            if (now - w.EvaluatedMs < 1000) return w.Plan;
            w.EvaluatedMs = now;
            var next = Evaluate(server, w, now);
            if (next.Mode != w.Plan.Mode)
                Log.Info($"[war] {w.Plan.Mode} -> {next.Mode}: {next.Why}");
            if (next.Mode != w.Plan.Mode) next = next with { Version = w.Plan.Version + 1, SinceMs = now };
            else next = next with { Version = w.Plan.Version, SinceMs = w.Plan.SinceMs };
            w.Plan = next;
            return next;
        }
    }

    /// <summary>
    /// the enemy as the fleet knows them: each player's fighter at its best showing, or (never seen) a player in
    /// the war kit: assuming the people we fight are as well kitted as we want to be is the safe guess.
    /// </summary>
    /// <remarks>
    /// kit seen long ago (<see cref="Constants.KitStaleMs"/>) counts for at least the war kit: people gear up, and a
    /// player last seen in leather an hour ago is not still in leather.
    /// </remarks>
    private static FightModel.Fighter EnemyFighter(string name)
    {
        var seen = FighterOf(name);
        if (seen == null) return Ai.War.WarKit.Full;
        if (KitAgeMs(name) > Constants.KitStaleMs && FightModel.Score(seen) < FightModel.Score(Ai.War.WarKit.Full)) return Ai.War.WarKit.Full;
        return seen;
    }

    /// <summary>called under the war lock.</summary>
    private static WarPlan Evaluate(string server, WarState w, long now)
    {
        var soldiers = Soldiers.Values.Where(s => s.Server == server && now - s.At <= SoldierTimeoutMs).ToList();
        var old = w.Plan;
        if (soldiers.Count == 0) return old with { Mode = WarMode.Build, Why = "nobody on the war", Strike = [], Raiders = [], Scout = null };
        var enemies = soldiers.SelectMany(s => s.EnemiesOnline).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string dim = soldiers.GroupBy(s => s.Dimension).MaxBy(g => g.Count())!.Key;
        if (HomeOf(server) == null) ProposeHome(server, soldiers, now - w.StartedMs);
        // an enemy base turned up next to our home (it was not known when the home was picked): they walk past it every
        // day, and every one of our errands home walks into them. the home moves, at most every few minutes
        else if (HomeOf(server) is { } hm && UnixMs - HomeAbandonedMs(server) > Constants.HomeMoveEveryMs)
        {
            double limit = HasHideout(server) ? HideoutEnemyNear : Constants.HomeEnemyNear;
            if (Bases(server, hm.Dimension).FirstOrDefault(b => Math.Sqrt(Mth.Square(b.Center.X - hm.Pos.X) + Mth.Square(b.Center.Z - hm.Pos.Z)) < limit) is { } near)
                AbandonHome(server, $"{near.Label} is {Math.Sqrt(Mth.Square(near.Center.X - hm.Pos.X) + Mth.Square(near.Center.Z - hm.Pos.Z)):F0} blocks away");
        }

        // the enemy group the fleet would fight: the players seen together (GroupOf), or everyone online when we
        // have never seen them. the strongest of them stands for all (FightModel.Odds takes one kind of enemy)
        // (only the ones in our dimension, or never seen: a strike on someone in the nether wanders the overworld)
        var here = enemies.Where(n => LastSeen(n) is not { } ls || ls.Dimension == dim.Replace("minecraft:", "")).ToList();
        string[] group = here.Count == 0 ? [] : BiggestGroup(here, now);
        var them = group.Select(EnemyFighter).OrderByDescending(FightModel.Score).FirstOrDefault();
        var ready = soldiers.Where(s => s.Ready && s.Dimension == dim).ToList();
        // who can fight: the kitted ones, and anyone armed and not hurt. the fight model weighs what each one wears, so
        // three bots with stone swords go in on a player in leather at the start of the game (the pressure a group of
        // players puts on someone before anybody has loot), and wait for iron against someone in iron. waiting for
        // the full war kit meant no fight was ever started: nobody had it after twenty minutes
        var fighters = soldiers.Where(s => s.Dimension == dim && (s.Ready || s.Armed && s.Health >= 12)).ToList();
        double odds = them == null || fighters.Count == 0 ? 0 : FightModel.Odds(fighters.Select(s => s.Me).ToList(), them, Math.Max(1, group.Length));
        int need = Math.Max(Constants.AssaultMinBots, (int)Math.Ceiling(group.Length * Constants.AssaultBotsPerEnemy));
        bool held = now - old.SinceMs < ModeHoldMs;

        string[] intruders = [];
        var home0 = HomeOf(server);
        if (home0 != null && home0.Dimension == dim)
            intruders = enemies.Where(n => !Unreachable(n) && Latest(n, dim, 20_000) is { } s && Math.Sqrt(Mth.Square(s.Pos.X - home0.Pos.X) + Mth.Square(s.Pos.Z - home0.Pos.Z)) < Constants.HomeDefendRange).ToArray();

        // ---- an assault going on: kept while enough of the strike stand (intruders at home are fought too: the strike
        // is the fleet at its strongest). a mode that flipped assault -> defend -> build -> assault in eight seconds had
        // every bot drop its fight three times
        if (group.Length > 0 || intruders.Length > 0)
        {
            group = group.Union(intruders, StringComparer.OrdinalIgnoreCase).ToArray();
            if (old.Mode == WarMode.Assault)
            {
                var standing = old.Strike.Where(n => fighters.Any(s => s.Bot.Equals(n, StringComparison.OrdinalIgnoreCase))
                                                     || soldiers.Any(s => s.Bot.Equals(n, StringComparison.OrdinalIgnoreCase) && s.Engaged)).ToList();
                // (bots that got ready since join it: a strike is the time to bring everyone who can fight)
                var strike = standing.Union(fighters.Select(s => s.Bot), StringComparer.OrdinalIgnoreCase).ToArray();
                bool broken = standing.Count < Math.Max(2, w.StrikeSize * Constants.AssaultBreakShare) || odds < FightModel.TakeMargin
                              || group.All(Unreachable);
                // all of them dead in the last minute (respawning, walking back): their base is open. the strike
                // turns raid party while they are gone, then the plan looks again
                if (!broken && group.All(n => DiedAfter(n, now - 60_000)) && RaidableBase(server, dim, enemies, now) is { } open
                    && soldiers.Where(s => strike.Contains(s.Bot, StringComparer.OrdinalIgnoreCase)).Any(s => s.Pos.DistanceTo(open.Center) < StrikeRaidReach))
                {
                    var party = soldiers.Where(s => strike.Contains(s.Bot, StringComparer.OrdinalIgnoreCase) && s.Armed)
                        .OrderBy(s => s.Pos.DistanceTo(open.Center)).Take(Constants.RaidersMax + 2).Select(s => s.Bot).ToArray();
                    return new WarPlan(WarMode.Raid, $"{string.Join(", ", group)} down: emptying {open.Label} while they respawn", 0,
                        [], group, open, party, null, null, odds, now);
                }
                if (!broken)
                    return old with { Why = $"{strike.Length} kitted on {string.Join(", ", group)} (odds {odds:F1})", Strike = strike, Targets = group, Odds = odds, Raiders = [], Scout = null };
                Log.Info($"[war] the strike is off: {standing.Count} of {w.StrikeSize} still in it, odds {odds:F1}");
            }
        }

        // ---- defend: enemies at our home. everyone armed near it turns out (home ground: our chests, our beds, our
        // respawns are all there), when the odds with all of them are ours; otherwise they keep away and come back
        if (home0 is { } home && intruders.Length > 0)
        {
            {
                var defenders = soldiers.Where(s => s.Armed && s.Dimension == dim && s.Pos.DistanceTo(home.Pos.Center) < Constants.HomeRallyRange).ToList();
                var worst = intruders.Select(EnemyFighter).OrderByDescending(FightModel.Score).First();
                double dOdds = defenders.Count == 0 ? 0 : FightModel.Odds(defenders.Select(s => s.Me).ToList(), worst, intruders.Length);
                if (dOdds >= FightModel.TakeMargin * 1.2)
                    return new WarPlan(WarMode.Defend, $"{string.Join(", ", intruders)} at our base: {defenders.Count} of us defend it (odds {dOdds:F1})", 0,
                        defenders.Select(s => s.Bot).ToArray(), intruders, null, [], null, null, dOdds, now);
            }
        }

        // ---- assault: starting
        if (group.Length > 0)
        {
            // (a few seconds into the war first, and their kit seen lately: the first reading of a player who had just put
            // diamond on said "one player in iron, odds 10", and three bots went in on two diamond players)
            bool known = group.All(n => FighterOf(n) != null && LastSeen(n) is { } ls && now - ls.At < 60_000);
            double margin = group.All(n => GearOf(n) is { } g && g < Constants.WeakGear) ? Constants.AssaultMarginWeak : Constants.AssaultMargin;
            if (fighters.Count >= need && odds >= margin && known && now - w.StartedMs > 8000 && !group.All(Unreachable)
                && (!held || old.Mode is WarMode.Build or WarMode.Defend))
            {
                w.StrikeSize = fighters.Count;
                return new WarPlan(WarMode.Assault, $"{fighters.Count} of us vs {string.Join(", ", group)} (odds {odds:F1})", 0,
                    fighters.Select(s => s.Bot).ToArray(), group, null, [], null, null, odds, now);
            }
        }

        // ---- raid: a base we know whose owners are not at home
        var raid = RaidableBase(server, dim, enemies, now);
        // (armed and not half dead: a raider at 4 hp is one hit from handing them back their own things. food to heal
        // on counts, and a raid already going keeps its raiders: the strike that just won is hurt, and turning it back
        // the moment it became a raid party left the base untouched)
        var armed = soldiers.Where(s => s.Armed && s.Dimension == dim
                                        && (s.Health >= 10 || s.FoodPoints >= Constants.ReadyFood || old.Mode == WarMode.Raid && old.IsRaider(s.Bot))).ToList();
        if (raid != null && armed.Count > 0 && (old.Mode != WarMode.Assault || !held))
        {
            // the raiders: the ones that would gain most and are nearest (kitted ones first: they can also fight off
            // someone who comes home), never more than get in each other's way
            var raiders = armed.OrderByDescending(s => s.Ready).ThenBy(s => s.Pos.DistanceTo(raid.Center))
                .Take(Constants.RaidersMax).Select(s => s.Bot).ToArray();
            string whose = raid.Owners.Length > 0 ? string.Join("/", raid.Owners) : "their";
            string why = enemies.Count == 0 ? $"nobody online: raiding {whose} base" : $"{whose} away from home: raiding the base";
            return new WarPlan(WarMode.Raid, why, 0, [], group, raid, raiders, null, null, odds, now);
        }

        // ---- build: not strong enough yet. one scout when we know too little about them
        string? scout = null, scoutTarget = null;
        if (group.Length > 0 && soldiers.Count >= Constants.ScoutMinFleet)
        {
            // intel is short: no base of theirs known, or none of them seen in two minutes. the scout is the best kitted
            // armed bot (it lives through being spotted, and its own kit run is done or nearly); a stint ends after
            // five minutes or once there is nothing left to find out
            bool known = Bases(server, dim).Count > 0;
            // (seen: in the last two minutes, kit and all. a locator fix tells where, not what they wear)
            bool seen = group.Any(n => Latest(n, dim, 120_000) != null) && group.All(n => FighterOf(n) != null);
            bool stint = old.Scout != null && now - w.ScoutSince < 5 * 60_000 && soldiers.Any(s => s.Bot.Equals(old.Scout, StringComparison.OrdinalIgnoreCase) && s.Armed);
            if (!known || !seen || stint && !known)
            {
                scoutTarget = old.ScoutTarget is { } t && group.Contains(t, StringComparer.OrdinalIgnoreCase) ? t : group[0];
                var at = LastSeen(scoutTarget)?.Pos;
                scout = stint ? old.Scout : armed.OrderByDescending(s => s.Readiness).ThenBy(s => at is { } p ? s.Pos.DistanceTo(p) : 0)
                    .Select(s => s.Bot).FirstOrDefault();
                if (scout == null) scoutTarget = null;
                else if (!stint) w.ScoutSince = now;
            }
        }
        int kitted = soldiers.Count(s => s.Ready);
        string buildWhy = group.Length == 0 ? "nobody to fight: getting kitted"
            : $"getting kitted: {kitted}/{soldiers.Count} ready, need {need} at odds {Constants.AssaultMargin:F1} (now {odds:F1}) vs {string.Join(", ", group)}";
        return new WarPlan(WarMode.Build, buildWhy, 0, [], group, null, [], scout, scoutTarget, odds, old.Mode == WarMode.Build ? old.SinceMs : now);
    }

    /// <summary>
    /// no home yet: found it where the fleet is. the bot on the surface nearest the middle of the fleet, not within
    /// <see cref="Constants.HomeEnemyClear"/> of a known enemy base (else the one farthest from them). under the war lock.
    /// </summary>
    private static void ProposeHome(string server, List<Soldier> soldiers, long warMs)
    {
        var over = soldiers.Where(s => s.Dimension == "overworld" && s.Surface).ToList();
        if (over.Count == 0 || over.Count < Math.Min(2, soldiers.Count(s => s.Dimension == "overworld"))) return;
        // away from world spawn: everyone without a bed respawns there (their deaths are not raids on us), players
        // often live by it, and spawn protection forbids building there. the bots are near spawn at first, so the home
        // waits for one of them to be out far enough, and after a few minutes takes whoever is farthest out
        var away = over.Where(s => s.SpawnDist >= Constants.HomeSpawnClear).ToList();
        if (away.Count == 0)
        {
            if (warMs < Constants.HomeFoundWaitMs) return;
            away = [over.MaxBy(s => s.SpawnDist)!];
        }
        var centre = new Vec3(away.Average(s => s.Pos.X), away.Average(s => s.Pos.Y), away.Average(s => s.Pos.Z));
        var enemyBases = Bases(server, "overworld");
        double Clear(Soldier s) => enemyBases.Count == 0 ? double.MaxValue : enemyBases.Min(b => b.Center.DistanceTo(s.Pos));
        var pick = away.Where(s => Clear(s) >= Constants.HomeEnemyClear).OrderBy(s => s.Pos.DistanceTo(centre)).FirstOrDefault()
                   ?? away.MaxBy(Clear)!;
        FoundHome(server, "overworld", BlockPos.Of(pick.Pos), pick.Bot);
    }

    /// <summary>
    /// the biggest bunch of enemies seen together lately: players whose last sightings (30 s or fresher) are within
    /// <see cref="GroupRadius"/> of each other, chained. all of them, when we have seen none of them lately (they may
    /// well be together). under the war lock.
    /// </summary>
    private static string[] BiggestGroup(List<string> enemies, long now)
    {
        var seen = enemies.Select(n => (Name: n, S: LastSeen(n))).Where(x => x.S != null && now - x.S.At <= 30_000).ToList();
        if (seen.Count == 0) return enemies.ToArray();
        var root = seen.ToDictionary(x => x.Name, x => x.Name, StringComparer.OrdinalIgnoreCase);
        string Find(string t) { while (!root[t].Equals(t, StringComparison.OrdinalIgnoreCase)) t = root[t]; return t; }
        for (int i = 0; i < seen.Count; i++)
            for (int j = i + 1; j < seen.Count; j++)
            {
                var a = seen[i].S!; var b = seen[j].S!;
                if (a.Dimension == b.Dimension && Mth.Square(a.Pos.X - b.Pos.X) + Mth.Square(a.Pos.Z - b.Pos.Z) <= GroupRadius * GroupRadius)
                    root[Find(seen[i].Name)] = Find(seen[j].Name);
            }
        var best = seen.GroupBy(x => Find(x.Name), StringComparer.OrdinalIgnoreCase).MaxBy(g => g.Count())!.Select(x => x.Name).ToList();
        // the ones online and not seen lately could be with them: plan for them too (better one too many than a strike
        // that meets a second player it did not count)
        best.AddRange(enemies.Where(n => !seen.Any(x => x.Name.Equals(n, StringComparison.OrdinalIgnoreCase))));
        return best.ToArray();
    }

    /// <summary>
    /// a base worth raiding now: something left to take, and none of its owners online and near it (offline, or last
    /// seen farther than <see cref="Constants.RaidAwayDistance"/> lately, or dead in the last minute: respawning).
    /// </summary>
    private static EnemyBase? RaidableBase(string server, string dim, List<string> online, long now)
    {
        foreach (var b in Bases(server, dim))
        {
            if (!b.Lootable(UnixMs).Any() && !(Constants.RaidBreakBeds && b.Beds.Any())) continue;
            bool home = false;
            foreach (var p in online)
            {
                if (DiedAfter(p, now - 60_000)) continue;
                var s = LastSeen(p);
                // (online and never seen: they could be anywhere, home included. a base raid then waits for a sighting)
                if (s == null || s.Dimension != dim || now - s.At > 180_000) { home = true; break; }
                if (Math.Sqrt(Mth.Square(s.Pos.X - b.Center.X) + Mth.Square(s.Pos.Z - b.Center.Z)) < Constants.RaidAwayDistance) { home = true; break; }
            }
            if (!home) return b;
        }
        return null;
    }

    /// <summary>the war on every server, for the website.</summary>
    public static List<(string Server, WarPlan Plan)> WarPlans()
    {
        lock (WarGate) return Wars.Select(kv => (kv.Key, kv.Value.Plan)).ToList();
    }

    /// <summary>where the fleet is: the middle of the bots on this server and dimension (a place to fall back to), or null.</summary>
    public static Vec3? FleetCentre(string server, string dim, string except, Vec3 near, double radius)
    {
        long now = Environment.TickCount64;
        lock (WarGate)
        {
            var mates = Soldiers.Values.Where(s => s.Server == server && s.Dimension == dim && now - s.At <= SoldierTimeoutMs
                                                   && !s.Bot.Equals(except, StringComparison.OrdinalIgnoreCase) && s.Pos.DistanceTo(near) <= radius).ToList();
            if (mates.Count == 0) return null;
            return new Vec3(mates.Average(s => s.Pos.X), mates.Average(s => s.Pos.Y), mates.Average(s => s.Pos.Z));
        }
    }

    /// <summary>the hungriest teammate within range with under <paramref name="below"/> food points (by war reports), or null.</summary>
    public static Soldier? HungriestNear(string me, Vec3 pos, string dim, double range, int below)
    {
        long now = Environment.TickCount64;
        lock (WarGate)
            return Soldiers.Values.Where(s => !s.Bot.Equals(me, StringComparison.OrdinalIgnoreCase) && s.Dimension == dim && now - s.At <= SoldierTimeoutMs
                                              && s.FoodPoints < below && s.Pos.DistanceTo(pos) <= range)
                .OrderBy(s => s.FoodPoints).FirstOrDefault();
    }

    /// <summary>a teammate on the war: what it last reported, or null.</summary>
    public static Soldier? SoldierOf(string bot)
    {
        lock (WarGate) return Soldiers.TryGetValue(bot, out var s) && Environment.TickCount64 - s.At <= SoldierTimeoutMs ? s : null;
    }

    /// <summary>the fighters of ours near a spot by their war reports (me excluded), for the odds of a fight there.</summary>
    public static List<FightModel.Fighter> SoldiersNear(string me, Vec3 pos, string dim, double radius)
    {
        long now = Environment.TickCount64;
        lock (WarGate)
            return Soldiers.Values.Where(s => !s.Bot.Equals(me, StringComparison.OrdinalIgnoreCase) && s.Dimension == dim
                                              && now - s.At <= 3000 && s.Pos.DistanceTo(pos) <= radius)
                .Select(s => s.Me.WithHealth(s.Health > 0 ? s.Health : 20)).ToList();
    }

    /// <summary>
    /// how many of our bots on this server carry less than <paramref name="points"/> food points, and how many report
    /// at all. the fleet's food is short when a good part of it is (that is when the farm and the herd come before kit).
    /// </summary>
    public static (int Short, int All) FoodShort(string server, int points)
    {
        long now = Environment.TickCount64;
        lock (WarGate)
        {
            var live = Soldiers.Values.Where(s => s.Server == server && now - s.At <= SoldierTimeoutMs).ToList();
            return (live.Count(s => s.FoodPoints < points), live.Count);
        }
    }
}
