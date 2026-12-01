using Tobenate.Core;
using Tobenate.Data;
using Tobenate.Net.Packets;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Interact;

/// <summary>
/// breaks blocks like MultiPlayerGameMode does: START_DESTROY_BLOCK, a swing every tick while the progress adds up,
/// STOP_DESTROY_BLOCK when it reaches 1, then the 5 tick destroy delay. the caller must keep calling
/// <see cref="Dig"/> every tick for the same block; if it stops, the break is aborted.
/// </summary>
public sealed class Digger
{
    private readonly Bot _bot;
    private BlockPos? _target;
    private int _targetItem;   // main hand item when the break started (MultiPlayerGameMode.destroyingItem)
    private float _progress;
    private int _face;
    private int _destroyDelay;
    private bool _calledThisTick;

    public Digger(Bot bot) => _bot = bot;

    public BlockPos? Target => _target;
    public float Progress => _progress;
    private float _lastPerTick;
    /// <summary>ticks until the block being dug breaks at the current speed (in water / in the air it is slower).</summary>
    public double TicksLeft => _target == null || _lastPerTick <= 0 ? 0 : (1 - _progress) / _lastPerTick;
    public bool IsDigging => _target != null;

    /// <summary>
    /// keep digging <paramref name="pos"/>. returns true once the block is gone (air/fluid now), false while working.
    /// the bot should already hold the right tool and look at the block (we turn the head here too).
    /// </summary>
    public bool Dig(BlockPos pos)
    {
        _calledThisTick = true;
        var level = _bot.Level;
        int state = level.GetState(pos.X, pos.Y, pos.Z);
        if (IsGone(state))
        {
            if (_target == pos) _target = null;
            return true;
        }
        var block = GameData.BlockOfState(state);
        if (block.Unbreakable || !_bot.CanEdit(pos)) return false;

        var eye = _bot.Body.EyePosition;
        int face = Face.Toward(pos, eye);
        _bot.Look.LookAtPoint(Face.Point(pos, face));

        if (_destroyDelay > 0) { _destroyDelay--; return false; }
        if (pos.DistSqr(eye) > Constants.DigReach * Constants.DigReach)
        {
            // out of reach (server allows 4.5 + 1): give the break up, so nobody waits on a dig that is not happening
            // (the navigator counts digging as progress)
            Abort();
            return false;
        }

        var held = _bot.Inventory.Inv.MainHand;
        float perTick = MiningSpeed.ProgressPerTick(block, held, Conditions());
        // like MultiPlayerGameMode.sameDestroyTarget: a new block or a different tool starts over. the server checks
        // the finished break against the tool held at the end, so progress made with another tool must not carry over
        if (_target != pos || _targetItem != held.ItemId)
        {
            if (_target is { } old)
                _bot.Send(PlayPackets.PlayerAction(PlayPackets.ActionAbortDestroy, old.X, old.Y, old.Z, _face, 0));
            _bot.Inventory.FlushSelected();
            _target = pos;
            _targetItem = held.ItemId;
            _progress = 0f;
            _face = face;
            int startSeq = _bot.NextSequence();
            _bot.Send(PlayPackets.PlayerAction(PlayPackets.ActionStartDestroy, pos.X, pos.Y, pos.Z, face, startSeq));
            _bot.Send(PlayPackets.Punch());
            if (perTick >= 1f)
            {
                Predict(pos, startSeq);
                _target = null;
                return true;
            }
            return false;
        }

        _progress += perTick;
        _lastPerTick = perTick;
        _bot.Send(PlayPackets.Punch());
        if (_progress >= 1f)
        {
            int seq = _bot.NextSequence();
            _bot.Send(PlayPackets.PlayerAction(PlayPackets.ActionStopDestroy, pos.X, pos.Y, pos.Z, face, seq));
            Predict(pos, seq);
            _target = null;
            _progress = 0f;
            _destroyDelay = Constants.DestroyDelayTicks;
            return true;
        }
        if (face != _face)
        {
            _face = face;
            _bot.Send(PlayPackets.PlayerAction(1, pos.X, pos.Y, pos.Z, face, 0));   // CHANGE_DESTROY_DIRECTION
        }
        return false;
    }

    private MiningSpeed.Conditions Conditions() => new(
        _bot.Body.OnGround, _bot.Body.EyeInWater,
        _bot.Status.EffectAmplifier("haste"), _bot.Status.EffectAmplifier("mining_fatigue"));

    private static bool IsGone(int state)
    {
        var reg = BlockRegistry.Instance;
        return reg.IsAir(state) || (reg.Fluid(state) != FluidKind.None && reg.Shape(state).Length == 0 && GameData.BlockName(state) is "water" or "lava");
    }

    /// <summary>the client predicts the break; the server's word at the ack confirms or restores it (Placer.Predicted).</summary>
    private void Predict(BlockPos p, int seq)
    {
        int old = _bot.Level.GetState(p.X, p.Y, p.Z);
        var reg = BlockRegistry.Instance;
        // a waterlogged block leaves water behind
        int water = GameData.Block("water")!.DefaultState;
        int now = reg.Fluid(old) == FluidKind.Water ? water : 0;
        _bot.Placer.Predicted(p, seq, old);
        _bot.SetBlockLocal(p.X, p.Y, p.Z, now);
    }

    /// <summary>tells the server the break in progress is given up (ABORT_DESTROY_BLOCK) and forgets it.</summary>
    private void Abort()
    {
        if (_target is not { } t) return;
        _bot.Send(PlayPackets.PlayerAction(PlayPackets.ActionAbortDestroy, t.X, t.Y, t.Z, _face, 0));
        _target = null;
        _progress = 0f;
    }

    /// <summary>end of tick: abort a break the caller no longer asks for.</summary>
    public void EndTick()
    {
        if (!_calledThisTick) Abort();
        if (!_calledThisTick && _destroyDelay > 0) _destroyDelay--;
        _calledThisTick = false;
    }

    public void Reset()
    {
        _target = null;
        _progress = 0;
        _destroyDelay = 0;
    }
}
