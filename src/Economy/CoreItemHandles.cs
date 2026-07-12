namespace EconomySim.Economy;

// Handles to the currency + bulk-good ItemDef ids that systems frequently reference.
// Set by WorldGenerator during item catalog creation.
public sealed class CoreItemHandles
{
    public int Silver { get; set; }
    public int Gold { get; set; }
    public int SpiritStoneLow { get; set; }
    public int SpiritStoneMid { get; set; }
    public int SpiritStoneHigh { get; set; }

    public int CommonHerb { get; set; }
    public int SpiritHerb { get; set; }
    /// <summary>Mystical Herb — rare cultivation feedstock found only by idle cultivators
    /// foraging in settlements. Each one gives +10 progress in CultivationSystem (vs +2 for
    /// Spirit Herb, so 5× more efficient). High base price means clans can sell them for
    /// substantial silver; the "income for cultivator clans with bad budgets" mechanic.</summary>
    public int MysticalHerb { get; set; }
    public int IronOre { get; set; }
    public int SpiritOre { get; set; }
    public int IronIngot { get; set; }
    public int SpiritIngot { get; set; }
    public int Food { get; set; }
    public int Cloth { get; set; }
    public int Timber { get; set; }
    /// <summary>Fungible mortal-grade pill, BasePrice ~20s. Produced by AlchemyShop, consumed by
    /// characters to restore Vitality. Higher-grade pills (Earth+) are still unique ItemInstances
    /// and not modeled in the basic supply chain yet.</summary>
    public int MortalPill { get; set; }
}
