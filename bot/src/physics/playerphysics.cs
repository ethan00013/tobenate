using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Physics;

/// <summary>
/// client side player physics, ported from the decompiled 26.3 sources (Entity.move/collide,
/// LivingEntity.aiStep/travel*, Player.maybeBackOffFromEdge, LocalPlayer.aiStep). one call to
/// <see cref="Tick"/> is one 20 tps game tick.
/// </summary>
public sealed class PlayerPhysics
{
    private const double Gravity = 0.08;                       // Attributes.GRAVITY
    private const float JumpStrength = 0.42f;                  // Attributes.JUMP_STRENGTH
    private const double BaseMovementSpeed = 0.10000000149011612; // (double)0.1F
    private const double SprintModifier = 0.30000001192092896;    // (double)0.3F, ADD_MULTIPLIED_TOTAL
    private const float SneakingSpeed = 0.3f;                  // Attributes.SNEAKING_SPEED
    private const float FlyingSpeed = 0.02f;                   // LivingEntity.getFlyingSpeed (no passenger)
    private const double FluidJumpThreshold = 0.4;             // eye height >= 0.4
    private const double SpeedEffect = 0.20000000298023224;    // MobEffects.SPEED: (double)0.2F per level, ADD_MULTIPLIED_TOTAL
    private const double SlownessEffect = -0.15000000596046448; // MobEffects.SLOWNESS: (double)-0.15F per level, ADD_MULTIPLIED_TOTAL

    private readonly Level _level;
    private readonly BlockRegistry _blocks = BlockRegistry.Instance;
    private readonly List<Aabb> _scratch = new(64);
    // collision lists reused every tick (Collide runs a few times per tick, more in the navigator's jump simulations)
    private readonly List<Aabb> _moveColliders = new(64), _stepColliders = new(64);
    private readonly List<float> _stepHeights = new(16);
    private static readonly int[] OrderYZX = { 1, 2, 0 }, OrderYXZ = { 1, 0, 2 };

    public PlayerBody Body { get; }

    /// <summary>food level from the server; sprinting needs more than 6.</summary>
    public int FoodLevel { get; set; } = 20;

    /// <summary>amplifiers of the effects that change movement (-1 = none): speed, slowness, jump boost.</summary>
    public int SpeedAmplifier { get; set; } = -1;
    public int SlownessAmplifier { get; set; } = -1;
    public int JumpBoostAmplifier { get; set; } = -1;

    /// <summary>takes the movement effects from what the server says we have.</summary>
    public void SetEffects(Core.PlayerStatus status)
    {
        SpeedAmplifier = status.EffectAmplifier("speed");
        SlownessAmplifier = status.EffectAmplifier("slowness");
        JumpBoostAmplifier = status.EffectAmplifier("jump_boost");
    }

    /// <summary>a physics for a copy of the body with the same food and effects (the navigator's jump simulations).</summary>
    public PlayerPhysics For(PlayerBody body) => new(_level, body)
    {
        FoodLevel = FoodLevel, SpeedAmplifier = SpeedAmplifier, SlownessAmplifier = SlownessAmplifier, JumpBoostAmplifier = JumpBoostAmplifier
    };

    public PlayerPhysics(Level level, PlayerBody body)
    {
        _level = level;
        Body = body;
    }

    // ------------------------------------------------------------------ tick

    public void Tick(PlayerInput input)
    {
        var b = Body;

        // Entity.baseTick: fluid state
        UpdateFluidHeights();
        UpdateEyeInWater();
        UpdateSwimming();

        // LocalPlayer.aiStep
        b.Crouching = !b.Swimming && CanFit(PlayerBody.CrouchingHeight) && (input.Shift || !CanFit(PlayerBody.StandingHeight));

        bool hasForward = input.HasForwardImpulse;

        // the bot always sprints with the sprint key (never by double tapping forward)
        if (input.Sprint && CanStartSprinting(hasForward)) b.Sprinting = true;

        if (b.Sprinting)
        {
            if (b.Swimming)
            {
                if (!SprintingPossible(true) || !b.InWater || (!hasForward && !b.OnGround && !input.Shift)) b.Sprinting = false;
            }
            else if (!SprintingPossible(false) || !hasForward || (b.HorizontalCollision && !b.MinorHorizontalCollision))
            {
                b.Sprinting = false;
            }
        }

        if (b.InWater && input.Shift) b.Velocity = b.Velocity.Add(0, -0.04f, 0);   // goDownInWater

        // LivingEntity.aiStep
        if (b.NoJumpDelay > 0) b.NoJumpDelay--;

        var m = b.Velocity;
        double dx = m.X, dy = m.Y, dz = m.Z;
        if (m.HorizontalDistanceSqr < 9.0E-6) { dx = 0; dz = 0; }   // player threshold
        if (Math.Abs(m.Y) < 0.003) dy = 0;
        b.Velocity = new Vec3(dx, dy, dz);

        ApplyInput(input);
        HandleJump(input);

        var moveInput = new Vec3(b.Xxa, 0, b.Zza);
        Travel(moveInput);

        ApplyEffectsFromBlocks();
    }

    private void ApplyInput(PlayerInput input)
    {
        // LocalPlayer.applyInput + modifyInput
        float left = input.LeftImpulse, fwd = input.ForwardImpulse;
        if (left == 0f && fwd == 0f) { Body.Xxa = 0f; Body.Zza = 0f; }
        else
        {
            float x = left * 0.98f, y = fwd * 0.98f;
            if (Body.Crouching) { x *= SneakingSpeed; y *= SneakingSpeed; }
            // modifyInputSpeedForSquareMovement
            float len = MathF.Sqrt(x * x + y * y);
            if (len > 0f)
            {
                float dirX = x * (1.0f / len), dirY = y * (1.0f / len);
                float ax = MathF.Abs(dirX), ay = MathF.Abs(dirY);
                float tan = ay > ax ? ax / ay : ay / ax;
                float toSquare = MathF.Sqrt(1.0f + tan * tan);
                float newLen = MathF.Min(len * toSquare, 1.0f);
                x = dirX * newLen;
                y = dirY * newLen;
            }
            Body.Xxa = x;
            Body.Zza = y;
        }
        Body.Jumping = input.Jump;
    }

    private void HandleJump(PlayerInput input)
    {
        var b = Body;
        if (b.Jumping)   // && isAffectedByFluids
        {
            double fluidHeight = b.InLava ? b.LavaHeight : b.WaterHeight;
            bool inWaterAndHasFluidHeight = b.InWater && fluidHeight > 0.0;
            if (!inWaterAndHasFluidHeight || (b.OnGround && !(fluidHeight > FluidJumpThreshold)))
            {
                if (!b.InLava || (b.OnGround && IsInShallowFluid(b.LavaHeight)))
                {
                    if ((b.OnGround || (inWaterAndHasFluidHeight && fluidHeight <= FluidJumpThreshold)) && b.NoJumpDelay == 0)
                    {
                        JumpFromGround();
                        b.NoJumpDelay = 10;
                    }
                }
                else b.Velocity = b.Velocity.Add(0, 0.04f, 0);    // jumpInLiquid(lava)
            }
            else b.Velocity = b.Velocity.Add(0, 0.04f, 0);        // jumpInLiquid(water)
        }
        else b.NoJumpDelay = 0;
    }

    private void JumpFromGround()
    {
        var b = Body;
        // LivingEntity.getJumpPower: strength x block factor, plus the jump boost effect
        float jumpPower = JumpStrength * 1.0f * BlockJumpFactor() + (JumpBoostAmplifier >= 0 ? 0.1f * (JumpBoostAmplifier + 1.0f) : 0f);
        if (jumpPower <= 1.0E-5f) return;
        var v = b.Velocity;
        b.Velocity = new Vec3(v.X, Math.Max(jumpPower, v.Y), v.Z);
        if (b.Sprinting)
        {
            float angle = b.YRot * Mth.DegToRad;
            b.Velocity = b.Velocity.Add(-Mth.SinF(angle) * 0.2, 0, Mth.CosF(angle) * 0.2);
        }
    }

    // ------------------------------------------------------------------ travel

    private void Travel(Vec3 input)
    {
        var b = Body;
        if (b.Swimming)
        {
            // Player.travel: pull towards the look direction while swimming
            double lookY = -Mth.SinF(b.XRot * Mth.DegToRad);
            double mult = lookY < -0.2 ? 0.085 : 0.06;
            if (lookY <= 0.0 || b.Jumping || HasFluidAt(Mth.Floor(b.Pos.X), Mth.Floor(b.Pos.Y + 1.0 - 0.1), Mth.Floor(b.Pos.Z)))
            {
                var mv = b.Velocity;
                b.Velocity = mv.Add(0, (lookY - mv.Y) * mult, 0);
            }
        }

        if (b.InWater || b.InLava) TravelInFluid(input);
        else TravelInAir(input);
    }

    /// <summary>the movement_speed attribute: base, times each ADD_MULTIPLIED_TOTAL modifier (sprint, speed, slowness), never below 0.</summary>
    private float SpeedAttribute()
    {
        double v = BaseMovementSpeed;
        if (Body.Sprinting) v *= 1.0 + SprintModifier;
        if (SpeedAmplifier >= 0) v *= 1.0 + SpeedEffect * (SpeedAmplifier + 1);
        if (SlownessAmplifier >= 0) v *= 1.0 + SlownessEffect * (SlownessAmplifier + 1);
        return (float)Math.Max(0.0, v);
    }

    private void TravelInAir(Vec3 input)
    {
        var b = Body;
        var below = BlockBelowThatAffectsMovement();
        float blockFriction = b.OnGround ? _level.BlockAt(below.X, below.Y, below.Z).Friction : 1.0f;

        // handleRelativeFrictionAndCalculateMovement
        MoveRelative(FrictionInfluencedSpeed(blockFriction), input);
        b.Velocity = HandleOnClimbable(b.Velocity);
        Move(b.Velocity);
        var movement = b.Velocity;
        if ((b.HorizontalCollision || b.Jumping) && OnClimbable())
            movement = new Vec3(movement.X, 0.2, movement.Z);

        double movementY = movement.Y;
        if (_level.HasChunk(below.X, below.Z)) movementY -= Gravity;
        else if (b.Pos.Y > _level.MinY) movementY = -0.1;
        else movementY = 0.0;

        float airDrag = 0.91f;
        float friction = blockFriction * airDrag;
        b.Velocity = new Vec3(movement.X * friction, movementY * 0.98f, movement.Z * friction);
    }

    private void TravelInFluid(Vec3 input)
    {
        var b = Body;
        bool isFalling = b.Velocity.Y <= 0.0;
        double oldY = b.Pos.Y;
        if (b.InWater) TravelInWater(input, isFalling, oldY);
        else TravelInLava(input, isFalling, oldY);
    }

    private void TravelInWater(Vec3 input, bool isFalling, double oldY)
    {
        var b = Body;
        float slowDown = b.Sprinting ? 0.9f : 0.8f;
        MoveRelative(0.02f, input);
        Move(b.Velocity);
        var movement = b.Velocity;
        if (b.HorizontalCollision && OnClimbable()) movement = new Vec3(movement.X, 0.2, movement.Z);
        movement = movement.Multiply(slowDown, 0.8f, slowDown);
        b.Velocity = FluidFallingAdjustedMovement(isFalling, movement);
        JumpOutOfFluid(oldY);
    }

    private void TravelInLava(Vec3 input, bool isFalling, double oldY)
    {
        var b = Body;
        MoveRelative(0.02f, input);
        Move(b.Velocity);
        if (IsInShallowFluid(b.LavaHeight))
        {
            b.Velocity = b.Velocity.Multiply(0.5, 0.8f, 0.5);
            b.Velocity = FluidFallingAdjustedMovement(isFalling, b.Velocity);
        }
        else b.Velocity = b.Velocity.Scale(0.5);
        b.Velocity = b.Velocity.Add(0, -Gravity / 4.0, 0);
        JumpOutOfFluid(oldY);
    }

    private Vec3 FluidFallingAdjustedMovement(bool isFalling, Vec3 movement)
    {
        if (Body.Sprinting) return movement;
        double yd;
        if (isFalling && Math.Abs(movement.Y - 0.005) >= 0.003 && Math.Abs(movement.Y - Gravity / 16.0) < 0.003) yd = -0.003;
        else yd = movement.Y - Gravity / 16.0;
        return new Vec3(movement.X, yd, movement.Z);
    }

    private void JumpOutOfFluid(double oldY)
    {
        var b = Body;
        var mv = b.Velocity;
        if (b.HorizontalCollision && IsFree(mv.X, mv.Y + 0.6f - b.Pos.Y + oldY, mv.Z))
            b.Velocity = new Vec3(mv.X, 0.3f, mv.Z);
    }

    private static bool IsInShallowFluid(double fluidHeight) => fluidHeight <= FluidJumpThreshold;

    private float FrictionInfluencedSpeed(float blockFriction)
    {
        if (Body.OnGround)
        {
            float speed = SpeedAttribute();
            return blockFriction > 0.6 ? speed * (0.21600002f / (blockFriction * blockFriction * blockFriction)) : speed;
        }
        // Player.getFlyingSpeed: air acceleration is higher while sprinting
        return Body.Sprinting ? 0.025999999f : FlyingSpeed;
    }

    private void MoveRelative(float speed, Vec3 input)
    {
        double len = input.LengthSqr;
        if (len < 1.0E-7) return;
        var mv = (len > 1.0 ? input.Normalize() : input).Scale(speed);
        float sin = Mth.SinF(Body.YRot * Mth.DegToRad);
        float cos = Mth.CosF(Body.YRot * Mth.DegToRad);
        var delta = new Vec3(mv.X * cos - mv.Z * sin, mv.Y, mv.Z * cos + mv.X * sin);
        Body.Velocity += delta;
    }

    private Vec3 HandleOnClimbable(Vec3 delta)
    {
        if (!OnClimbable()) return delta;
        Body.FallDistance = 0;
        double xd = Mth.Clamp(delta.X, -0.15f, 0.15f);
        double zd = Mth.Clamp(delta.Z, -0.15f, 0.15f);
        double yd = Math.Max(delta.Y, -0.15f);
        if (yd < 0.0 && Body.Crouching && !IsScaffolding()) yd = 0.0;   // isSuppressingSlidingDownLadder
        return new Vec3(xd, yd, zd);
    }

    private bool OnClimbable()
    {
        var p = Body.BlockPos;
        return _blocks.IsClimbable(_level.GetState(p.X, p.Y, p.Z));
    }

    private bool IsScaffolding()
    {
        var p = Body.BlockPos;
        return _blocks.Block(_level.GetState(p.X, p.Y, p.Z)).Name == "scaffolding";
    }

    // ------------------------------------------------------------------ block helpers

    private (int X, int Y, int Z) BlockBelowThatAffectsMovement()
    {
        var b = Body;
        int y = Mth.Floor(b.Pos.Y - 0.500001f);
        if (b.SupportPos is { } sp) return (sp.X, y, sp.Z);
        return (Mth.Floor(b.Pos.X), y, Mth.Floor(b.Pos.Z));
    }

    private float BlockJumpFactor()
    {
        var p = Body.BlockPos;
        float here = _level.BlockAt(p.X, p.Y, p.Z).JumpFactor;
        var below = BlockBelowThatAffectsMovement();
        float under = _level.BlockAt(below.X, below.Y, below.Z).JumpFactor;
        return here == 1.0f ? under : here;
    }

    private float BlockSpeedFactor()
    {
        var p = Body.BlockPos;
        var info = _level.BlockAt(p.X, p.Y, p.Z);
        if (info.Name != "water" && info.Name != "bubble_column")
        {
            var below = BlockBelowThatAffectsMovement();
            return info.SpeedFactor == 1.0f ? _level.BlockAt(below.X, below.Y, below.Z).SpeedFactor : info.SpeedFactor;
        }
        return info.SpeedFactor;
    }

    private bool HasFluidAt(int x, int y, int z) => _blocks.Fluid(_level.GetState(x, y, z)) != FluidKind.None;

    // ------------------------------------------------------------------ fluids

    private void UpdateFluidHeights()
    {
        var b = Body;
        var box = b.BoundingBox.Deflate(0.001);
        int x0 = Mth.Floor(box.MinX), x1 = (int)Math.Ceiling(box.MaxX);
        int y0 = Mth.Floor(box.MinY), y1 = (int)Math.Ceiling(box.MaxY);
        int z0 = Mth.Floor(box.MinZ), z1 = (int)Math.Ceiling(box.MaxZ);
        double water = 0, lava = 0;
        for (int x = x0; x < x1; x++)
        for (int y = y0; y < y1; y++)
        for (int z = z0; z < z1; z++)
        {
            float h = _level.FluidHeight(x, y, z, out var kind);
            if (kind == FluidKind.None) continue;
            double top = y + h;
            if (top < box.MinY) continue;
            double depth = top - box.MinY;
            if (kind == FluidKind.Water) water = Math.Max(depth, water);
            else if (kind == FluidKind.Lava) lava = Math.Max(depth, lava);
        }
        b.WaterHeight = water;
        b.LavaHeight = lava;
        b.InWater = water > 0;
        b.InLava = lava > 0;
    }

    private void UpdateEyeInWater()
    {
        var b = Body;
        double eyeY = b.EyePosition.Y - 0.11111111f;
        int bx = Mth.Floor(b.Pos.X), by = Mth.Floor(eyeY), bz = Mth.Floor(b.Pos.Z);
        float h = _level.FluidHeight(bx, by, bz, out var kind);
        b.EyeInWater = kind == FluidKind.Water && by + h > eyeY;
    }

    private void UpdateSwimming()
    {
        var b = Body;
        if (b.Swimming) b.Swimming = b.Sprinting && b.InWater;
        else b.Swimming = b.Sprinting && b.EyeInWater && HasWaterAtBlock();
    }

    private bool HasWaterAtBlock()
    {
        var p = Body.BlockPos;
        return _blocks.Fluid(_level.GetState(p.X, p.Y, p.Z)) == FluidKind.Water;
    }

    private bool SprintingPossible(bool allowedInShallowWater) =>
        FoodLevel > 6 && (allowedInShallowWater || !(Body.InWater && !Body.EyeInWater));

    private bool CanStartSprinting(bool hasForward) =>
        !Body.Sprinting && hasForward && SprintingPossible(false) && (!Body.Crouching || Body.EyeInWater);

    // ------------------------------------------------------------------ cobweb & friends (entityInside effects)

    private void ApplyEffectsFromBlocks()
    {
        var b = Body;
        var box = b.BoundingBox.Deflate(1.0E-5);
        int x0 = Mth.Floor(box.MinX), x1 = Mth.Floor(box.MaxX);
        int y0 = Mth.Floor(box.MinY), y1 = Mth.Floor(box.MaxY);
        int z0 = Mth.Floor(box.MinZ), z1 = Mth.Floor(box.MaxZ);
        for (int x = x0; x <= x1; x++)
        for (int y = y0; y <= y1; y++)
        for (int z = z0; z <= z1; z++)
        {
            string name = _blocks.Block(_level.GetState(x, y, z)).Name;
            if (name == "cobweb") { _stuck = new Vec3(0.25, 0.05, 0.25); b.FallDistance = 0; }
            else if (name == "sweet_berry_bush") { _stuck = new Vec3(0.8f, 0.75, 0.8f); }
        }
    }

    private Vec3 _stuck = Vec3.Zero;   // Entity.stuckSpeedMultiplier, consumed by the next Move

    // ------------------------------------------------------------------ movement & collision (Entity.move)

    private void Move(Vec3 delta)
    {
        var b = Body;
        if (_stuck.LengthSqr > 1.0E-7)
        {
            delta = delta.Multiply(_stuck.X, _stuck.Y, _stuck.Z);
            _stuck = Vec3.Zero;
            b.Velocity = Vec3.Zero;
        }

        delta = MaybeBackOffFromEdge(delta);
        var movement = Collide(delta);
        double movementLength = movement.LengthSqr;
        if (movementLength > 1.0E-7 || delta.LengthSqr - movementLength < 1.0E-7)
            b.Pos += movement;

        bool xCol = !Mth.Equal(delta.X, movement.X);
        bool zCol = !Mth.Equal(delta.Z, movement.Z);
        b.HorizontalCollision = xCol || zCol;
        bool movedVertically = Math.Abs(delta.Y) > 0.0;
        // the local player is always authoritative for its own movement
        b.VerticalCollision = delta.Y != movement.Y;
        bool verticalCollisionBelow = b.VerticalCollision && delta.Y < 0.0;
        b.OnGround = verticalCollisionBelow;
        CheckSupportingBlock(b.OnGround, movement);

        b.MinorHorizontalCollision = b.HorizontalCollision && IsHorizontalCollisionMinor(movement);

        // checkFallDamage
        if (b.OnGround) b.FallDistance = 0;
        else if (movement.Y < 0) b.FallDistance -= movement.Y;

        // restituteMovementAfterCollisions (no bouncy blocks yet): collisions kill motion on that axis
        if ((movedVertically && b.VerticalCollision) || b.HorizontalCollision)
        {
            var v = b.Velocity;
            if (xCol) v = v with { X = 0 };
            if (zCol) v = v with { Z = 0 };
            if (b.VerticalCollision) v = v with { Y = 0 };
            b.Velocity = v;
        }

        float f = BlockSpeedFactor();
        b.Velocity = b.Velocity.Multiply(f, 1.0, f);
    }

    private bool IsHorizontalCollisionMinor(Vec3 movement)
    {
        var b = Body;
        float rad = b.YRot * Mth.DegToRad;
        double sin = Mth.SinF(rad), cos = Mth.CosF(rad);
        double gx = b.Xxa * cos - b.Zza * sin;
        double gz = b.Zza * cos + b.Xxa * sin;
        double aLen = gx * gx + gz * gz;
        double mLen = movement.X * movement.X + movement.Z * movement.Z;
        if (!(aLen < 1.0E-5f) && !(mLen < 1.0E-5f))
        {
            double dot = gx * movement.X + gz * movement.Z;
            double angle = Math.Acos(dot / Math.Sqrt(aLen * mLen));
            return angle < 0.13962634f;
        }
        return false;
    }

    private void CheckSupportingBlock(bool onGround, Vec3 movement)
    {
        var b = Body;
        if (onGround)
        {
            var box = b.BoundingBox;
            var test = new Aabb(box.MinX, box.MinY - 1.0E-6, box.MinZ, box.MaxX, box.MinY, box.MaxZ);
            var support = _level.FindSupportingBlock(test, b.Pos);
            if (support != null || b.OnGroundNoBlocks) b.SupportPos = support;
            else
            {
                var shifted = test.Move(-movement.X, 0, -movement.Z);
                support = _level.FindSupportingBlock(shifted, b.Pos);
                b.SupportPos = support;
            }
            b.OnGroundNoBlocks = support == null;
        }
        else
        {
            b.OnGroundNoBlocks = false;
            b.SupportPos = null;
        }
    }

    private Vec3 Collide(Vec3 movement)
    {
        var b = Body;
        var box = b.BoundingBox;
        Vec3 step = movement.LengthSqr == 0.0 ? movement : CollideWithShapes(movement, box, Colliders(box.ExpandTowards(movement.X, movement.Y, movement.Z), _moveColliders));
        bool xCol = movement.X != step.X, yCol = movement.Y != step.Y, zCol = movement.Z != step.Z;
        bool onGroundAfter = yCol && movement.Y < 0.0;
        float maxUp = PlayerBody.StepHeight;
        if (maxUp > 0.0f && (onGroundAfter || b.OnGround) && (xCol || zCol))
        {
            var grounded = onGroundAfter ? box.Move(0.0, step.Y, 0.0) : box;
            var stepArea = grounded.ExpandTowards(movement.X, maxUp, movement.Z);
            if (!onGroundAfter) stepArea = stepArea.ExpandTowards(0.0, -1.0E-5f, 0.0);
            var colliders = Colliders(stepArea, _stepColliders);
            float skip = (float)step.Y;
            CandidateStepUpHeights(grounded, colliders, maxUp, skip, _stepHeights);
            foreach (float candidate in _stepHeights)
            {
                var fromGround = CollideWithShapes(new Vec3(movement.X, candidate, movement.Z), grounded, colliders);
                if (fromGround.HorizontalDistanceSqr > step.HorizontalDistanceSqr)
                {
                    double distanceToGround = box.MinY - grounded.MinY;
                    return fromGround - new Vec3(0.0, distanceToGround, 0.0);
                }
            }
        }
        return step;
    }

    /// <summary>the distinct step heights (collider bottoms and tops within reach), lowest first, into <paramref name="output"/>.</summary>
    private static void CandidateStepUpHeights(Aabb box, List<Aabb> colliders, float maxStep, float skip, List<float> output)
    {
        output.Clear();
        foreach (var c in colliders)
        {
            AddStep(c.MinY);
            AddStep(c.MaxY);
        }
        output.Sort();

        void AddStep(double coord)
        {
            float rel = (float)(coord - box.MinY);
            if (rel < 0.0f || rel == skip || rel > maxStep) return;
            if (!output.Contains(rel)) output.Add(rel);
        }
    }

    private List<Aabb> Colliders(Aabb area, List<Aabb> list)
    {
        list.Clear();
        _level.GetBlockCollisions(area, list);
        return list;
    }

    private static Vec3 CollideWithShapes(Vec3 movement, Aabb box, List<Aabb> shapes)
    {
        if (shapes.Count == 0) return movement;
        Vec3 resolved = Vec3.Zero;
        int[] order = Math.Abs(movement.X) < Math.Abs(movement.Z) ? OrderYZX : OrderYXZ;
        foreach (int axis in order)
        {
            double axisMove = movement.Get(axis);
            if (axisMove == 0.0) continue;
            var moved = box.Move(resolved.X, resolved.Y, resolved.Z);
            double d = axisMove;
            foreach (var s in shapes)
            {
                if (Math.Abs(d) < 1.0E-7) { d = 0.0; break; }
                d = moved.Collide(axis, s, d);
            }
            resolved = resolved.With(axis, d);
        }
        return resolved;
    }

    // ------------------------------------------------------------------ sneak edge protection (Player.maybeBackOffFromEdge)

    private Vec3 MaybeBackOffFromEdge(Vec3 delta)
    {
        var b = Body;
        float maxDownStep = PlayerBody.StepHeight;
        if (!(delta.Y > 0.0) && b.Crouching && IsAboveGround(maxDownStep))
        {
            double dx = delta.X, dz = delta.Z;
            double stepX = Math.Sign(dx) * 0.05;
            double stepZ = Math.Sign(dz) * 0.05;
            while (dx != 0.0 && CanFallAtLeast(dx, 0.0, maxDownStep))
            {
                if (Math.Abs(dx) <= 0.05) { dx = 0.0; break; }
                dx -= stepX;
            }
            while (dz != 0.0 && CanFallAtLeast(0.0, dz, maxDownStep))
            {
                if (Math.Abs(dz) <= 0.05) { dz = 0.0; break; }
                dz -= stepZ;
            }
            while (dx != 0.0 && dz != 0.0 && CanFallAtLeast(dx, dz, maxDownStep))
            {
                if (Math.Abs(dx) <= 0.05) dx = 0.0; else dx -= stepX;
                if (Math.Abs(dz) <= 0.05) dz = 0.0; else dz -= stepZ;
            }
            return new Vec3(dx, delta.Y, dz);
        }
        return delta;
    }

    private bool IsAboveGround(float maxDownStep) =>
        Body.OnGround || (Body.FallDistance < maxDownStep && !CanFallAtLeast(0.0, 0.0, maxDownStep - Body.FallDistance));

    private bool CanFallAtLeast(double dx, double dz, double minHeight)
    {
        var box = Body.BoundingBox;
        var area = new Aabb(box.MinX + 1.0E-7 + dx, box.MinY - minHeight - 1.0E-7, box.MinZ + 1.0E-7 + dz,
            box.MaxX - 1.0E-7 + dx, box.MinY, box.MaxZ - 1.0E-7 + dz);
        return NoCollision(area);
    }

    // ------------------------------------------------------------------ collision queries

    public bool NoCollision(Aabb area)
    {
        _scratch.Clear();
        _level.GetBlockCollisions(area, _scratch);
        return _scratch.Count == 0;
    }

    private bool IsFree(double dx, double dy, double dz) => NoCollision(Body.BoundingBox.Move(dx, dy, dz));

    private bool CanFit(double height)
    {
        var b = Body;
        var box = Aabb.OfSize(b.Pos, PlayerBody.StandingWidth, height).Deflate(1.0E-7);
        return NoCollision(box);
    }
}
