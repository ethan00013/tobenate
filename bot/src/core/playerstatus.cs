namespace Tobenate.Core;

/// <summary>the bot's own vitals and world clock, as the server reports them.</summary>
public sealed class PlayerStatus
{
    public float Health { get; set; } = 20f;
    public int Food { get; set; } = 20;
    public float Saturation { get; set; } = 5f;
    /// <summary>air supply in ticks (Entity.DATA_AIR_SUPPLY_ID); 300 = full, drowning below 0.</summary>
    public int Air { get; set; } = 300;
    public bool Dead { get; set; }
    public int GameMode { get; set; }
    public int DeathCount { get; set; }

    /// <summary>active effects: name -> (amplifier, remaining ticks at the time it was sent (-1 = infinite), the tick it was sent).</summary>
    public Dictionary<string, (int Amplifier, int Duration, long Since)> Effects { get; } = new();

    /// <summary>ticks left of an effect now (counted down from when the server sent it); -1 = infinite.</summary>
    public static int TicksLeft((int Amplifier, int Duration, long Since) e, long now) =>
        e.Duration < 0 ? -1 : (int)Math.Max(0, e.Duration - (now - e.Since));

    public long GameTime { get; set; }
    /// <summary>overworld day clock ticks (0 sunrise, 6000 noon, 12000 sunset, 18000 midnight).</summary>
    public long DayTicks { get; set; }
    /// <summary>
    /// the overworld clock's rate (ClockNetworkState.rate: 1 normally, 0 when doDaylightCycle is off). the server
    /// only sends the clock when it changes; the client moves it on itself every tick.
    /// </summary>
    public float DayRate { get; set; } = 1f;
    private double _dayFraction;

    /// <summary>one game tick passed: advance the clocks like the client does between server updates.</summary>
    public void AdvanceClocks()
    {
        GameTime++;
        _dayFraction += DayRate;
        long whole = (long)Math.Floor(_dayFraction);
        DayTicks += whole;
        _dayFraction -= whole;
    }

    public void SetDayClock(long total, float partial, float rate)
    {
        DayTicks = total;
        _dayFraction = partial;
        DayRate = rate;
    }
    public long DayTime => ((DayTicks % 24000) + 24000) % 24000;
    /// <summary>hostile mobs spawn on the surface between dusk and dawn (sky light gets low).</summary>
    public bool IsNight => DayTime is >= 12900 and < 23100;
    public bool NightSoon => DayTime is >= 11500 and < 23100;

    public long LastDamagedTick { get; set; } = -1000;
    public int LastDamageSourceEntity { get; set; } = -1;
    public string LastDamageType { get; set; } = "";
    public float LastHealth { get; set; } = 20f;

    public bool HasEffect(string name) => Effects.ContainsKey(name);
    public int EffectAmplifier(string name) => Effects.TryGetValue(name, out var e) ? e.Amplifier : -1;
}
