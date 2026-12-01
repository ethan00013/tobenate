using Tobenate.Util;

namespace Tobenate.Pathing.Steering;

/// <summary>
/// what one tick of steering is asked for: head for <see cref="Target"/>, look at most <see cref="Fov"/> degrees
/// either side of it, and (when a path is being walked) stay near <see cref="Corridor"/>, the centres of the next
/// path cells. <see cref="Ignore"/> is an entity not to steer around (the one being chased).
/// </summary>
public readonly record struct SteerGoal(Vec3 Target, double Fov, IReadOnlyList<Vec3>? Corridor = null, int Ignore = -1, int MaxFall = 3);

/// <summary>
/// the heading picked. <see cref="Clear"/>: how far that way is walkable (blocks, up to the look ahead).
/// <see cref="StepUp"/>: a one block step up is right in front (hold jump). <see cref="Blocked"/>: no heading had
/// room to walk; the caller should fall back on its own plan.
/// </summary>
public readonly record struct SteerResult(float Yaw, double Clear, bool StepUp, bool Blocked);
