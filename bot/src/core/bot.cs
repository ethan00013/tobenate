using System.Collections.Concurrent;
using Tobenate.Behaviors;
using Tobenate.Chat;
using Tobenate.Config;
using Tobenate.Interact;
using Tobenate.Inventory;
using Tobenate.Entities;
using Tobenate.Net;
using Tobenate.Net.Handlers;
using Tobenate.Net.Packets;
using Tobenate.Net.Protocol;
using Tobenate.Physics;
using Tobenate.Util;
using Tobenate.World;

namespace Tobenate.Core;

/// <summary>
/// the bot: owns the connection and every subsystem, and runs the 20 tps game loop.
/// packets are received on the network thread; login and configuration are handled right there, play packets
/// are queued and handled on the tick thread (like the real client's main thread).
/// </summary>
public sealed class Bot
{
    private readonly ConcurrentQueue<InboundPacket> _playQueue = new();
    private readonly ConcurrentQueue<string> _consoleQueue = new();
    private readonly List<IBehavior> _behaviors = new();
    private readonly LoginHandler _login;
    private readonly ConfigurationHandler _configuration;
    private readonly PlayHandler _play;
    private Connection? _conn;
    private string _disconnectReason = "";
    private int _ticksSinceSpawn;
    private int _respawnTimer = -1;

    public BotConfig Config { get; }
    /// <summary>what the website shows of this bot (kept by the manager across reconnects).</summary>
    public Web.BotView View { get; }
    public volatile ProtocolState State = ProtocolState.Handshaking;

    public Guid Uuid { get; set; }
    public int EntityId { get; set; } = -1;
    public bool Loaded { get; set; }
    public bool Spawned { get; set; }

    public Level Level { get; } = new();
    public PlayerList Players { get; } = new();
    public EntityTracker Entities { get; }
    public PlayerBody Body { get; } = new();
    public PlayerPhysics Physics { get; }
    public LookController Look { get; }
    public MovementSender Movement { get; }
    public ChatManager Chat { get; }
    public long TickCount { get; private set; }

    public PlayerStatus Status { get; } = new();
    /// <summary>the registries this bot's server sent during configuration (enchantment, damage type, clock ids).</summary>
    public Tobenate.Items.SyncedRegistries Registries { get; } = new();
    public SpawnProtection SpawnProtection { get; }

    /// <summary>may the bot break / place / right click this block? false inside spawn protection.</summary>
    public bool CanEdit(int x, int z) => !SpawnProtection.Protects(Level.DimensionName, x, z);
    public bool CanEdit(BlockPos p) => CanEdit(p.X, p.Z);
    public InventoryManager Inventory { get; }
    public BlockIndex Blocks { get; }
    public Digger Digger { get; }
    public Placer Placer { get; }
    public ItemUser Items { get; }
    public Hotbar Hotbar { get; }
    /// <summary>what it may build with, and what to fetch when a route needs blocks.</summary>
    public BuildBlocks Build { get; }
    public Pathing.Navigator Nav { get; }
    public Ai.Memory.WorldMemory Memory { get; }
    public Ai.Brain? Brain { get; }
    /// <summary>input chosen by the behaviours this tick (read by the physics step).</summary>
    public PlayerInput LastInput { get; private set; }
    private int _sequence;

    /// <summary>block change prediction sequence (BlockStatePredictionHandler).</summary>
    public int NextSequence() => ++_sequence;

    public event Action? Died;
    public event Action<string>? DimensionChanged;

    public void AddBehavior(IBehavior b) => _behaviors.Add(b);
    public T? GetBehavior<T>() where T : class, IBehavior => _behaviors.OfType<T>().FirstOrDefault();

    public bool IsRunning => State != ProtocolState.Disconnected;

    public Bot(BotConfig config, Web.BotView? view = null)
    {
        Config = config;
        View = view ?? new Web.BotView();
        SpawnProtection = new SpawnProtection(config.SpawnProtection);
        Entities = new EntityTracker(Players);
        Level.Border.Clock = () => TickCount;
        Physics = new PlayerPhysics(Level, Body);
        Look = new LookController(Body, config.Look);
        Movement = new MovementSender(Body, Send);
        Chat = new ChatManager(Send);
        Inventory = new InventoryManager(this);
        Blocks = new BlockIndex(Level);
        Digger = new Digger(this);
        Placer = new Placer(this);
        Items = new ItemUser(this);
        Hotbar = new Hotbar(this);
        Build = new BuildBlocks(this);
        Nav = new Pathing.Navigator(this, Hotbar);
        string memDir = Util.StatePaths.Memory;
        Memory = new Ai.Memory.WorldMemory(Path.Combine(memDir, $"{config.Host}_{config.Port}_{config.Username}.json".Replace(':', '_')));

        _login = new LoginHandler(this);
        _configuration = new ConfigurationHandler(this);
        _play = new PlayHandler(this);

        if (config.Behaviors.LookAtNearestPlayer && !config.Ai.Enabled) _behaviors.Add(new LookAtNearest());
        if (config.Behaviors.GreetPlayers) _behaviors.Add(new Greeter());
        if (config.Behaviors.ChatCommands) _behaviors.Add(new ChatCommands());
        if (config.Ai.Enabled)
        {
            Brain = new Ai.Brain(this);
            _behaviors.Add(Brain);
        }
    }

    // ------------------------------------------------------------------ lifecycle

    /// <summary>connects, logs in and runs until disconnected. returns the disconnect reason. <paramref name="ct"/> cancels the connecting.</summary>
    public async Task<string> RunAsync(CancellationToken ct = default)
    {
        Log.Info($"connecting to {Config.Host}:{Config.Port} as {Config.Username} (protocol {HandshakePackets.ProtocolVersion})");
        _conn = await Connection.ConnectAsync(Config.Host, Config.Port, ct);
        _conn.PacketReceived += OnPacket;
        _conn.Closed += reason =>
        {
            if (State != ProtocolState.Disconnected) { _disconnectReason = reason; State = ProtocolState.Disconnected; }
        };
        _conn.StartReading();

        Uuid = LoginPackets.OfflineUuid(Config.Username);
        _conn.Send(HandshakePackets.Intention(Config.Host, Config.Port, HandshakePackets.IntentLogin));
        State = ProtocolState.Login;
        _conn.Send(LoginPackets.Hello(Config.Username, Uuid));

        // the tick loop blocks its thread for the whole session: give it its own instead of holding a pool thread
        await Task.Factory.StartNew(() => new TickLoop(Tick, () => IsRunning).Run(), TaskCreationOptions.LongRunning);
        _conn.Close("shutdown");
        Memory.Tick(force: true);   // changes from the last few seconds are still unsaved
        return _disconnectReason;
    }

    public void Disconnect(string reason)
    {
        _disconnectReason = reason;
        State = ProtocolState.Disconnected;
        _conn?.Close(reason);
    }

    /// <summary>
    /// a line typed into the console (any thread). handled on the tick thread: "!command" runs a bot command,
    /// anything else is said in chat.
    /// </summary>
    public void QueueConsoleLine(string line)
    {
        if (!string.IsNullOrWhiteSpace(line)) _consoleQueue.Enqueue(line.Trim());
    }

    private void HandleConsoleLines()
    {
        while (_consoleQueue.TryDequeue(out var line))
        {
            try
            {
                if (line.StartsWith('!')) Chat.OnMessage(new ChatMessage(ChatCommands.ConsoleSender, line, IsSystem: false, IsConsole: true));
                else Chat.Say(line);
            }
            catch (Exception e) { Log.Error($"console command \"{line}\" failed: {e.Message}"); }
        }
    }

    public void Send(byte[] packet) => _conn?.Send(packet);
    public void SetCompression(int threshold) => _conn?.SetCompressionThreshold(threshold);

    // ------------------------------------------------------------------ packet routing

    private void OnPacket(InboundPacket p)
    {
        Tobenate.Items.SyncedRegistries.Current = Registries;
        try
        {
            switch (State)
            {
                case ProtocolState.Login: _login.Handle(p); break;
                case ProtocolState.Configuration: _configuration.Handle(p); break;
                case ProtocolState.Play:
                    // the server switches protocol state right after this packet: do it now, before the next one is read
                    if (p.Id == ClientboundPlay.StartConfiguration) State = ProtocolState.Configuration;
                    // a chunk is decoded here, off the tick thread (pure data: the tick thread only puts it in the level).
                    // a failure is left to the tick thread, which decodes it again and logs why
                    else if (p.Id == ClientboundPlay.LevelChunkWithLight)
                    {
                        try { p = p with { Parsed = PlayHandler.ParseChunk(p.Reader()) }; }
                        catch { /* see above */ }
                    }
                    _playQueue.Enqueue(p);
                    break;
            }
        }
        catch (Exception e)
        {
            Log.Error($"error handling packet 0x{p.Id:X2} in {State}: {e}");
        }
    }

    /// <summary>called by the configuration handler when the server finishes configuration.</summary>
    public void EnterPlay()
    {
        ResetWorldState();
        State = ProtocolState.Play;
    }

    public void ResetWorldState()
    {
        Level.Clear();
        Entities.Clear();
        Players.Clear();
        Chat.Reset();
        Movement.Reset();
        Nav.Stop();
        Inventory.Reset();
        Digger.Reset();
        Placer.Reset();
        Items.Reset();
        Status.Effects.Clear();   // a new world: the server sends the effects again
        Status.Dead = false;
        Loaded = false;
        Spawned = false;
        _ticksSinceSpawn = 0;
        _respawnTimer = -1;
    }

    // ------------------------------------------------------------------ game tick

    private void Tick()
    {
        Tobenate.Items.SyncedRegistries.Current = Registries;
        TickCount++;
        try
        {
            while (_playQueue.TryDequeue(out var p))
            {
                try { _play.Handle(p); }
                catch (Exception e) { Log.ErrorThrottled("packet" + p.Id, $"error handling play packet 0x{p.Id:X2}: {e}"); }
            }

            if (State != ProtocolState.Play || !Spawned) return;

            HandleConsoleLines();
            Status.AdvanceClocks();
            _ticksSinceSpawn++;
            CheckLoaded();

            if (Loaded && _respawnTimer < 0)
            {
                var input = PlayerInput.None;
                foreach (var b in _behaviors)
                {
                    try { b.Tick(this, ref input); }
                    catch (Exception e) { Log.ErrorThrottled("behaviour " + b.Name, $"behaviour {b.Name} failed: {e}"); }
                }
                LastInput = input;
                // one step throwing must not skip the rest of the tick: the respawn and the tick end below are what
                // keep the server talking to us
                try
                {
                    Look.Tick();
                    Physics.SetEffects(Status);
                    Physics.Tick(input);
                    Movement.SendChanges(EntityId, input);
                }
                catch (Exception e) { Log.ErrorThrottled("movement", "movement tick failed: " + e); }
                try
                {
                    Inventory.Tick();
                    Digger.EndTick();
                    Placer.Tick();
                    Items.Tick();
                    Chat.Tick();
                    Memory.Tick();
                }
                catch (Exception e) { Log.ErrorThrottled("subsystems", "tick step failed: " + e); }
            }

            if (Config.Debug && TickCount % 100 == 0)
            {
                var near = Entities.NearestPlayer(Body.Pos, 64);
                Log.Debug($"pos {Body.Pos} vel {Body.Velocity} yaw {Body.YRot:F1} pitch {Body.XRot:F1} ground {Body.OnGround} " +
                          $"nearest {(near == null ? "none" : Entities.NameOf(near) + " at " + near.Position)}");
            }

            if (_respawnTimer > 0 && --_respawnTimer == 0)
            {
                Send(PlayPackets.ClientCommand(0));   // PERFORM_RESPAWN
                _respawnTimer = -1;
            }

            Send(PlayPackets.ClientTickEnd());
        }
        catch (Exception e)
        {
            Log.ErrorThrottled("tick", "tick failed: " + e);
        }
    }

    /// <summary>like the client's level load tracker: tell the server we are ready once the ground under us exists.</summary>
    private void CheckLoaded()
    {
        if (Loaded) return;
        var p = Body.BlockPos;
        if (_ticksSinceSpawn >= 5 && Level.HasChunk(p.X, p.Z))
        {
            Loaded = true;
            Send(PlayPackets.PlayerLoaded());
            Log.Info($"loaded into the world at {Body.Pos} ({Level.LoadedChunkCount} chunks)");
        }
    }

    public void ScheduleRespawn(int ticks = Constants.RespawnDelayTicks) => _respawnTimer = ticks;

    /// <summary>sets a block in our copy of the world and keeps the block index in step.</summary>
    public void SetBlockLocal(int x, int y, int z, int state)
    {
        int old = Level.GetState(x, y, z);
        if (old == state) return;
        Level.SetState(x, y, z, state);
        Blocks.OnBlockChanged(x, y, z, old, state);
        Manage.Atlas.NoteBlock(this, x, z);
        // a chest, bed or furnace appearing (not a chunk arriving): someone built it. the war's base finder wants to know
        if (Manage.Coordinator.IsBaseState(state) && Data.GameData.BlockOfState(old).Id != Data.GameData.BlockOfState(state).Id)
            Manage.Coordinator.NoteBlockAppeared(Manage.Coordinator.ServerOf(this), Level.DimensionName, new BlockPos(x, y, z), Data.GameData.BlockName(state));
    }

    public void OnDeath()
    {
        Digger.Reset();
        Placer.Reset();
        Items.Reset();
        Inventory.Cancel();
        Died?.Invoke();
    }

    public void OnDimensionChanged(string dim)
    {
        Memory.Dimension = Ai.Memory.WorldMemory.ShortDim(dim);
        Nav.Stop();
        Placer.Reset();   // unconfirmed blocks of the old dimension must not be put back at the same spots in this one
        DimensionChanged?.Invoke(dim);
    }
}
