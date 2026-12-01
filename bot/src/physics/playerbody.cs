using Tobenate.Util;

namespace Tobenate.Physics;

/// <summary>the bot's own player entity state (position, motion, rotation and movement flags).</summary>
public sealed class PlayerBody
{
    public const double StandingWidth = 0.6;
    public const double StandingHeight = 1.8;
    public const double CrouchingHeight = 1.5;
    public const double StandingEyeHeight = 1.62;
    public const double CrouchingEyeHeight = 1.27;
    public const float StepHeight = 0.6f;

    public Vec3 Pos { get; set; }
    public Vec3 Velocity { get; set; }
    public float YRot { get; set; }
    public float XRot { get; set; }

    public bool OnGround { get; set; }
    public bool HorizontalCollision { get; set; }
    public bool MinorHorizontalCollision { get; set; }
    public bool VerticalCollision { get; set; }
    public double FallDistance { get; set; }

    public bool Sprinting { get; set; }
    public bool Crouching { get; set; }
    public bool Swimming { get; set; }
    public bool Jumping { get; set; }

    public bool InWater { get; set; }
    public bool InLava { get; set; }
    public bool EyeInWater { get; set; }
    public double WaterHeight { get; set; }
    public double LavaHeight { get; set; }

    public int NoJumpDelay { get; set; }

    /// <summary>block the player is standing on (Entity.mainSupportingBlockPos), if any.</summary>
    public (int X, int Y, int Z)? SupportPos { get; set; }
    public bool OnGroundNoBlocks { get; set; }

    /// <summary>left/forward movement impulses applied this tick (LivingEntity.xxa / zza).</summary>
    public float Xxa { get; set; }
    public float Zza { get; set; }

    public double Height => Crouching ? CrouchingHeight : Swimming ? StandingWidth : StandingHeight;
    public double EyeHeight => Crouching ? CrouchingEyeHeight : Swimming ? 0.4 : StandingEyeHeight;
    public Aabb BoundingBox => Aabb.OfSize(Pos, StandingWidth, Height);
    public Vec3 EyePosition => Pos.Add(0, EyeHeight, 0);

    public (int X, int Y, int Z) BlockPos => (Mth.Floor(Pos.X), Mth.Floor(Pos.Y), Mth.Floor(Pos.Z));

    /// <summary>a copy to run the physics forward on (what would a jump now do?) without touching the real body.</summary>
    public PlayerBody Clone() => (PlayerBody)MemberwiseClone();
}
