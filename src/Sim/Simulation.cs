using EconomySim.Core;
using EconomySim.World;

namespace EconomySim.Sim;

public sealed class Simulation
{
    private readonly List<ISimulationSystem> _systems = new();
    private InGameDate _lastDate;

    public GameWorld World { get; }
    public GameClock Clock { get; }

    /// <summary>Accumulated wall-clock time per system across all ticks since simulation start.
    /// Use to find hot systems before attempting optimization.</summary>
    public Dictionary<string, double> SystemTimingsMs { get; } = new();

    public Simulation(GameWorld world, GameClock clock)
    {
        World = world;
        Clock = clock;
        _lastDate = clock.Now;
    }

    /// <summary>Read-only view of the registered systems, in tick order. Lets perf/diagnostic code
    /// find a system (descending into <see cref="ConcurrentGroupSystem"/>) without reflecting on the
    /// private list.</summary>
    public IReadOnlyList<ISimulationSystem> Systems => _systems;

    public Simulation AddSystem(ISimulationSystem system)
    {
        _systems.Add(system);
        return this;
    }

    /// <summary>Harvests every <see cref="ITimedSystem"/>'s sub-phase timings into one dict, keyed
    /// "{PerfPrefix}/{phase}". Walks the system list directly (no reflection) and descends into
    /// <see cref="ConcurrentGroupSystem"/> inners — so grouped systems (Business, Cultivation) are
    /// included, which the old reflection harvest silently dropped.</summary>
    public Dictionary<string, double> CollectSubPhaseTimings()
    {
        var result = new Dictionary<string, double>();
        void Harvest(ISimulationSystem s)
        {
            if (s is ConcurrentGroupSystem g) { foreach (var inner in g.InnerSystems) Harvest(inner); return; }
            if (s is ITimedSystem t)
                foreach (var (k, v) in t.PhaseTimingsMs) result[$"{t.PerfPrefix}/{k}"] = v;
        }
        foreach (var s in _systems) Harvest(s);
        return result;
    }

    /// <summary>Finds the first registered system of type T, descending into ConcurrentGroup inners.
    /// Replaces the reflection-on-_systems pattern in the test/diagnostic code.</summary>
    public T? FindSystem<T>() where T : class, ISimulationSystem
    {
        T? Search(ISimulationSystem s)
        {
            if (s is T match) return match;
            if (s is ConcurrentGroupSystem g)
                foreach (var inner in g.InnerSystems)
                    if (Search(inner) is T found) return found;
            return null;
        }
        foreach (var s in _systems)
            if (Search(s) is T found) return found;
        return null;
    }

    public void Step(float deltaSeconds)
    {
        Clock.Tick(deltaSeconds);
        if (Clock.Now.TotalDays == _lastDate.TotalDays) return;

        foreach (var system in _systems)
        {
            system.Advance(_lastDate, Clock.Now, World);
        }
        _lastDate = Clock.Now;
    }

    /// <summary>
    /// Run the simulation forward by a given number of in-game days WITHOUT rendering, so the
    /// world is "lived in" by the time the player starts. Advances the clock and runs all systems.
    /// </summary>
    public void Warmup(int days, int batchDays = 30) => AdvanceBatched(days, batchDays, includeWarmupOnly: false);

    /// <summary>Advances the simulation N days WITHOUT rendering and runs ALL systems (including
    /// ones that opt out of warmup like HungerSystem). Used by headless tests and any other
    /// "fast-forward as if player were here" mode.</summary>
    public void AdvanceHeadless(int days, int batchDays = 30) => AdvanceBatched(days, batchDays, includeWarmupOnly: true);

    private void AdvanceBatched(int days, int batchDays, bool includeWarmupOnly)
    {
        if (days <= 0) return;
        int remaining = days;
        bool perf = World.PerfEnabled;   // gate instrumentation — off ⇒ zero Stopwatch overhead
        var sw = new System.Diagnostics.Stopwatch();
        while (remaining > 0)
        {
            int step = Math.Min(batchDays, remaining);
            var newDate = Clock.Now.AddDays(step);
            Clock.ForceSetDate(newDate);
            foreach (var system in _systems)
            {
                if (!includeWarmupOnly && !system.RunDuringWarmup) continue;

                // ConcurrentGroupSystem: fan out the inner systems on the thread pool. When perf is
                // on, time each inner separately (its own-thread CPU time — they overlap in real
                // time) plus the group's true wall (max of inners) so we can see the parallel benefit.
                if (system is ConcurrentGroupSystem group)
                {
                    var inner = group.InnerSystems;

                    if (!perf)
                    {
                        System.Threading.Tasks.Parallel.For(0, inner.Length, i =>
                        {
                            var s = inner[i];
                            if (!includeWarmupOnly && !s.RunDuringWarmup) return;
                            s.Advance(_lastDate, Clock.Now, World);
                        });
                    }
                    else
                    {
                        var subMs = new double[inner.Length];
                        var groupSw = System.Diagnostics.Stopwatch.StartNew();
                        System.Threading.Tasks.Parallel.For(0, inner.Length, i =>
                        {
                            var s = inner[i];
                            if (!includeWarmupOnly && !s.RunDuringWarmup) return;
                            var localSw = System.Diagnostics.Stopwatch.StartNew();
                            s.Advance(_lastDate, Clock.Now, World);
                            localSw.Stop();
                            subMs[i] = localSw.Elapsed.TotalMilliseconds;
                        });
                        groupSw.Stop();

                        // Per-inner CPU time (overlapping — NOT additive into a wall total).
                        for (int i = 0; i < inner.Length; i++)
                        {
                            string innerName = inner[i].GetType().Name;
                            SystemTimingsMs[innerName] = SystemTimingsMs.GetValueOrDefault(innerName) + subMs[i];
                        }
                        // This group's OWN wall (named per-group, not lumped) — the real cost you wait
                        // for. Distinct from the lumped "ConcurrentGroup" line the old code produced.
                        // ASCII "[parallel group] " prefix lets the report classify it as group-wall.
                        string groupName = "[parallel group] " + string.Join(" + ", inner.Select(s => s.GetType().Name));
                        SystemTimingsMs[groupName] = SystemTimingsMs.GetValueOrDefault(groupName) + groupSw.Elapsed.TotalMilliseconds;
                    }
                }
                else if (!perf)
                {
                    system.Advance(_lastDate, Clock.Now, World);
                }
                else
                {
                    sw.Restart();
                    system.Advance(_lastDate, Clock.Now, World);
                    sw.Stop();
                    string name = system.GetType().Name;
                    SystemTimingsMs[name] = SystemTimingsMs.GetValueOrDefault(name) + sw.Elapsed.TotalMilliseconds;
                }
            }
            _lastDate = Clock.Now;
            remaining -= step;
        }
    }
}
