using Tobenate.Config;
using Tobenate.Physics;
using Tobenate.Util;

namespace Tobenate.Behaviors;

/// <summary>
/// turns the player's head towards a target like a mouse would: eased, speed limited, and quantised to the
/// same angular step the real client produces for the configured mouse sensitivity.
/// </summary>
public sealed class LookController
{
    private readonly PlayerBody _body;
    private readonly LookConfig _cfg;
    private readonly double _stepDegrees;

    private float _targetYaw, _targetPitch;
    private bool _hasTarget;

    public LookController(PlayerBody body, LookConfig cfg)
    {
        _body = body;
        _cfg = cfg;
        // MouseHandler.turnPlayer: d = sens*0.6+0.2; e = d^3*8; rotation changes in steps of e*0.15 degrees
        double d = cfg.MouseSensitivity * 0.6 + 0.2;
        _stepDegrees = d * d * d * 8.0 * 0.15;
    }

    public bool HasTarget => _hasTarget;

    /// <summary>how far the head still has to turn, in degrees.</summary>
    public float RemainingDegrees =>
        !_hasTarget ? 0 : MathF.Max(MathF.Abs(Mth.WrapDegrees(_targetYaw - _body.YRot)), MathF.Abs(_targetPitch - _body.XRot));

    public void LookAtPoint(Vec3 target)
    {
        var eye = _body.EyePosition;
        double dx = target.X - eye.X, dy = target.Y - eye.Y, dz = target.Z - eye.Z;
        _targetYaw = Mth.YawTo(dx, dz);
        _targetPitch = Mth.Clamp(Mth.PitchTo(dx, dy, dz), -90f, 90f);
        _hasTarget = true;
    }

    public void LookAtAngles(float yaw, float pitch)
    {
        _targetYaw = yaw;
        _targetPitch = Mth.Clamp(pitch, -90f, 90f);
        _hasTarget = true;
    }

    public void Clear() => _hasTarget = false;

    public void Tick()
    {
        if (!_hasTarget) return;

        float dYaw = Mth.WrapDegrees(_targetYaw - _body.YRot);
        float dPitch = _targetPitch - _body.XRot;

        float stepYaw = Ease(dYaw);
        float stepPitch = Ease(dPitch);

        stepYaw = Quantise(stepYaw);
        stepPitch = Quantise(stepPitch);

        _body.YRot += stepYaw;
        _body.XRot = Mth.Clamp(_body.XRot + stepPitch, -90f, 90f);
    }

    private float Ease(float diff)
    {
        float step = diff * (float)_cfg.Smoothing;
        // do not creep asymptotically: finish small turns outright
        if (MathF.Abs(diff) < 1.0f) step = diff;
        float max = (float)_cfg.MaxDegreesPerTick;
        return Mth.Clamp(step, -max, max);
    }

    private float Quantise(float degrees)
    {
        if (_stepDegrees <= 0) return degrees;
        return (float)(Math.Round(degrees / _stepDegrees) * _stepDegrees);
    }
}
