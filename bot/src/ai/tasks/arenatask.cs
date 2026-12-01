using Tobenate.Entities;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>
/// guards a box (like /fill x1 y1 z1 x2 y2 z2): attacks any other player standing inside it, one at a time, and
/// goes back to the middle when nobody is in. runs until !stop.
/// </summary>
public sealed class ArenaTask : BotTask
{
    public override bool AllowsDetours => false;   // a fight: no wandering off for drops
    private readonly int _minX, _minY, _minZ, _maxX, _maxY, _maxZ;
    private int _targetId = -1;
    private int _kills;

    public ArenaTask(int x1, int y1, int z1, int x2, int y2, int z2)
    {
        _minX = Math.Min(x1, x2); _maxX = Math.Max(x1, x2);
        _minY = Math.Min(y1, y2); _maxY = Math.Max(y1, y2);
        _minZ = Math.Min(z1, z2); _maxZ = Math.Max(z1, z2);
    }

    public override string Name => $"guarding arena {_minX} {_minY} {_minZ} to {_maxX} {_maxY} {_maxZ}";
    public override bool Patient => true;

    private bool Inside(Util.Vec3 p) =>
        p.X >= _minX && p.X < _maxX + 1 && p.Y >= _minY && p.Y < _maxY + 1 && p.Z >= _minZ && p.Z < _maxZ + 1;

    private static bool Dead(TrackedEntity e) => e.Health is >= 0 and <= 0.01f;

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        brain.NoBuild = true;   // re-asserted each tick: dying stops the task's hooks but keeps the task

        var old = bot.Entities.Get(_targetId);
        if (old != null && old.IsPlayer && Dead(old) && Inside(old.Position)) _kills++;

        // re-pick every tick among everyone inside the box: closest wins, with a bonus for whoever is hitting us
        // and for the current target so the bot does not flip-flop between two people at similar distances
        var from = bot.Body.Pos;
        TrackedEntity? target = null;
        double best = double.MaxValue;
        foreach (var e in bot.Entities.All)
        {
            if (e.Id == bot.Entities.SelfId || !e.IsPlayer || Dead(e) || !Inside(e.Position)) continue;
            double score = e.Position.DistanceTo(from);
            if (e.Id == _targetId) score -= 2.5;
            if (bot.Status.LastDamageSourceEntity == e.Id && bot.TickCount - bot.Status.LastDamagedTick < 60) score -= 6;
            if (score < best) { best = score; target = e; }
        }
        if (target?.Id != _targetId)
        {
            _targetId = target?.Id ?? -1;
            brain.Combat.Clear();
            if (target != null) brain.Say($"{bot.Entities.NameOf(target)} is in the arena!", important: false);
        }

        if (target != null)
        {
            brain.Combat.Engage(target, ref input);
            return TaskStatus.Running;
        }

        // nobody to hit: wait in the middle of the box
        brain.Combat.Clear();
        double cx = (_minX + _maxX + 1) / 2.0, cz = (_minZ + _maxZ + 1) / 2.0;
        double dx = bot.Body.Pos.X - cx, dz = bot.Body.Pos.Z - cz;
        if (!Inside(bot.Body.Pos) || dx * dx + dz * dz > 25)
        {
            if (!bot.Nav.Active)
                bot.Nav.GoTo(new GoalNear(new BlockPos((int)Math.Floor(cx), _minY, (int)Math.Floor(cz)), 2), new NavOptions { MaxNodes = 6000, AllowPlace = false, AllowBreak = false, Strict = true });
            bot.Nav.Tick(ref input);
        }
        else bot.Nav.Stop();
        return TaskStatus.Running;
    }

    public override void Stop(Brain brain)
    {
        base.Stop(brain);
        brain.NoBuild = false;
        brain.Combat.Clear();
        brain.Bot.Nav.Stop();
    }
}
