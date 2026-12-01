using Tobenate.Entities;
using Tobenate.Physics;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// fights a player until they die: chases them, hits at full attack strength and jumps for critical hits. with the
/// best weapon by default, or bare fisted.
/// </summary>
public sealed class AttackTask : BotTask
{
    public override bool AllowsDetours => false;   // a fight: no wandering off for drops
    private readonly string _player;
    private readonly bool _fist;
    private int _unseenTicks, _hits;
    private int _attacksAtStart = -1;

    public AttackTask(string player, bool fist)
    {
        _player = player;
        _fist = fist;
    }

    public override string Name => $"attacking {_player}" + (_fist ? " with my fists" : "");
    public override string? CombatTarget => _player;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        if (bot.Players.GetByName(_player) == null)
            return Fail(_player + " left");

        var target = bot.Entities.PlayerNamed(_player);
        if (target == null)
        {
            // out of tracking range (or dead and respawned far away): the server no longer tells us where they are
            if (++_unseenTicks > 20 * 10) return Fail("can't see " + _player);
            bot.Nav.Stop();
            return TaskStatus.Running;
        }
        _unseenTicks = 0;

        // a dead player stays in the world (health 0) until they press respawn
        if (target.Health is >= 0 and <= 0.01f)
        {
            if (_hits > 0)
            {
                bot.Memory.Count("kills_player");
                brain.Say($"gg {_player} ({_hits} hits)");
            }
            else brain.Say($"{_player} died, but not by me", important: false);
            return TaskStatus.Done;
        }

        if (_attacksAtStart < 0) _attacksAtStart = bot.Items.AttackCount;
        brain.Combat.Engage(target, ref input, _fist);
        _hits = bot.Items.AttackCount - _attacksAtStart;
        return TaskStatus.Running;
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        brain.Combat.Clear();
        brain.Bot.Nav.Stop();
    }
}
