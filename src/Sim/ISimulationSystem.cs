using EconomySim.Core;
using EconomySim.World;

namespace EconomySim.Sim;

public interface ISimulationSystem
{
    void Advance(InGameDate from, InGameDate to, GameWorld world);

    /// <summary>If false, this system is skipped during Simulation.Warmup. Use for systems whose
    /// behavior would only make sense once the player is present (e.g. starvation should not
    /// kill NPCs in the years before the player joins).</summary>
    bool RunDuringWarmup => true;
}
