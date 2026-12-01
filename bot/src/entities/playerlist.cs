namespace Tobenate.Entities;

public sealed record PlayerInfo(Guid Uuid, string Name)
{
    public int GameMode { get; set; }
    public int Latency { get; set; }
}

/// <summary>the tab list: which players exist on the server and what they are called.</summary>
public sealed class PlayerList
{
    private readonly Dictionary<Guid, PlayerInfo> _players = new();

    public event Action<PlayerInfo>? PlayerAdded;
    public event Action<PlayerInfo>? PlayerRemoved;

    public IEnumerable<PlayerInfo> All => _players.Values;

    public PlayerInfo? Get(Guid id) => _players.TryGetValue(id, out var p) ? p : null;
    public PlayerInfo? GetByName(string name) =>
        _players.Values.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public void Add(PlayerInfo p)
    {
        bool isNew = !_players.ContainsKey(p.Uuid);
        _players[p.Uuid] = p;
        if (isNew) PlayerAdded?.Invoke(p);
    }

    public void Remove(Guid id)
    {
        if (_players.Remove(id, out var p)) PlayerRemoved?.Invoke(p);
    }

    public void Clear() => _players.Clear();
}
