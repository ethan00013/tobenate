using Tobenate.Entities;

namespace Tobenate.Ai;

/// <summary>what the fights read off an entity in one place (the same test was written out in a dozen files).</summary>
public static class EntityLife
{
    /// <summary>dead as far as we can tell: its health is known (not -1) and at zero.</summary>
    public static bool IsDead(this TrackedEntity e) => e.Health is >= 0 and <= 0.01f;
}
