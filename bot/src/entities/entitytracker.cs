using Tobenate.Util;

namespace Tobenate.Entities;

/// <summary>tracks entities in range and answers spatial questions about them.</summary>
public sealed class EntityTracker
{
    private readonly Dictionary<int, TrackedEntity> _entities = new();
    private readonly PlayerList _playerList;

    /// <summary>registry id of minecraft:player in the entity type registry (from the game data; 159 in 26.3).</summary>
    private static readonly int PlayerTypeId = Data.GameData.EntityType("player")?.Id ?? 159;

    public int SelfId { get; set; } = -1;

    public EntityTracker(PlayerList playerList) => _playerList = playerList;

    public IEnumerable<TrackedEntity> All => _entities.Values;
    public TrackedEntity? Get(int id) => _entities.TryGetValue(id, out var e) ? e : null;
    public void Clear()
    {
        _entities.Clear();
        Locators.Clear();   // a new level: the server sends the waypoints again
    }

    /// <summary>every player the locator bar currently shows, by uuid (see <see cref="Locator"/>).</summary>
    public Dictionary<Guid, Locator> Locators { get; } = new();
    public int Count => _entities.Count;

    public void Add(TrackedEntity e)
    {
        // a real player is either the player entity type or matches someone in the tab list
        e.IsPlayer = e.TypeId == PlayerTypeId || e.TypeName == "player" || _playerList.Get(e.Uuid) != null;
        _entities[e.Id] = e;
    }

    /// <summary>where each player was when they left tracking range (by uuid): the only clue to where a far player went.</summary>
    public Dictionary<Guid, Vec3> LastSeen { get; } = new();

    /// <summary>how each player was moving (blocks a tick) when they left tracking range: tells a hunter which way they went.</summary>
    public Dictionary<Guid, Vec3> LastMotion { get; } = new();

    /// <summary>gear score of each player the last time we saw what they wear (see <see cref="GearScore"/>); survives them leaving range.</summary>
    public Dictionary<Guid, double> GearSeen { get; } = new();
    private readonly Dictionary<Guid, long> _gearSeenAt = new();

    public void NoteGear(Guid uuid, double score, long tick)
    {
        GearSeen[uuid] = score;
        _gearSeenAt[uuid] = tick;
    }

    /// <summary>
    /// best guess of a player's gear score now: what we last saw, but never trusted below "a bit armed" once it is
    /// old, because players pick kit back up after dying. null when we never saw them.
    /// </summary>
    public double? GearEstimate(Guid uuid, long now)
    {
        if (!GearSeen.TryGetValue(uuid, out double g)) return null;
        long age = now - _gearSeenAt.GetValueOrDefault(uuid, now);
        return age > 20 * 60 * 3 ? Math.Max(g, 8) : g;
    }

    public void Remove(int id)
    {
        if (_entities.Remove(id, out var e) && e.IsPlayer)
        {
            LastSeen[e.Uuid] = e.Position;
            LastMotion[e.Uuid] = e.Motion;
        }
    }

    public string NameOf(TrackedEntity e) => e.IsPlayer ? _playerList.Get(e.Uuid)?.Name ?? e.Uuid.ToString()[..8] : e.TypeName;

    /// <summary>nearest other player within <paramref name="maxRange"/> blocks of <paramref name="from"/>.</summary>
    public TrackedEntity? NearestPlayer(Vec3 from, double maxRange) =>
        Nearest(from, maxRange, e => e.IsPlayer && e.Id != SelfId);

    public TrackedEntity? PlayerNamed(string name)
    {
        var info = _playerList.GetByName(name);
        return info == null ? null : _entities.Values.FirstOrDefault(e => e.Uuid == info.Uuid);
    }

    public TrackedEntity? Nearest(Vec3 from, double maxRange, Func<TrackedEntity, bool> pred)
    {
        TrackedEntity? best = null;
        double bestD = maxRange * maxRange;
        foreach (var e in _entities.Values)
        {
            if (e.Id == SelfId || !pred(e)) continue;
            double d = e.Position.DistanceToSqr(from);
            if (d <= bestD)
            {
                bestD = d;
                best = e;
            }
        }
        return best;
    }

    public IEnumerable<TrackedEntity> Within(Vec3 from, double range, Func<TrackedEntity, bool>? pred = null)
    {
        double r2 = range * range;
        foreach (var e in _entities.Values)
            if (e.Id != SelfId && e.Position.DistanceToSqr(from) <= r2 && (pred == null || pred(e))) yield return e;
    }
}
