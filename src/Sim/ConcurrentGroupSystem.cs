using EconomySim.Core;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Runs N inner systems in parallel as a single Simulation step. Use when the systems write
/// disjoint state (or shared state behind appropriate locks — Inventory + Clan aggregate ops
/// are already lock-protected, so concurrent inventory writers can be grouped).
///
/// Simulation special-cases this kind of system: instead of just calling Advance on the
/// group, it fans out into the inner systems on a thread-pool and times each one separately
/// in SystemTimingsMs, so the Sim tab still shows per-system cost.
/// </summary>
public sealed class ConcurrentGroupSystem : ISimulationSystem
{
    public ISimulationSystem[] InnerSystems { get; }
    public bool RunDuringWarmup => InnerSystems.Any(s => s.RunDuringWarmup);

    public ConcurrentGroupSystem(params ISimulationSystem[] systems)
    {
        InnerSystems = systems;
    }

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        // Fallback for callers that don't know about the group (shouldn't happen in our
        // pipeline since Simulation special-cases it, but keeps the contract honest).
        System.Threading.Tasks.Parallel.ForEach(InnerSystems, sys =>
        {
            if (sys.RunDuringWarmup || world is null) sys.Advance(from, to, world!);
        });
    }
}
