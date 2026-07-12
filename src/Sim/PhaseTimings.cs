using System.Diagnostics;

namespace EconomySim.Sim;

/// <summary>
/// Self-registration hook for per-system performance instrumentation. A system that implements this
/// exposes its sub-phase timings under a short namespace; <see cref="Simulation.CollectSubPhaseTimings"/>
/// harvests every implementer (including those nested in a <see cref="ConcurrentGroupSystem"/>) with
/// NO reflection and NO hardcoded type-switch — add a system, it shows up automatically.
/// </summary>
public interface ITimedSystem
{
    /// <summary>Short namespace for this system's phase keys, e.g. "familyAi". Collected as "{PerfPrefix}/{phase}".</summary>
    string PerfPrefix { get; }

    /// <summary>Accumulated wall-ms per sub-phase. Keys are BARE phase names ("Forage"); the prefix is
    /// applied at collection time. Same dictionary the systems already populate.</summary>
    Dictionary<string, double> PhaseTimingsMs { get; }
}

/// <summary>
/// Low-overhead, toggle-aware sub-phase timer. Wrap a coarse region (a phase, never a per-iteration
/// loop body) in <c>using (dict.Measure("phase", world.PerfEnabled)) { ... }</c>. When the toggle is
/// off the returned scope is <c>default</c> — its owner is null, so neither the start timestamp nor
/// the accumulate runs: genuinely zero cost beyond one predicted branch.
/// </summary>
public static class PhaseTimingExt
{
    public static PhaseScope Measure(this Dictionary<string, double> timings, string phase, bool enabled)
        => enabled ? new PhaseScope(timings, phase) : default;
}

/// <summary>Disposable timer scope. Uses <see cref="Stopwatch.GetTimestamp"/> ticks and converts to
/// ms once, on dispose. A <c>default</c> scope (owner null) is a no-op — used for the disabled path.</summary>
public readonly struct PhaseScope : IDisposable
{
    private readonly Dictionary<string, double>? _owner;
    private readonly string _phase;
    private readonly long _startTicks;

    internal PhaseScope(Dictionary<string, double> owner, string phase)
    {
        _owner = owner;
        _phase = phase;
        _startTicks = Stopwatch.GetTimestamp();
    }

    public void Dispose()
    {
        if (_owner is null) return;
        double ms = (Stopwatch.GetTimestamp() - _startTicks) * 1000.0 / Stopwatch.Frequency;
        // Single-threaded by contract: scopes wrap a phase on one thread; systems running inside a
        // ConcurrentGroup each own a SEPARATE dictionary, so there is no cross-thread write here.
        _owner[_phase] = _owner.GetValueOrDefault(_phase) + ms;
    }
}
