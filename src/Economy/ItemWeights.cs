using EconomySim.Core;
using EconomySim.World;

namespace EconomySim.Economy;

/// <summary>
/// Per-item weight used by Caravan capacity accounting. Heavier goods (timber, ore, ingots)
/// consume more of a caravan's monthly capacity than light goods (food, cloth, herbs, pills).
/// Currency items (Silver, Gold) are weight 0 — they're transported as part of trade settlement,
/// not as cargo. Default for unknown items is 1.
/// </summary>
public static class ItemWeights
{
    public static int Of(GameWorld world, int itemDefId)
    {
        var core = world.Core;
        if (itemDefId == core.Silver || itemDefId == core.Gold) return 0;
        if (itemDefId == core.Timber) return 2;
        if (itemDefId == core.IronOre || itemDefId == core.SpiritOre
            || itemDefId == core.IronIngot || itemDefId == core.SpiritIngot)
            return 3;
        // Food, Cloth, CommonHerb, SpiritHerb, and any other item: 1 weight per unit.
        // (Pills are unique ItemInstances for now and don't flow through this code path yet.)
        return 1;
    }
}
