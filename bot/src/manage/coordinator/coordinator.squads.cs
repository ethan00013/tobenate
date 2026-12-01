using System.Collections.Concurrent;
using Tobenate.Ai.Pvp;
using Tobenate.Ai.Survival;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Manage;

/// <summary>squads: the hunters of one target gather out of reach and go in together.</summary>
public static partial class Coordinator
{
    // ------------------------------------------------------------------ squads: the hunters of one target

    /// <summary>where a squad member is in the hunt.</summary>
    public enum SquadPhase
    {
        /// <summary>getting kit or food (a child task): on the way later.</summary>
        Away,
        /// <summary>on the way to the rally point (or searching).</summary>
        Coming,
        /// <summary>at the rally point, waiting for the others.</summary>
        Ready,
        /// <summary>trading hits with the target.</summary>
        Fighting,
    }

    private sealed class Member
    {
        public SquadPhase Phase;
        public Vec3 Pos;
        public string Dimension = "";
        public long Beat;
        public long ReadySince, LastReady;
        public long FoughtAt;
    }

    private sealed class Squad
    {
        public readonly List<string> Order = new();   // hunters, in the order they joined
        public readonly Dictionary<string, Member> Members = new(StringComparer.OrdinalIgnoreCase);
        public long GoUntil;                          // the strike is on until then (ms)
        public Vec3 Rally;                            // where the squad gathers
        public long RallyAt;                          // when the rally point was worked out (ms)
        public Vec3 RallyFor;                         // the target position it was worked out for
    }

    private static readonly Dictionary<string, Squad> Squads = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>squad odds asked lately (under the hunt lock): key = target, enemies, their hp, the hunters.</summary>
    private static readonly Dictionary<string, (double Odds, long At)> OddsCache = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>a member that stops reporting for this long has dropped out (a member gearing up reports every tick too).</summary>
    private const int BeatTimeoutMs = 4000;
    /// <summary>longest the ones at the rally point wait for the rest while more are still coming.</summary>
    private const int MusterLimitMs = 75_000;
    /// <summary>how long they wait when nobody else is coming (a few seconds for stragglers).</summary>
    private const int MusterAloneMs = 6000;
    /// <summary>a strike lasts at least this long, and as long as someone is fighting.</summary>
    private const int StrikeLatchMs = 25_000;
    /// <summary>how far from the target the squad gathers: out of their reach, in sight.</summary>
    public const double RallyDistance = 20;

    /// <summary>a member wherever it is in these squads, or null. called under the lock.</summary>
    private static Member? MemberAt(List<Squad> squads, string bot)
    {
        foreach (var s in squads) if (s.Members.TryGetValue(bot, out var m)) return m;
        return null;
    }

    private static Squad SquadOf(string target)
    {
        if (!Squads.TryGetValue(target, out var sq)) Squads[target] = sq = new Squad();
        return sq;
    }

    private static Member MemberOf(Squad sq, string bot, long now)
    {
        if (!sq.Order.Contains(bot, StringComparer.OrdinalIgnoreCase)) sq.Order.Add(bot);
        if (!sq.Members.TryGetValue(bot, out var m)) sq.Members[bot] = m = new Member { Phase = SquadPhase.Coming, Beat = now };
        return m;
    }

    private static void RemoveFromSquad(string target, Squad sq, string bot)
    {
        sq.Order.RemoveAll(n => n.Equals(bot, StringComparison.OrdinalIgnoreCase));
        sq.Members.Remove(bot);
        if (sq.Order.Count == 0) Squads.Remove(target);
    }

    private static void Prune(Squad sq, long now)
    {
        foreach (var n in sq.Order.ToArray())
            if (!sq.Members.TryGetValue(n, out var m) || now - m.Beat > BeatTimeoutMs) { sq.Order.Remove(n); sq.Members.Remove(n); }
    }

    public static void Join(string target, string bot)
    {
        long now = Environment.TickCount64;
        lock (HuntGate) MemberOf(SquadOf(target), bot, now).Beat = now;
    }

    public static void Leave(string target, string bot)
    {
        lock (HuntGate)
        {
            if (Squads.TryGetValue(target, out var sq)) RemoveFromSquad(target, sq, bot);
        }
    }

    /// <summary>
    /// a squad member's report (every tick of its hunt, also while it is away gearing up): where it is and what it is
    /// doing. it is also what keeps it in the squad.
    /// </summary>
    public static void Beat(string target, string bot, SquadPhase phase, Vec3 pos, string dimension)
    {
        long now = Environment.TickCount64;
        lock (HuntGate)
        {
            var sq = SquadOf(target);
            var m = MemberOf(sq, bot, now);
            // (a rally point that swings as the target turns round has a hunter "there" and "not quite" by turns: the wait
            // counts from when it first got there, unless it really left for a while. reset on every flicker, "waited
            // long enough" never came and three bots crouched 20 blocks from a player in nothing for two minutes)
            if (phase == SquadPhase.Ready && m.Phase != SquadPhase.Ready && now - m.LastReady > 5000) m.ReadySince = now;
            if (phase == SquadPhase.Ready) m.LastReady = now;
            m.Phase = phase;
            m.Pos = pos;
            m.Dimension = dimension;
            m.Beat = now;
            if (phase == SquadPhase.Fighting)
            {
                // someone is in it: everyone else comes now (a fight already going is the time to join, the target is
                // busy and hurt), and the strike lasts as long as the fighting does
                m.FoughtAt = now;
                sq.GoUntil = Math.Max(sq.GoUntil, now + 8000);
            }
        }
    }

    /// <summary>my place in the squad: slot index and squad size (everyone reporting, away or not).</summary>
    public static (int Slot, int Size) SlotOf(string target, string bot)
    {
        long now = Environment.TickCount64;
        lock (HuntGate)
        {
            var sq = SquadOf(target);
            MemberOf(sq, bot, now).Beat = now;
            Prune(sq, now);
            int i = sq.Order.FindIndex(n => n.Equals(bot, StringComparison.OrdinalIgnoreCase));
            return (Math.Max(i, 0), Math.Max(sq.Order.Count, 1));
        }
    }

    /// <summary>what the squad tells one member to do: go in now, or gather at <see cref="Rally"/> and wait.</summary>
    /// <param name="Weak">not going: even everyone who could come is too weak together. kit up instead of waiting.</param>
    public sealed record Orders(bool Go, Vec3 Rally, int Ready, int Need, int Coming, string Why, bool Weak = false, double Odds = 0);

    /// <summary>a hunter as a fighter, by its last report (the starter kit if it never said). called under the lock.</summary>
    private static FightModel.Fighter FighterNow(string bot) =>
        Hunters.TryGetValue(bot, out var h) ? (h.State.Me ?? FightModel.Reference).WithHealth(h.State.Health > 0 ? h.State.Health : 20) : FightModel.Reference;

    /// <summary>
    /// how many hunters a target needs at once: two for someone in nothing, four with a stone sword, six to eight in
    /// iron or better.
    /// </summary>
    public static int NeedFor(string target)
    {
        // (worked out at most once a second per target: every hunter's muster asks for it every tick, under the hunt's
        // lock, and each answer is up to eight whole fight simulations)
        long now = Environment.TickCount64;
        lock (HuntGate)
            if (NeedCache.TryGetValue(target, out var c) && now - c.At < 1000) return c.Need;
        int need = WorkOutNeed(target);
        lock (HuntGate) NeedCache[target] = (need, now);
        return need;
    }

    private static readonly Dictionary<string, (int Need, long At)> NeedCache = new(StringComparer.OrdinalIgnoreCase);

    private static int WorkOutNeed(string target)
    {
        var them = FighterOf(target);
        if (them == null) return 2;
        // (the squad as it is: the average of its hunters' kit, the starter kit if nobody reported yet)
        List<FightModel.Fighter> ours;
        lock (HuntGate)
            ours = Hunters.Values.Where(h => string.Equals(h.Assigned, target, StringComparison.OrdinalIgnoreCase) && h.State.Me != null)
                .Select(h => h.State.Me!).ToList();
        var typical = ours.Count == 0 ? FightModel.Reference : ours.OrderBy(FightModel.Score).ElementAt(ours.Count / 2);
        return Math.Clamp(FightModel.Needed(typical.WithHealth(20), them), 2, 8);
    }

    /// <summary>
    /// the muster: the squad gathers at one point out of the target's reach and goes in together once enough are
    /// there, instead of arriving one at a time to be killed one at a time (a player with a stone axe killed three bots
    /// in fifteen seconds that way). a fight anywhere calls everyone in. a member far behind is not waited for forever,
    /// and a lone hunter always goes.
    /// </summary>
    /// <param name="targetHealth">their health as we see it (-1 unknown): a hurt target is worth going in on early.</param>
    /// <param name="targetYaw">which way they face (degrees, -1000 unknown): the squad gathers behind them.</param>
    public static Orders Muster(string target, string bot, Vec3 targetPos, float targetHealth = -1, float targetYaw = -1000)
    {
        lock (HuntGate)
        {
            var o = MusterAll(target, bot, targetPos, targetHealth, targetYaw);
            if (!o.Go || o.Why == "alone") return o;
            // the go is for the ones at the fight. a hunter still far off does not run in on its own (four bots that
            // "went" from four sides 100 blocks apart arrived one at a time and died one at a time): it heads for
            // where the others are and joins them, and goes in from there
            var squads = new List<Squad> { SquadOf(target) };
            foreach (var t in GroupOf(target))
                if (!t.Equals(target, StringComparison.OrdinalIgnoreCase) && Squads.TryGetValue(t, out var other)) squads.Add(other);
            var mine = MemberAt(squads, bot);
            if (mine == null || mine.Phase is SquadPhase.Ready or SquadPhase.Fighting) return o;
            double far = Math.Sqrt(Mth.Square(mine.Pos.X - targetPos.X) + Mth.Square(mine.Pos.Z - targetPos.Z));
            if (far <= RallyDistance + Constants.StrikeJoinSlack) return o;
            var group = squads.SelectMany(s => s.Members.Values).Where(m => m.Phase is SquadPhase.Ready or SquadPhase.Fighting).ToList();
            var meet = group.Count == 0 ? o.Rally
                : new Vec3(group.Average(m => m.Pos.X), group.Average(m => m.Pos.Y), group.Average(m => m.Pos.Z));
            return o with { Go = false, Rally = meet, Why = "catching up with the others" };
        }
    }

    private static Orders MusterAll(string target, string bot, Vec3 targetPos, float targetHealth, float targetYaw)
    {
        long now = Environment.TickCount64;
        {
            var sq = SquadOf(target);
            MemberOf(sq, bot, now);
            // players together are one fight: the squads on all of them gather and go as one. the hunters on
            // pressure duty are not part of it (they are already in, and their fight is no reason for the others to
            // come before they are ready)
            var group = GroupOf(target);
            var squads = new List<Squad> { sq };
            foreach (var t in group)
                if (!t.Equals(target, StringComparison.OrdinalIgnoreCase) && Squads.TryGetValue(t, out var other)) squads.Add(other);
            foreach (var s in squads) Prune(s, now);
            var members = squads.SelectMany(s => s.Order.Select(n => s.Members[n])).ToList();
            int ready = members.Count(m => m.Phase == SquadPhase.Ready);
            int coming = members.Count(m => m.Phase is SquadPhase.Coming or SquadPhase.Away);
            int need = Math.Min(Math.Min(8, group.Sum(NeedFor)), members.Count);
            var rally = RallyPoint(sq, targetPos, now, targetYaw);

            // the odds of who is really there (at the rally point or in the fight), not of everyone assigned: the
            // squad that "went" at 4 against 1 arrived one bot at a time and died one at a time
            var names = squads.SelectMany(s => s.Order).ToList();
            var them = FighterOf(target) ?? FightModel.Reference;
            // (the same question from every member of the squad, every tick: answered once per half second)
            double OddsOf(IReadOnlyCollection<string> who, double theirHp)
            {
                string key = target + "|" + group.Length + "|" + (int)theirHp + "|" + string.Join(",", who.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
                if (OddsCache.TryGetValue(key, out var c) && now - c.At < 500) return c.Odds;
                double odds = FightModel.Odds(who.Select(FighterNow).ToList(), them.WithHealth(theirHp), group.Length);
                if (OddsCache.Count > 256) foreach (var k in OddsCache.Where(kv => now - kv.Value.At >= 500).Select(kv => kv.Key).ToList()) OddsCache.Remove(k);
                OddsCache[key] = (odds, now);
                return odds;
            }
            var here = names.Where(n => MemberAt(squads, n) is { Phase: SquadPhase.Ready or SquadPhase.Fighting }).ToList();
            double hp = targetHealth > 0 ? targetHealth : 20;
            double oddsHere = OddsOf(here, hp), oddsAll = OddsOf(names, 20);
            bool weakAll = oddsAll < FightModel.TakeMargin;   // even all of us together would lose: kit up, do not wait

            if (members.Count <= 1)
            {
                double alone = OddsOf([bot], hp);
                return alone >= FightModel.TakeMargin
                    ? new Orders(true, rally, ready, need, coming, "alone", Odds: alone)
                    : new Orders(false, rally, ready, need, coming, $"alone and too weak (odds {alone:F1})", Weak: true, Odds: alone);
            }
            void GoAll(long until) { foreach (var s in squads) s.GoUntil = Math.Max(s.GoUntil, until); }
            if (members.Any(m => m.Phase == SquadPhase.Fighting && now - m.FoughtAt < 3000))
            {
                // a teammate in a fight: everyone near comes in, when that makes it a fight we win. otherwise more of
                // us running in one at a time is just more kills for them
                if (oddsHere >= FightModel.TakeMargin || oddsAll >= FightModel.TakeMargin && targetHealth is > 0 and <= 10)
                {
                    GoAll(now + 8000);
                    return new Orders(true, rally, ready, need, coming, "a teammate is fighting", Odds: oddsHere);
                }
            }
            if (squads.Any(s => now < s.GoUntil)) return new Orders(true, rally, ready, need, coming, "the strike is on", Odds: oddsHere);

            long firstReady = members.Where(m => m.Phase == SquadPhase.Ready).Select(m => m.ReadySince).DefaultIfEmpty(now).Min();
            string? why = null;
            // (against someone in next to nothing the war's own lower margin: the strike the war sent must also go in)
            double goMargin = GearOf(target) is { } tg && tg < Constants.WeakGear ? Math.Min(FightModel.PlanMargin, Constants.AssaultMarginWeak) : FightModel.PlanMargin;
            if (oddsHere >= goMargin) why = $"{here.Count} of us here, odds {oddsHere:F1}";
            // a weaker hand is enough when they are already hurt (counted in oddsHere), or busy with the pressure hunters
            else if (oddsHere >= FightModel.TakeMargin && targetHealth is > 0 and <= 8) why = $"they're hurt ({targetHealth:F0} hp), odds {oddsHere:F1}";
            // nobody else is coming / waited long enough: only when the ones here still win it
            else if (ready > 0 && coming == 0 && now - firstReady > MusterAloneMs && oddsHere >= FightModel.TakeMargin) why = $"nobody else is coming, odds {oddsHere:F1}";
            else if (ready > 0 && now - firstReady > MusterLimitMs && oddsHere >= FightModel.TakeMargin) why = $"waited long enough, odds {oddsHere:F1}";
            if (why == null)
                return weakAll || ready > 0 && coming == 0 && now - firstReady > MusterAloneMs
                    ? new Orders(false, rally, ready, need, coming, $"too weak even all together (odds {oddsAll:F1})", Weak: true, Odds: oddsHere)
                    : new Orders(false, rally, ready, need, coming, $"gathering (odds here {oddsHere:F1}, all {oddsAll:F1})", Odds: oddsHere);
            GoAll(now + StrikeLatchMs);
            return new Orders(true, rally, ready, need, coming, why, Odds: oddsHere);
        }
    }

    /// <summary>
    /// the rally point: <see cref="RallyDistance"/> from the target on the side the squad is coming from (the
    /// average direction of the members from the target), moved along when the target moves. called under the lock.
    /// </summary>
    private static Vec3 RallyPoint(Squad sq, Vec3 targetPos, long now, float targetYaw = -1000)
    {
        if (now - sq.RallyAt < 2000 && sq.RallyFor.DistanceToSqr(targetPos) < 36) return sq.Rally;
        // some of us are already gathered: the others meet them where they stand (a point worked out afresh from the
        // target kept sliding about as it moved, and the squad waited in a line instead of a group). only while that
        // spot is still a sensible distance from the target
        var gathered = sq.Members.Values.Where(m => m.Phase == SquadPhase.Ready && now - m.Beat <= BeatTimeoutMs).ToList();
        if (gathered.Count > 0)
        {
            var at = new Vec3(gathered.Average(m => m.Pos.X), gathered.Average(m => m.Pos.Y), gathered.Average(m => m.Pos.Z));
            double d = Math.Sqrt(Mth.Square(at.X - targetPos.X) + Mth.Square(at.Z - targetPos.Z));
            if (d >= RallyDistance * 0.6 && d <= RallyDistance * 1.8)
            {
                sq.Rally = at;
                sq.RallyAt = now;
                sq.RallyFor = targetPos;
                return at;
            }
        }
        double sx = 0, sz = 0;
        foreach (var m in sq.Members.Values)
        {
            double d = Math.Sqrt(Mth.Square(m.Pos.X - targetPos.X) + Mth.Square(m.Pos.Z - targetPos.Z));
            if (d < 1 || d > 400) continue;
            sx += (m.Pos.X - targetPos.X) / d;
            sz += (m.Pos.Z - targetPos.Z) / d;
        }
        double len = Math.Sqrt(sx * sx + sz * sz);
        // and behind them where we can: out of their view (a player looks along -sin(yaw), cos(yaw)). blended with the
        // way we come in, so the squad does not walk all the way round them
        if (targetYaw > -999 && len > 0.01)
        {
            double r = targetYaw * Math.PI / 180;
            sx = sx / len + Math.Sin(r) * 0.7;
            sz = sz / len - Math.Cos(r) * 0.7;
            len = Math.Sqrt(sx * sx + sz * sz);
        }
        double ux = len > 0.01 ? sx / len : 1, uz = len > 0.01 ? sz / len : 0;
        sq.Rally = new Vec3(targetPos.X + ux * RallyDistance, targetPos.Y, targetPos.Z + uz * RallyDistance);
        sq.RallyAt = now;
        sq.RallyFor = targetPos;
        return sq.Rally;
    }

    /// <summary>is this squad's strike on right now?</summary>
    public static bool Striking(string target)
    {
        lock (HuntGate) return Squads.TryGetValue(target, out var sq) && Environment.TickCount64 < sq.GoUntil;
    }

    /// <summary>each squad member's phase (for the website): away, coming, ready or fighting.</summary>
    public static Dictionary<string, string> Phases(string target)
    {
        long now = Environment.TickCount64;
        lock (HuntGate)
            return Squads.TryGetValue(target, out var sq)
                ? sq.Members.Where(kv => now - kv.Value.Beat <= BeatTimeoutMs)
                    .ToDictionary(kv => kv.Key, kv => kv.Value.Phase.ToString().ToLowerInvariant(), StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>the hunters of each player right now (for the website).</summary>
    public static Dictionary<string, string[]> Squadrons()
    {
        long now = Environment.TickCount64;
        var result = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        lock (HuntGate)
            foreach (var (target, sq) in Squads)
            {
                var live = sq.Order.Where(n => sq.Members.TryGetValue(n, out var m) && now - m.Beat <= BeatTimeoutMs).ToArray();
                if (live.Length > 0) result[target] = live;
            }
        return result;
    }
}
