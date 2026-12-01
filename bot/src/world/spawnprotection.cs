using Tobenate.Util;

namespace Tobenate.World;

/// <summary>
/// the server's spawn protection (DedicatedServer.isUnderSpawnProtection): inside a square of
/// <c>spawn-protection</c> blocks around the world spawn, in the spawn dimension, players who are not operators cannot
/// break blocks or right click blocks at all (no placing, no opening tables/furnaces, no buckets).
/// <para>
/// the server tells us the spawn point and our permission level, but not the radius: we assume the vanilla default
/// (config <c>spawnProtection</c>, 16) and widen it whenever the server refuses something with its
/// "build.spawn_protection" message.
/// </para>
/// </summary>
public sealed class SpawnProtection
{
    public string SpawnDimension { get; private set; } = "minecraft:overworld";
    public BlockPos? Spawn { get; private set; }
    /// <summary>assumed radius in blocks; 0 = no protection.</summary>
    public int Radius { get; private set; }
    /// <summary>our operator level (0 = normal player, 1-4 = op); -1 until the server says.</summary>
    public int PermissionLevel { get; set; } = -1;

    public SpawnProtection(int configuredRadius) => Radius = Math.Max(0, configuredRadius);

    public void SetSpawn(string dimension, BlockPos pos)
    {
        SpawnDimension = dimension;
        Spawn = pos;
    }

    /// <summary>operators are never stopped by spawn protection.</summary>
    public bool Applies => Radius > 0 && Spawn != null && PermissionLevel <= 0;

    /// <summary>is the block protected for us in <paramref name="dimension"/>?</summary>
    public bool Protects(string dimension, int x, int z)
    {
        if (!Applies || dimension != SpawnDimension) return false;
        var s = Spawn!.Value;
        return Math.Max(Math.Abs(x - s.X), Math.Abs(z - s.Z)) <= Radius;
    }

    /// <summary>blocks from the protected square's edge (negative inside it).</summary>
    public int DistanceOutside(int x, int z)
    {
        if (Spawn is not { } s) return int.MaxValue;
        return Math.Max(Math.Abs(x - s.X), Math.Abs(z - s.Z)) - Radius;
    }

    /// <summary>the server refused an action at <paramref name="pos"/> because of spawn protection.</summary>
    public void OnRefused(BlockPos pos)
    {
        if (Spawn is not { } s) return;
        int d = Math.Max(Math.Abs(pos.X - s.X), Math.Abs(pos.Z - s.Z));
        if (d > Radius)
        {
            Log.Info($"[spawn] the server protects {pos} ({d} blocks from spawn {s}): spawn protection radius is at least {d}");
            Radius = d;
        }
        if (PermissionLevel > 0) PermissionLevel = 0;   // evidently not an op after all
    }
}
