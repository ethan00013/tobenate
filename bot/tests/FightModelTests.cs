using Tobenate.Ai.Pvp;
using Tobenate.Data;
using Xunit;

namespace Tobenate.Tests;

public class FightModelTests
{
    public FightModelTests() => GameDataFixture.Ensure();

    private static FightModel.Fighter Kit(double armor, double tough, string weapon, bool shield = false, double hp = 20) =>
        new(armor, tough, [FightModel.Fist, FightModel.WeaponOf(weapon)!], shield, false, hp);

    [Fact]
    public void AfterArmor_matches_the_games_formula()
    {
        // CombatRules.getDamageAfterAbsorb: 6 damage on 20 armor / 8 toughness -> 6 * (1 - 18.5 / 25)
        Assert.Equal(1.56, FightModel.AfterArmor(6, 20, 8), 3);
        // no armor: all of it
        Assert.Equal(7, FightModel.AfterArmor(7, 0, 0), 6);
        // the floor of armor / 5 holds against a big hit: 100 on 10 armor -> 100 * (1 - 2 / 25)
        Assert.Equal(92, FightModel.AfterArmor(100, 10, 0), 6);
    }

    [Theory]
    [InlineData(3.0, 15, 0)]
    [InlineData(5.5, 20, 8)]
    [InlineData(1.0, 0, 0)]
    public void RawDamage_inverts_AfterArmor(double taken, double armor, double tough)
    {
        double raw = FightModel.RawDamage(taken, armor, tough);
        Assert.Equal(taken, FightModel.AfterArmor(raw, armor, tough), 3);
    }

    [Fact]
    public void Odds_with_nobody_is_zero() => Assert.Equal(0, FightModel.Odds([], FightModel.Reference));

    [Fact]
    public void Odds_of_equals_is_even_and_more_of_us_is_better()
    {
        var r = FightModel.Reference;
        double one = FightModel.Odds([r], r), two = FightModel.Odds([r, r], r), three = FightModel.Odds([r, r, r], r);
        Assert.InRange(one, 0.6, 1.4);
        Assert.True(two > one, $"2 v 1 ({two}) should beat 1 v 1 ({one})");
        Assert.True(three > two, $"3 v 1 ({three}) should beat 2 v 1 ({two})");
        // a person hits harder than the numbers (PlayerEdge): one even fight is a little under 1 for us
        Assert.Equal(1 / FightModel.PlayerEdge, one, 3);
        // and two of them against the two of us is worse than two on one
        double twoTwo = FightModel.Odds([r, r], r, enemies: 2);
        Assert.InRange(twoTwo, 0.01, two);
    }

    [Fact]
    public void Armor_and_a_better_weapon_raise_the_odds()
    {
        var bare = FightModel.Reference;
        var iron = Kit(15, 0, "iron_sword");
        Assert.True(FightModel.Odds([iron], bare) > FightModel.Odds([bare], bare));
        Assert.True(FightModel.Odds([bare], iron) < FightModel.Odds([bare], bare));
        Assert.True(FightModel.Score(iron) > FightModel.Score(bare));
        Assert.Equal(0, FightModel.Score(bare), 6);
    }

    [Fact]
    public void A_shield_only_stops_what_is_not_an_axe()
    {
        var sword = Kit(0, 0, "iron_sword");
        var axe = Kit(0, 0, "iron_axe");
        var shielded = Kit(0, 0, "iron_sword", shield: true);
        Assert.True(FightModel.TicksToKill(sword, shielded) > FightModel.TicksToKill(sword, Kit(0, 0, "iron_sword")));
        Assert.Equal(FightModel.TicksToKill(axe, Kit(0, 0, "iron_sword")), FightModel.TicksToKill(axe, shielded), 6);
    }

    [Fact]
    public void HitsToKill_counts_full_hits()
    {
        var stone = GameData.Item("stone_sword")!;
        int expected = (int)Math.Ceiling(20 / (1 + stone.AttackDamage) - 1e-6);
        Assert.Equal(expected, FightModel.HitsToKill(FightModel.Reference, FightModel.Reference));
        // a totem is a second life
        var totem = FightModel.Reference with { Totem = true };
        Assert.True(FightModel.HitsToKill(FightModel.Reference, totem) > expected);
    }

    [Fact]
    public void Needed_grows_with_the_enemy_and_is_capped()
    {
        var bare = FightModel.Reference;
        var diamond = Kit(20, 8, "diamond_sword");
        int vsBare = FightModel.Needed(bare, bare), vsDiamond = FightModel.Needed(bare, diamond);
        Assert.InRange(vsBare, 1, 8);
        Assert.True(vsDiamond >= vsBare);
        Assert.True(FightModel.Needed(bare, diamond, max: 3) <= 3);
    }

    [Fact]
    public void Team_damage_is_capped_by_hurt_immunity()
    {
        var r = FightModel.Reference;
        double one = FightModel.TeamDps([r], r), ten = FightModel.TeamDps(Enumerable.Repeat(r, 10), r);
        // never more than one full hit per immunity window, whoever swings
        var stone = GameData.Item("stone_sword")!;
        Assert.True(ten <= (1 + stone.AttackDamage) / FightModel.Immunity + 1e-9);
        Assert.True(ten >= one * 0.85 - 1e-9);
    }
}
