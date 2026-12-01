using Tobenate.Data;
using Tobenate.Pathing;
using Tobenate.Physics;
using Tobenate.World;

namespace Tobenate.Ai.Tasks;

/// <summary>go to a block, break it with the best tool we carry, and pick up what drops.</summary>
public sealed class MineBlockTask : BotTask
{
    private readonly BlockPos _pos;
    private readonly bool _collect;
    private int _expectedBlock = -1;
    private int _phase;   // 0 walk, 1 dig, 2 collect
    private int _digTicks;
    private int _sidesteps, _holdTicks;

    public MineBlockTask(BlockPos pos, bool collect = true)
    {
        _pos = pos;
        _collect = collect;
    }

    public BlockPos Pos => _pos;
    public override string Name => $"mining {_blockName} at {_pos}";
    private string _blockName = "block";

    protected override void Start(Brain brain)
    {
        int st = brain.Bot.Level.GetState(_pos.X, _pos.Y, _pos.Z);
        var b = GameData.BlockOfState(st);
        _expectedBlock = b.Id;
        _blockName = b.Name;
    }

    protected override TaskStatus Update(Brain brain, ref PlayerInput input)
    {
        var bot = brain.Bot;
        int st = bot.Level.GetState(_pos.X, _pos.Y, _pos.Z);
        var block = GameData.BlockOfState(st);
        bool gone = block.Id != _expectedBlock;

        if (_phase < 2 && gone)
        {
            if (_phase == 0) return TaskStatus.Done;   // someone else got it
            _phase = 2;
            bot.Memory.Count("blocks_mined");
            if (!_collect) return TaskStatus.Done;
            Run(new CollectDropsTask(_pos.Center, 6));
            return TaskStatus.Running;
        }
        if (_phase == 2) return TaskStatus.Done;

        if (!bot.CanEdit(_pos)) return Fail($"{block.Name} at {_pos} is inside spawn protection");
        // breaking a block that touches lava opens a path for the lava (to the hole and to us)
        if (PathContext.LavaNear(bot.Level, _pos.X, _pos.Y, _pos.Z) ||
            BlockRegistry.Instance.Fluid(bot.Level.GetState(_pos.X, _pos.Y - 1, _pos.Z)) == FluidKind.Lava)
            return Fail($"{block.Name} at {_pos} touches lava");

        var eye = bot.Body.EyePosition;
        double reach = Math.Sqrt(_pos.DistSqr(eye));
        if (_phase == 0)
        {
            if (reach <= 4.2 && (bot.Body.OnGround || bot.Body.InWater))
            {
                _phase = 1;
                bot.Nav.Stop();
            }
            else
            {
                // tunnelling is slow: allow ~3 s per block of distance
                int timeout = 20 * (60 + (int)(reach * 3));
                Run(new GoToTask(new GoalReach(_pos, 4.0), block.Name, timeoutTicks: timeout));
                _phase = 1;
                return TaskStatus.Running;
            }
        }

        // never dig out the block we stand on when what is under it would hurt us
        var feet = brain.Feet;
        if (_pos == feet.Below)
        {
            int under = bot.Level.GetState(_pos.X, _pos.Y - 1, _pos.Z);
            var reg = BlockRegistry.Instance;
            bool solidUnder = reg.Shape(under).Length > 0 && reg.Fluid(under) != FluidKind.Lava;
            if (!solidUnder && (reg.Fluid(under) == FluidKind.Lava || reg.IsAir(under) && reg.IsAir(bot.Level.GetState(_pos.X, _pos.Y - 2, _pos.Z))))
            {
                _phase = 0;   // step off it and mine it from the side
                Run(new GoToTask(new GoalReach(_pos, 4.0), "beside it", new NavOptions { Avoid = new[] { _pos.Above } }, 20 * 30));
                if (++_sidesteps > 3) return Fail("mining it would drop me into " + (reg.Fluid(under) == FluidKind.Lava ? "lava" : "a hole"));
                return TaskStatus.Running;
            }
        }

        // phase 1: dig
        if (reach > 5.0)
        {
            _phase = 0;
            return TaskStatus.Running;
        }
        // (a tool that never comes into hand used to wait here for ever, before the dig timeouts below were counted)
        if (!bot.Hotbar.HoldBestToolFor(block))
        {
            if (++_holdTicks > 20 * 10) return Fail($"could not take a tool in hand for {block.Name}");
            return TaskStatus.Running;
        }
        _holdTicks = 0;
        // not even a start after 12 s (a face it cannot reach or see): the next block is the better bet than a full minute of this
        if (_digTicks > 20 * 12 && bot.Digger.Progress < 0.03 && !(bot.Digger.IsDigging && bot.Digger.Target == _pos && bot.Digger.TicksLeft > 0))
            return Fail($"could not start breaking {block.Name}");
        if (++_digTicks > 20 * 60)
        {
            var b = bot.Body;
            brain.Debug($"could not break {block.Name} at {_pos}: progress {bot.Digger.Progress:F2} digging {bot.Digger.Target} " +
                        $"held {bot.Inventory.Inv.MainHand} ground {b.OnGround} water {b.InWater} eyeWater {b.EyeInWater} reach {reach:F1} " +
                        $"look {bot.Look.RemainingDegrees:F0}");
            return Fail($"could not break {block.Name}");
        }
        bot.Digger.Dig(_pos);
        return TaskStatus.Running;
    }

    protected override TaskStatus OnChildDone(Brain brain, BotTask child, TaskStatus status)
    {
        if (child is CollectDropsTask) return TaskStatus.Done;
        if (status == TaskStatus.Failed) return Fail(child.FailReason);
        return TaskStatus.Running;
    }
}
