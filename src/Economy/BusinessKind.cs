using EconomySim.World;

namespace EconomySim.Economy;

public enum BusinessLocationKind
{
    OwnedTile,
    LeasedSlot,
}

public enum BusinessKind
{
    // Tile-based (require ownership of the tile)
    Mine,           // requires OreVein node; produces ore
    HerbGarden,     // produces common herbs (built; doesn't require a node)
    LumberCamp,     // requires forest terrain; produces timber
    Farm,           // produces food (built; capped output)
    Quarry,         // requires mountain terrain; produces timber/stone equivalent
    SpiritFarm,     // requires SpiritHerbField node nearby; produces spirit herbs
    Smelter,        // refines ore into ingots (no terrain requirement)
    Weaver,         // produces cloth (tile-based; no terrain requirement)
    SilverMine,     // settlement-tile only; 1 per settlement; owner-only; slow silver trickle
    Caravan,        // tile-based; provides monthly transport capacity (clan inv → storefront stock)

    // Settlement-slot (leased)
    Storefront,     // gates clan participation in markets (lists from storefront stock)
    TradingPost,    // bulk variant of Storefront — higher capacity, larger goods volume
    Inn,            // DEPRECATED — services don't fit the producer model until travel exists
    AlchemyShop,    // crafts pills from herbs (recipe-driven)
}

public static class BusinessKinds
{
    public static BusinessLocationKind LocationOf(BusinessKind k) => k switch
    {
        BusinessKind.Storefront or BusinessKind.TradingPost or BusinessKind.Inn or BusinessKind.AlchemyShop
            => BusinessLocationKind.LeasedSlot,
        _ => BusinessLocationKind.OwnedTile,
    };

    public static string Display(BusinessKind k) => k switch
    {
        BusinessKind.HerbGarden => "Herb Garden",
        BusinessKind.LumberCamp => "Lumber Camp",
        BusinessKind.SpiritFarm => "Spirit Farm",
        BusinessKind.SilverMine => "Silver Mine",
        BusinessKind.TradingPost => "Trading Post",
        BusinessKind.AlchemyShop => "Alchemy Shop",
        BusinessKind.Weaver => "Weaver",
        BusinessKind.Caravan => "Caravan",
        _ => k.ToString(),
    };

    public static bool IsCrafting(BusinessKind k) => k == BusinessKind.Smelter || k == BusinessKind.AlchemyShop;

    public static int BuildCostSilver(BusinessKind k) => k switch
    {
        // Tile-based basic survival businesses: priced so MIDDLE families (~250 silver) can
        // afford to claim + build one. Wealthy families can build multiple.
        BusinessKind.Farm => 30,
        BusinessKind.HerbGarden => 40,
        BusinessKind.Weaver => 50,
        BusinessKind.LumberCamp => 60,
        BusinessKind.Quarry => 80,
        BusinessKind.Mine => 120,
        BusinessKind.SpiritFarm => 300,
        BusinessKind.Smelter => 180,
        BusinessKind.Caravan => 30,            // low-entry transport biz
        BusinessKind.SilverMine => 600,        // strategic infrastructure; pricey
        // Settlement-slot businesses: higher cost reflects urban premium.
        BusinessKind.Storefront => 100,
        BusinessKind.TradingPost => 180,
        BusinessKind.Inn => 150,
        BusinessKind.AlchemyShop => 400,
        _ => 80,
    };

    /// <summary>Worker cap including business level bonus. Each level past 1 adds 1 worker slot.</summary>
    public static int WorkerCap(BusinessKind k, int level) => BaseWorkerCap(k) + Math.Max(0, level - 1);

    public static int BaseWorkerCap(BusinessKind k) => k switch
    {
        BusinessKind.HerbGarden => 2,
        BusinessKind.Farm => 2,
        BusinessKind.SpiritFarm => 2,
        BusinessKind.Weaver => 2,
        BusinessKind.LumberCamp => 3,
        BusinessKind.Quarry => 3,
        BusinessKind.Mine => 4,
        BusinessKind.Smelter => 3,
        BusinessKind.SilverMine => 3,
        BusinessKind.Caravan => 2,         // small crew per caravan
        BusinessKind.Storefront => 2,
        BusinessKind.TradingPost => 3,
        BusinessKind.Inn => 3,
        BusinessKind.AlchemyShop => 4,
        _ => 2,
    };

    /// <summary>Silver cost to upgrade from `currentLevel` to `currentLevel + 1`.</summary>
    public static int UpgradeCost(BusinessKind k, int currentLevel)
    {
        int baseCost = BuildCostSilver(k);
        return baseCost * currentLevel;
    }

    public static int MaxLevel(BusinessKind k) => 5;

    /// <summary>Monthly silver paid per HIRED worker (i.e. workers from other clans). Family
    /// workers from the owner's own clan get paid 0 — they're working for the family.</summary>
    public static int WageFor(BusinessKind k) => k switch
    {
        BusinessKind.Farm => 4,
        BusinessKind.HerbGarden => 4,
        BusinessKind.Weaver => 5,
        BusinessKind.LumberCamp => 6,
        BusinessKind.Quarry => 6,
        BusinessKind.Mine => 8,
        BusinessKind.Smelter => 9,
        BusinessKind.SpiritFarm => 7,
        BusinessKind.SilverMine => 10,    // dangerous, well-paid
        BusinessKind.Caravan => 5,
        BusinessKind.Storefront => 5,
        BusinessKind.Inn => 5,
        BusinessKind.TradingPost => 7,
        BusinessKind.AlchemyShop => 12,
        _ => 5,
    };

    public static int MonthlyRent(BusinessKind k, SettlementKind sk)
    {
        if (LocationOf(k) != BusinessLocationKind.LeasedSlot) return 0;
        int basis = k switch
        {
            BusinessKind.Storefront => 20,
            BusinessKind.TradingPost => 35,
            BusinessKind.Inn => 25,
            BusinessKind.AlchemyShop => 60,
            _ => 0,
        };
        int sizeMul = sk switch { SettlementKind.City => 3, SettlementKind.Town => 2, _ => 1 };
        return basis * sizeMul;
    }

    /// <summary>Tile-business: can it operate on the given terrain (and node mix)? Returns reason if no.</summary>
    public static (bool ok, string reason) ValidateTile(BusinessKind k, Tile tile)
    {
        switch (k)
        {
            case BusinessKind.Mine:
                if (!tile.Nodes.Any(n => n.Kind == ResourceNodeKind.OreVein))
                    return (false, "Requires an Ore Vein node on the tile.");
                return (true, "");
            case BusinessKind.HerbGarden:
                if (tile.Terrain == Terrain.Mountain) return (false, "Cannot grow on a mountain tile.");
                return (true, "");
            case BusinessKind.LumberCamp:
                if (tile.Terrain != Terrain.Forest) return (false, "Requires a forest tile.");
                return (true, "");
            case BusinessKind.Farm:
                if (tile.Terrain != Terrain.Plains && tile.Terrain != Terrain.River)
                    return (false, "Farms only work on plains or river tiles.");
                return (true, "");
            case BusinessKind.Quarry:
                if (tile.Terrain != Terrain.Mountain) return (false, "Requires a mountain tile.");
                return (true, "");
            case BusinessKind.SpiritFarm:
                if (!tile.Nodes.Any(n => n.Kind == ResourceNodeKind.SpiritHerbField))
                    return (false, "Requires a Spirit Herb Field on the tile.");
                return (true, "");
            case BusinessKind.Smelter:
                // No terrain requirement: smelters need workers + ore (transported in via inventory).
                return (true, "");
            case BusinessKind.Weaver:
                // No terrain requirement: looms work anywhere.
                return (true, "");
            case BusinessKind.Caravan:
                // No terrain requirement: caravans operate from any owned tile.
                return (true, "");
            case BusinessKind.SilverMine:
                // Must be on a settlement tile owned by the clan that owns the settlement.
                if (tile.SettlementIds.Count == 0)
                    return (false, "Silver mines must be built on a settlement's tile.");
                return (true, "");
            default:
                return (false, "Not a tile-based business.");
        }
    }

    /// <summary>True iff this kind is the singleton/strategic kind (max 1 per settlement, etc).</summary>
    public static bool IsSettlementInfrastructure(BusinessKind k) => k == BusinessKind.SilverMine;

    /// <summary>True iff this business kind requires named Character cultivators to operate
    /// (alchemists, herb-keepers, spirit-farmers — anyone whose work involves channeling qi
    /// or handling spiritual materials). False for "basic" mortal-labor businesses (farms,
    /// weavers, shops, mines, caravans) which auto-produce from the local MortalPop without
    /// needing individual workers assigned. Used by NpcFamilyAiSystem to skip per-character
    /// worker hiring for basic biz (huge perf win in the abstracted-mortals model) and by
    /// BusinessSystem to bypass the manager/worker production gates.</summary>
    public static bool RequiresCultivatorWorkforce(BusinessKind k) => k switch
    {
        // Only AlchemyShop genuinely needs cultivator-grade qi manipulation (pill crafting
        // burns qi to transmute herbs into pills). HerbGarden + SpiritFarm are now mortal-
        // workable — herbs grow in soil; tending them is agricultural work, not magical
        // practice. This frees cultivators from farming chores so they can actually cultivate.
        BusinessKind.AlchemyShop => true,    // pill-crafting; cultivator with affinity required
        _ => false,                          // ALL farms (incl. HerbGarden + SpiritFarm), weavers, shops, mines, caravans
    };

    /// <summary>Settlement-business: can it be placed in this settlement?</summary>
    public static (bool ok, string reason) ValidateSettlement(BusinessKind k, Settlement s)
    {
        if (LocationOf(k) != BusinessLocationKind.LeasedSlot) return (false, "Not a settlement business.");
        // All settlement businesses currently allowed in any settlement size; specialized rules can come later.
        return (true, "");
    }
}
