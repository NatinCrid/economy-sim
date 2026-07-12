using System.Text.Json.Serialization;

namespace EconomySim.Core;

public sealed class GameClock
{
    private const float SecondsPerDayAt1X = 0.1f;

    private float _accumulator;

    public InGameDate Now { get; set; }
    /// <summary>Real-to-game time multiplier. 1.0 = real-time, 8.0 = 8× faster. Float so the
    /// player can pick fractional speeds (1.5×) and high speeds (128×) for fast-forward.</summary>
    public float Speed { get; set; } = 1f;
    public bool Paused { get; set; }

    [JsonConstructor]
    public GameClock(InGameDate now)
    {
        Now = now;
    }

    // Convenience for code that uses positional `new GameClock(date)` calls.
    public static GameClock StartingAt(InGameDate start) => new(start);

    public void TogglePause() => Paused = !Paused;

    // Used by warmup to fast-forward the clock without consuming real time.
    public void ForceSetDate(InGameDate d) { Now = d; _accumulator = 0; }

    public void Tick(float deltaSeconds)
    {
        if (Paused) return;
        _accumulator += deltaSeconds * Speed;
        float perDay = SecondsPerDayAt1X;
        if (_accumulator < perDay) return;

        int days = (int)(_accumulator / perDay);
        _accumulator -= days * perDay;
        Now = Now.AddDays(days);
    }
}
