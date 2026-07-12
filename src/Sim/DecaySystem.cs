using EconomySim.Core;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Perishables decay over time. Food survives 90%/yr (10% decay), cloth survives 98%/yr (2%
/// decay). Applies to both family inventories AND items escrowed in market listings (food
/// sitting on the market also rots, putting natural pressure on sellers to pull stale listings).
///
/// Fires ONCE PER YEAR instead of compounding monthly — both because monthly compounding over
/// a 5k-listing market was burning ~20s/1000y, and because the step-vs-smooth distinction is
/// invisible at the gameplay level (a 10% annual food loss applied as one chunk vs 0.87% monthly
/// chunks has roughly the same effect on starvation/economy dynamics).
/// </summary>
public sealed class DecaySystem : ISimulationSystem, ITimedSystem
{
    public string PerfPrefix => "decay";
    public Dictionary<string, double> PhaseTimingsMs { get; } = new();

    // Annual surviving fraction (1 - decay_rate).
    private const double FoodAnnualKeep = 0.90;
    private const double ClothAnnualKeep = 0.98;
    private const double CommonHerbAnnualKeep = 0.90;   // herbs are plants — same as food.

    private int _lastTickedYear = int.MinValue;

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        if (to.Year <= _lastTickedYear) return;
        if (_lastTickedYear == int.MinValue) { _lastTickedYear = to.Year; return; }
        int yearsElapsed = to.Year - _lastTickedYear;
        _lastTickedYear = to.Year;
        using var _perf = PhaseTimingsMs.Measure("Inventory decay", world.PerfEnabled);

        // For multi-year batches, compound the per-year factor.
        double foodKeep = Math.Pow(FoodAnnualKeep, yearsElapsed);
        double clothKeep = Math.Pow(ClothAnnualKeep, yearsElapsed);
        double cherbKeep = Math.Pow(CommonHerbAnnualKeep, yearsElapsed);

        DecayItem(world, world.Core.Food, foodKeep);
        DecayItem(world, world.Core.Cloth, clothKeep);
        DecayItem(world, world.Core.CommonHerb, cherbKeep);
    }

    private static void DecayItem(GameWorld world, int itemDefId, double keepFraction)
    {
        foreach (var clan in world.Clans.Values)
        {
            foreach (var inv in clan.InventoriesByTile.Values)
            {
                int current = inv.Of(itemDefId);
                if (current <= 0) continue;
                int after = (int)Math.Floor(current * keepFraction);
                int lost = current - after;
                if (lost > 0) inv.TryRemove(itemDefId, lost);
            }
        }

        foreach (var settlement in world.Settlements.Values)
        {
            // Per-item bucket lookup — no more scanning ALL listings (food, cloth, herbs, pills)
            // when we only care about one specific decay item.
            var listings = settlement.Market.ListingsFor(itemDefId);
            if (listings.Count == 0) continue;
            foreach (var l in listings)
            {
                int after = (int)Math.Floor(l.Qty * keepFraction);
                l.Qty = after;
            }
            settlement.Market.RemoveEmpty(itemDefId);
        }
    }
}
