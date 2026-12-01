using Tobenate.Ai.Pvp;
using Tobenate.Manage;
using Tobenate.Util;
using Tobenate.World;
using Xunit;

// the coordinator is one static table for the whole process: the tests take turns
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Tobenate.Tests;

/// <summary>the fleet's shared logic that needs no live bot. every test uses names of its own (the state is static).</summary>
public class CoordinatorTests
{
    public CoordinatorTests() => GameDataFixture.Ensure();

    private static string Name(string what) => what + Guid.NewGuid().ToString("N")[..6];

    [Fact]
    public void One_bot_takes_each_swing_window()
    {
        string target = Name("t"), a = Name("a"), b = Name("b");
        Assert.True(Coordinator.TakeSwing(target, a));
        Assert.False(Coordinator.TakeSwing(target, b));   // inside a's window
        Assert.True(Coordinator.TakeSwing(target, a));    // a again is fine
    }

    [Fact]
    public void A_claimed_tree_is_left_to_its_bot()
    {
        string a = Name("a"), b = Name("b");
        var tree = new BlockPos(1000, 64, 1000);
        Assert.True(Coordinator.TryClaimBlock(a, tree));
        Assert.False(Coordinator.TryClaimBlock(b, tree.Offset(3, 0, 2)));   // within the claim radius
        Assert.True(Coordinator.TryClaimBlock(b, tree.Offset(40, 0, 0)));   // well away
        Coordinator.Release(a);
        Coordinator.Release(b);
    }

    [Fact]
    public void Someone_who_hit_one_of_us_is_an_enemy_and_a_member_never_is()
    {
        string bot = Name("bot"), attacker = Name("att"), stranger = Name("str");
        Coordinator.AddMember(bot);
        try
        {
            Coordinator.CallForHelp(bot, attacker, new Vec3(0, 64, 0), "overworld");
            Assert.True(Coordinator.IsFleetEnemy(attacker));
            Assert.False(Coordinator.IsFleetEnemy(stranger));
            Assert.False(Coordinator.IsFleetEnemy(bot));
        }
        finally { Coordinator.RemoveMember(bot); }
    }

    [Fact]
    public void The_hunters_split_over_two_targets()
    {
        string h1 = Name("h"), h2 = Name("h"), t1 = Name("t"), t2 = Name("t");
        var targets = new[] { t1, t2 };
        var s1 = new Coordinator.HunterState(h1, new Vec3(0, 64, 0), "overworld", 5, 20, false);
        var s2 = new Coordinator.HunterState(h2, new Vec3(10, 64, 0), "overworld", 5, 20, false);
        Coordinator.Assign(s1, targets);
        Coordinator.Assign(s2, targets);
        string? a1 = Coordinator.Assign(s1, targets), a2 = Coordinator.AssignmentOf(h2);
        Assert.NotNull(a1);
        Assert.NotNull(a2);
        Assert.NotEqual(a1, a2);
        // and a hunted player counts as an enemy while that lasts
        Assert.True(Coordinator.IsFleetEnemy(a1!));
        Coordinator.StopHunting(h1);
        Coordinator.StopHunting(h2);
    }

    [Fact]
    public void A_lone_hunter_goes_in_only_when_it_wins()
    {
        string weak = Name("w"), strong = Name("s"), t1 = Name("t"), t2 = Name("t");
        var at = new Vec3(500, 64, 500);
        // never told the allocator anything: the starter kit against the starter kit is no fight to take alone
        var o = Coordinator.Muster(t1, weak, at);
        Assert.False(o.Go);
        Assert.True(o.Weak);
        // in iron against someone in nothing
        var iron = new FightModel.Fighter(15, 0, [FightModel.Fist, FightModel.WeaponOf("iron_sword")!], true, false, 20);
        Coordinator.Assign(new Coordinator.HunterState(strong, at.Add(30, 0, 0), "overworld", 10, 20, false, 20, iron), [t2]);
        var o2 = Coordinator.Muster(t2, strong, at);
        Assert.True(o2.Go);
        Assert.Equal("alone", o2.Why);
        Coordinator.Leave(t1, weak);
        Coordinator.Leave(t2, strong);
        Coordinator.StopHunting(strong);
    }

    [Fact]
    public void Unreachable_until_they_move_off()
    {
        string player = Name("p"), bot = Name("b");
        var spot = new Vec3(-300, 90, -300);
        Coordinator.Report(player, spot, "overworld", Vec3.Zero);
        Coordinator.NoteUnreachable(player, bot, spot);
        Assert.True(Coordinator.Unreachable(player));   // the only one of us on them found no way
        Coordinator.Report(player, spot.Add(40, 0, 0), "overworld", Vec3.Zero);
        Assert.False(Coordinator.Unreachable(player));  // they came down off it
    }

    [Fact]
    public void A_line_is_said_once_for_the_fleet()
    {
        string key = Name("gg ");
        Assert.True(Coordinator.FirstToSay(key));
        Assert.False(Coordinator.FirstToSay(key));
    }

    [Fact]
    public void With_nobody_to_fight_the_war_builds()
    {
        string server = Name("srv") + ":1", bot = Name("b");
        Coordinator.AddMember(bot);
        try
        {
            var me = FightModel.Reference;
            Coordinator.ReportSoldier(new Coordinator.Soldier(bot, server, "overworld", new Vec3(0, 64, 0), me, 0.5, false, true, 20, 20, false,
                [], Environment.TickCount64));
            var plan = Coordinator.War(server);
            Assert.Equal(Coordinator.WarMode.Build, plan.Mode);
            Assert.Empty(plan.Strike);
            Assert.Empty(plan.Targets);
        }
        finally
        {
            Coordinator.LeaveWar(bot);
            Coordinator.RemoveMember(bot);
        }
    }

    [Fact]
    public void No_base_from_one_lone_chest()
    {
        string server = Name("srv") + ":2";
        Coordinator.NoteBaseBlocks(server, "overworld", new Vec3(2000, 64, 2000), 16,
            [(new BlockPos(2000, 64, 2000), "chest")], _ => true);
        Assert.Empty(Coordinator.Bases(server, "overworld"));
    }
}
