using EconomySim.Core;
using EconomySim.World;

namespace EconomySim.Sim;

public sealed class ResourceRegenSystem : ISimulationSystem
{
    private int _lastTickedMonthIndex = int.MinValue;

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        int month = MonthIndex(to);
        if (month == _lastTickedMonthIndex) return;
        if (_lastTickedMonthIndex == int.MinValue) { _lastTickedMonthIndex = month; return; }
        int monthsElapsed = month - _lastTickedMonthIndex;
        _lastTickedMonthIndex = month;

        foreach (var tile in world.Tiles.Values)
        {
            foreach (var node in tile.Nodes)
            {
                if (node.RegenPerMonth <= 0) continue;
                int regen = node.RegenPerMonth * monthsElapsed;
                node.Stock = Math.Min(node.StockCap, node.Stock + regen);
            }
        }

        foreach (var s in world.Settlements.Values)
        {
            int regen = s.ForageRegenPerMonth * monthsElapsed;
            s.ForagePool = Math.Min(s.ForageCapacity, s.ForagePool + regen);
            int herbRegen = s.HerbForageRegenPerMonth * monthsElapsed;
            s.HerbForagePool = Math.Min(s.HerbForageCapacity, s.HerbForagePool + herbRegen);
        }
    }

    private static int MonthIndex(InGameDate d) => d.Year * InGameDate.MonthsPerYear + (d.Month - 1);
}
