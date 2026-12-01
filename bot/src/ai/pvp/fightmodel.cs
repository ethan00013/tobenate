using Tobenate.Ai.Survival;
using Tobenate.Ai.Tasks;
using Tobenate.Data;
using Tobenate.Entities;
using Tobenate.Inventory;

namespace Tobenate.Ai.Pvp;

/// <summary>
/// how a melee fight between players goes, worked out the way the game does it instead of adding up item numbers:
/// <list type="bullet">
/// <item>a hit: 1 + the weapon's attack damage, once per full swing (20 / (4 + attack speed) ticks), never faster
/// than the 10 ticks of hurt immunity</item>
/// <item>armor (CombatRules.getDamageAfterAbsorb): damage * (1 - clamp(armor - damage / (2 + toughness / 4),
/// armor / 5, 20) / 25)</item>
/// <item>a shield takes a good part of what is not an axe (an axe hit knocks it down)</item>
/// <item>a totem is a second life</item>
/// </list>
/// so an axe is a slow big hit and not "8 damage" next to a sword's 5, toughness counts, and a player in iron is
/// about as hard to kill as a bot in iron, not a diamond-only job. <see cref="Odds"/> weighs a whole fight, several
/// of us against one or more of them.
/// </summary>
public static class FightModel
{
    public sealed record Weapon(double Damage, double Cooldown, bool Axe);

    /// <summary>one fighter as far as a fight is concerned. <see cref="Weapons"/> always holds the bare fist.</summary>
    public sealed record Fighter(double Armor, double Toughness, IReadOnlyList<Weapon> Weapons, bool Shield, bool Totem, double Health)
    {
        public Fighter WithHealth(double hp) => this with { Health = hp };
    }

    public static readonly Weapon Fist = new(1, 10, false);

    /// <summary>the fighter we measure everyone against: full health, nothing on, a stone sword (the starter kit).</summary>
    public static readonly Fighter Reference = new(0, 0, [Fist, WeaponOf("stone_sword")!], false, false, 20);

    /// <summary>
    /// a fight is planned when it is at least this good for us: (their time to get through all of us) x (our killing
    /// speed) as <see cref="Odds"/> works it out. above 1 we win on paper; bots fight worse than people (fewer crits,
    /// worse spacing), so planning wants a good margin.
    /// </summary>
    public const double PlanMargin = 2.5;
    /// <summary>a fight that is already in reach is taken with less: walking away is not free either.</summary>
    public const double TakeMargin = 1.3;

    public static Weapon? WeaponOf(string item) => GameData.Item(item) is { } i ? WeaponOf(i) : null;

    private static Weapon? WeaponOf(ItemInfo i)
    {
        if (i.AttackDamage <= 0) return null;
        return new Weapon(1 + i.AttackDamage, Math.Max(10, i.AttackCooldownTicks), i.Name.EndsWith("_axe"));
    }

    /// <summary>what a player we can see has on (and in hand) right now.</summary>
    public static Fighter Of(TrackedEntity e)
    {
        double armor = 0, tough = 0;
        int bestTier = -1;
        for (int slot = GearScore.Feet; slot <= GearScore.Head; slot++)
        {
            if (!e.Equipment.TryGetValue(slot, out var piece) || piece.IsEmpty || piece.Info == null) continue;
            armor += piece.Info.Armor;
            tough += piece.Info.Toughness;
            bestTier = Math.Max(bestTier, piece.Info.Tier);
        }
        var weapons = new List<Weapon> { Fist };
        if (e.Equipment.TryGetValue(GearScore.MainHand, out var hand) && !hand.IsEmpty && hand.Info != null && WeaponOf(hand.Info) is { } w)
            weapons.Add(w);
        // holding a pickaxe or blocks says nothing about the sword in their hotbar: someone in armor has a sword of
        // about that material (stone at least)
        if (weapons.Count == 1 || weapons.Max(x => x.Damage) < 5)
        {
            string mat = Constants.MaterialTiers[Math.Clamp(bestTier, 1, Constants.MaterialTiers.Length - 1)];
            if (WeaponOf(mat + "_sword") is { } guess) weapons.Add(guess);
        }
        // how hard they have really hit one of us lately (crits, enchantments, a sword they swap to): the gear on show
        // undersold that badly (stone swords on paper, 9-14 a hit in fact, and bots planned no armor against it)
        if (e.IsPlayer && Manage.Coordinator.HitSeen(e.Uuid) is { } seen && seen > weapons.Max(x => x.Damage))
            weapons.Add(new Weapon(seen, Constants.SeenHitCooldown, false));
        bool shield = e.Equipment.TryGetValue(GearScore.OffHand, out var off) && off.Is("shield");
        bool totem = off?.Is("totem_of_undying") == true;
        double hp = e.Health > 0 ? e.Health : 20;
        if (off != null && (off.Is("golden_apple") || off.Is("enchanted_golden_apple"))) hp += 4;   // (absorption, regen)
        return new Fighter(armor, tough, weapons, shield, totem, hp);
    }

    /// <summary>
    /// us, from the inventory: what we wear or carry (we put it on), every weapon we hold, plus <paramref name="kit"/>
    /// as if we had it already (to ask "would this kit be enough?").
    /// </summary>
    public static Fighter Of(PlayerInventory inv, double health, IEnumerable<string>? kit = null)
    {
        var best = new Dictionary<string, ItemInfo>();
        var weapons = new List<Weapon> { Fist };
        bool shield = false, totem = false;
        void Consider(ItemInfo? i)
        {
            if (i == null) return;
            if (i.IsArmor && i.Slot != null && (!best.TryGetValue(i.Slot, out var cur) || Value(i) > Value(cur))) best[i.Slot] = i;
            if (i.IsWeapon && WeaponOf(i) is { } w) weapons.Add(w);
            if (i.Name == "shield") shield = true;
            if (i.Name == "totem_of_undying") totem = true;
        }
        foreach (int s in new[] { PlayerInventory.Head, PlayerInventory.Chest, PlayerInventory.Legs, PlayerInventory.Feet }.Concat(inv.StorageSlots()))
        {
            var st = inv[s];
            if (!st.IsEmpty && st.DurabilityLeft != 1) Consider(st.Info);
        }
        if (kit != null) foreach (var k in kit) Consider(GameData.Item(k));
        double armor = best.Values.Sum(i => i.Armor), tough = best.Values.Sum(i => i.Toughness);
        return new Fighter(armor, tough, weapons, shield, totem, health > 0 ? health : 20);
    }

    private static double Value(ItemInfo i) => i.Armor + i.Toughness * 0.5;

    /// <summary>damage left of one hit after armor (CombatRules.getDamageAfterAbsorb, no enchantments).</summary>
    public static double AfterArmor(double damage, double armor, double toughness)
    {
        double t = 2 + toughness / 4;
        double real = Math.Clamp(armor - damage / t, armor * 0.2, 20);
        return damage * (1 - real / 25);
    }

    /// <summary>a fighter's whole life: health, plus a second one with a totem.</summary>
    public static double Life(Fighter f) => f.Health + (f.Totem ? 20 : 0);

    /// <summary>the damage one hit of <paramref name="w"/> does to <paramref name="d"/> (armor, and the shield unless it is an axe).</summary>
    private static double HitOn(Weapon w, Fighter d)
    {
        double hit = AfterArmor(w.Damage, d.Armor, d.Toughness);
        if (d.Shield && !w.Axe) hit *= 0.6;   // (raised for part of the fight: not every hit lands on them)
        return hit;
    }

    /// <summary>a fighter's best way to hurt <paramref name="d"/>: damage per hit and ticks between hits.</summary>
    private static (double Hit, double Cooldown) BestAgainst(Fighter a, Fighter d)
    {
        (double, double) best = (0, 10);
        double bestRate = 0;
        foreach (var w in a.Weapons)
        {
            double hit = HitOn(w, d);
            if (hit / w.Cooldown > bestRate) { bestRate = hit / w.Cooldown; best = (hit, w.Cooldown); }
        }
        return best;
    }

    /// <summary>the hit before armor that leaves <paramref name="taken"/> after it (the inverse of <see cref="AfterArmor"/>).</summary>
    public static double RawDamage(double taken, double armor, double toughness)
    {
        double lo = taken, hi = taken * 5 + 1;
        for (int i = 0; i < 40; i++)
        {
            double mid = (lo + hi) / 2;
            if (AfterArmor(mid, armor, toughness) < taken) lo = mid; else hi = mid;
        }
        return (lo + hi) / 2;
    }

    /// <summary>full hits <paramref name="a"/> needs to finish <paramref name="d"/> off (their health as it is now).</summary>
    public static int HitsToKill(Fighter a, Fighter d)
    {
        var (hit, _) = BestAgainst(a, d);
        return hit <= 0 ? int.MaxValue : (int)Math.Ceiling(Life(d) / hit - 1e-6);
    }

    /// <summary>ticks <paramref name="a"/> takes to kill <paramref name="d"/> with its best weapon against them.</summary>
    public static double TicksToKill(Fighter a, Fighter d)
    {
        var (hit, cd) = BestAgainst(a, d);
        return hit <= 0 ? double.MaxValue : Life(d) / hit * cd;
    }

    /// <summary>
    /// how much damage per tick several fighters do to one defender together. the defender's hurt immunity caps it
    /// (LivingEntity.hurt): after a hit nothing lands for 10 ticks (a bigger hit only adds the difference), so the
    /// team gets one full hit per 10 ticks at most, whoever swings. the hardest hitters fill those slots first, and
    /// a crowd is not perfectly timed (some swings fall inside the immunity).
    /// </summary>
    public static double TeamDps(IEnumerable<Fighter> attackers, Fighter d)
    {
        var hits = attackers.Select(a => BestAgainst(a, d)).Where(h => h.Hit > 0).OrderByDescending(h => h.Hit).ToList();
        if (hits.Count == 0) return 0;
        double slots = 1.0 / Immunity, dps = 0;
        foreach (var (hit, cd) in hits)
        {
            double rate = Math.Min(1.0 / cd, slots);
            dps += hit * rate;
            slots -= rate;
            if (slots <= 1e-9) break;
        }
        return hits.Count > 1 ? dps * Crowd : dps;
    }

    /// <summary>ticks of hurt immunity after a full hit: the most often anyone can be hurt in full.</summary>
    public const double Immunity = 10;
    /// <summary>how much of the immunity-capped damage a group of bots really gets in (swings collide).</summary>
    private const double Crowd = 0.85;
    /// <summary>a person hits harder than the numbers say: jump crits (x1.5) and sprint hits land more often than ours.</summary>
    public const double PlayerEdge = 1.25;
    /// <summary>how many of us can stand round one player and swing (the rest wait their turn behind).</summary>
    public const int MaxAround = 4;

    /// <summary>
    /// how a fight of <paramref name="us"/> against <paramref name="enemies"/> players like <paramref name="them"/>
    /// goes: the damage we get in before the last of us dies, over their total life. above 1: we win on paper. it is
    /// played out: they each go for one of us (the easiest kill first), we all hit one of them (immunity capped,
    /// <see cref="TeamDps"/>), and each of us that falls takes its damage out of the fight. so more bots mostly means
    /// more bodies for them to cut through, not more damage: kit counts for far more than numbers.
    /// </summary>
    public static double Odds(IReadOnlyList<Fighter> us, Fighter them, int enemies = 1)
    {
        if (us.Count == 0) return 0;
        enemies = Math.Max(1, enemies);
        // (the easiest of us for them first)
        var alive = us.Select(u => (F: u, Hp: Life(u))).OrderBy(u => TicksToKill(them, u.F)).ToList();
        double dealt = 0;
        for (int guard = 0; alive.Count > 0 && guard < 64; guard++)
        {
            // enemies spread over the first of us, doubled up when there are more of them than us
            int k = Math.Min(alive.Count, enemies);
            var onMember = new double[alive.Count];
            for (int i = 0; i < k; i++)
            {
                int count = enemies / k + (i < enemies % k ? 1 : 0);
                onMember[i] = TeamDps(Enumerable.Repeat(them, count), alive[i].F) * PlayerEdge;
            }
            double t = double.MaxValue;
            for (int i = 0; i < k; i++) if (onMember[i] > 0) t = Math.Min(t, alive[i].Hp / onMember[i]);
            double ours = TeamDps(alive.Take(MaxAround * enemies).Select(a => a.F), them);
            if (t == double.MaxValue) return ours > 0 ? 100 : 0;   // they cannot hurt us
            dealt += ours * t;
            for (int i = k - 1; i >= 0; i--)
            {
                var a = alive[i];
                a.Hp -= onMember[i] * t;
                if (a.Hp <= 1e-6) alive.RemoveAt(i); else alive[i] = a;
            }
        }
        return dealt / (Life(them) * enemies);
    }

    /// <summary>
    /// one number for how strong a fighter is, for lists and the website: 0 for the starter kit (nothing on, a stone
    /// sword), +10 for every doubling of the 1 v 1 odds against it. a player in iron with a sword ~ 10, diamond ~ 25.
    /// </summary>
    public static double Score(Fighter f)
    {
        double s = TicksToKill(Reference, f) / TicksToKill(f, Reference);
        return Math.Max(0, 10 * Math.Log2(Math.Max(s, 1e-6)));
    }

    /// <summary>
    /// the n that wins: how many fighters like <paramref name="ours"/> it takes against them with the planning margin
    /// (capped at <paramref name="max"/>).
    /// </summary>
    public static int Needed(Fighter ours, Fighter them, int enemies = 1, int max = 8, double margin = PlanMargin)
    {
        for (int n = 1; n <= max; n++)
            if (Odds(Enumerable.Repeat(ours, n).ToList(), them, enemies) >= margin) return n;
        return max;
    }
}
