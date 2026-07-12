using System.Text.Json.Serialization;
using EconomySim.Economy;
using EconomySim.Sim;

namespace EconomySim.World;

public enum SettlementKind { Village, Town, City }

public sealed class Settlement
{
    public int Id { get; }
    public int TileId { get; }
    public string Name { get; set; }
    public SettlementKind Kind { get; set; }
    public Market Market { get; set; }

    // Leasable building slots in this settlement. Slot index -> owning clan id.
    public int SlotCount { get; set; }
    public Dictionary<int, int> LeasedSlots { get; set; } = new();

    /// <summary>The clan that owns this settlement (collects taxes from leased businesses, pays
    /// the governor + workers). Null = unowned (no taxes flow). Owners gain a foothold in the
    /// region but are responsible for wages — if treasury runs dry, the settlement keeps running
    /// but the governor/workers get fired.</summary>
    public int? OwnerClanId { get; set; }

    /// <summary>The character serving as governor. Null = unstaffed. Governor placeholder role
    /// for now (no economic effect yet); later will boost tax efficiency, market activity, etc.</summary>
    public int? GovernorCharacterId { get; set; }

    /// <summary>Hired workers (cross-clan, paid by owner clan). Cap = WorkerCapacity. Wage =
    /// SettlementWorkerWage silver/month each, deducted by SettlementTaxSystem.</summary>
    public List<int> WorkerCharacterIds { get; set; } = new();

    /// <summary>Defensive infrastructure level (1-3). Each level multiplies the settlement's
    /// intrinsic defense bonus during banditry raids. Owner clan can upgrade by paying silver.
    /// Level 1 = no investment (default), Level 3 = fully fortified.</summary>
    public int DefenseLevel { get; set; } = 1;
    public const int MaxDefenseLevel = 3;

    /// <summary>Base housing capacity, set on construction by settlement kind. Final usable
    /// housing = Base × (1 + HousingUpgradeLevel / 2) — so 1.0x, 1.5x, 2.0x, 2.5x at L0-L3.
    /// Owner clan gets 50% of housing reserved; non-owner clans share the other 50% split
    /// proportionally. Unowned settlements waste the owner half — only 50% usable until claimed.</summary>
    public int BaseHousingCapacity { get; set; }
    public int HousingUpgradeLevel { get; set; }
    public const int MaxHousingUpgradeLevel = 3;
    [System.Text.Json.Serialization.JsonIgnore]
    public int HousingCapacity => BaseHousingCapacity + (BaseHousingCapacity * HousingUpgradeLevel / 2);

    /// <summary>How many paid workers the settlement can hire. Scales with size.</summary>
    public int WorkerCapacity { get; set; }

    /// <summary>Cumulative silver volume that has flowed through this settlement's market via
    /// BuyFromMarket transactions. Captures "how much business" a market is doing — drives the
    /// settlement rankings on the HTML report.</summary>
    public long CumulativeMarketSilverFlow { get; set; }

    /// <summary>Per-item silver flow through this market. Lets reports break out which goods
    /// drive a settlement's economy (food trade vs herb trade vs cloth trade). Keyed by ItemDefId.</summary>
    public Dictionary<int, long> CumulativeMarketSilverByItem { get; set; } = new();

    /// <summary>Per-item QUANTITY traded through this settlement's market. Mirrors
    /// CumulativeMarketSilverByItem but tracks units (food/cloth/herbs) instead of silver.
    /// Listings (escrow snapshot) is a misleading market-activity metric because high turnover
    /// goods get bought immediately and never show up. This counter accumulates ACTUAL trade
    /// volume — the chart report computes annual deltas to show "X food units traded this year".</summary>
    public Dictionary<int, long> CumulativeMarketQtyByItem { get; set; } = new();

    /// <summary>Market silver volume during the LAST COMPLETED year. Set once per year by
    /// NpcEventSystem's aging pass (CumulativeMarketSilverFlow minus the snapshot from one year
    /// ago). Drives the settlement's dynamic buy cost: a settlement is now worth 110% of its
    /// trailing-year market activity, so busy cities command real money while dead ones are
    /// near-free. A brand-new world spends 100 years building flow before settlements unlock.</summary>
    public long LastYearMarketSilverFlow { get; set; }

    /// <summary>Year of the last plague outbreak in this settlement. Set by PlagueSystem when
    /// a plague fires. Used as a cooldown — settlements don't get back-to-back plagues every year
    /// even if crowded. 0 = never had one. Survives transfers; tracks settlement, not owner.</summary>
    public int LastPlagueYear { get; set; }

    /// <summary>Abstracted mortal population physically residing at this settlement, keyed by
    /// the clan they belong to. Replaces tracking individual Character objects for mortal-tier
    /// residents. A clan member can be located here while affiliated with a different clan's
    /// settlement back home — but for mortals, location and affiliation usually match.
    ///
    /// Used by:
    ///   • PlagueSystem to count residents-by-clan when an outbreak fires (each clan logs deaths)
    ///   • Housing crowding calculations (sum of all MortalPopByClan.Total + cultivator headcount)
    ///   • Basic businesses (farms, weavers) checking local working-age workforce
    ///
    /// Stays in sync with Clan.MortalPop via MortalPopShadowTracker during validation phase;
    /// once mortals are fully abstracted, this becomes authoritative for residence.</summary>
    public Dictionary<int, MortalPop> MortalPopByClan { get; set; } = new();

    /// <summary>Up to 4 clans who received purchase money when this settlement was last bought
    /// (first-claim neighbors, or new allies in a voluntary resale). Each ally contributes 10%
    /// of their CombatStrength when this settlement is raided, or 40% when it's besieged for
    /// conquest. CONQUEST clears this list — taking by force generates no allies. Allies don't
    /// get the wall multiplier — they're a relief force outside the walls, not garrisoned.
    /// Dead/dissolved clans are skipped at combat time without being removed (so the historical
    /// record stays intact for the chart report).</summary>
    public List<int> DefenderAllyClanIds { get; set; } = new();

    /// <summary>Year by which this settlement is "rehabilitated" after a conquest. Set to
    /// today.Year + 100 when conquered; until that year passes, voluntary resales skip the
    /// ally fee AND don't form new allies — buyers pay just the seller cut (110%) for a
    /// vulnerable city. Survives transfers — selling doesn't reset the clock. Models the
    /// "nobody trusts a bloody throne" effect: tainted cities can change hands but can't
    /// reconstitute a defensive alliance until enough time passes for the next generation
    /// to forget.</summary>
    public int RehabilitationYear { get; set; }

    /// <summary>Snapshot of CumulativeMarketSilverFlow taken at the start of the current year.
    /// Subtracted at year-end to derive LastYearMarketSilverFlow. Internal — only the aging
    /// pass touches it.</summary>
    public long YearStartMarketFlowSnapshot { get; set; }

    /// <summary>Carrying capacity for subsistence foraging in this settlement. Each month, the
    /// pool regenerates by ForageRegenPerMonth (clamped at ForageCapacity). Adults living here
    /// draw from this pool. If population exceeds what the land can support, foragers get a
    /// fractional share — overharvesting causes hunger.</summary>
    public int ForagePool { get; set; }
    public int ForageCapacity { get; set; }
    public int ForageRegenPerMonth { get; set; }

    /// <summary>Same shape as ForagePool but for CommonHerb. Foragers gather a small herb yield
    /// alongside food (people picking herbs in the woods/fields). Much smaller pool/regen than
    /// food — herbs are slower-growing wild flora, not a staple crop. Bootstraps CommonHerb
    /// supply for AlchemyShop owners + creates a low-tier trade income for any clan.</summary>
    public int HerbForagePool { get; set; }
    public int HerbForageCapacity { get; set; }
    public int HerbForageRegenPerMonth { get; set; }

    [JsonConstructor]
    public Settlement(int id, int tileId, string name, SettlementKind kind)
    {
        Id = id;
        TileId = tileId;
        Name = name;
        Kind = kind;
        Market = new Market(id);
        SlotCount = kind switch
        {
            SettlementKind.City => 8,
            SettlementKind.Town => 4,
            _ => 2,
        };

        // Forage carrying capacity by settlement size. Scaled ~1.5× from prior values to feed
        // the larger pop target (1M+) — each living char eats ~1 food/month, so total forage
        // regen across the world must comfortably exceed pop count. With 30 regions × ~6
        // settlements at an average ~7000 regen, world-wide regen lands near 1.2M food/month.
        (ForageCapacity, ForageRegenPerMonth) = kind switch
        {
            SettlementKind.City => (24000, 16000),
            SettlementKind.Town => (13000, 9500),
            _ => (6500, 5000),
        };
        ForagePool = ForageCapacity;

        // Herb foraging — roughly 1-2% of the food pool. People pick wild herbs while gathering
        // food; it's not a meal-replacing yield. A full city pool (300) feeds maybe 15-20 AlchemyShop
        // pills/year if no clans are competing — enough to bootstrap CommonHerb economy without
        // overwhelming the HerbGarden production.
        (HerbForageCapacity, HerbForageRegenPerMonth) = kind switch
        {
            SettlementKind.City => (300, 25),
            SettlementKind.Town => (180, 15),
            _ => (80, 8),
        };
        HerbForagePool = HerbForageCapacity;

        // Base housing capacity — Settlement.HousingCapacity returns Base × (1 + level/2),
        // so L0 = base, L1 = 1.5×, L2 = 2×, L3 = 2.5×. Sized for the ~80M+ L0 pop target and
        // the PRIMARY population cap: births taper as a clan's settlements fill (see the housing
        // term in NpcEventSystem's sentiment calc). A 30-region world has ~187 settlements
        // (~19 city / 56 town / 112 village); with this sizing the world-wide L0 cap lands
        // near ~81M, climbing to ~200M with full upgrades — comfortably under the food ceiling
        // (~200M-equivalent), so food is only a hard backstop if a clan over-houses without farms.
        BaseHousingCapacity = kind switch
        {
            SettlementKind.City => 1_600_000,
            SettlementKind.Town => 500_000,
            _ => 200_000,
        };

        // Settlement worker capacity scales with size — same shape as SlotCount but separate
        // so the two systems can diverge later (e.g., upgraded settlements get more workers).
        WorkerCapacity = kind switch
        {
            SettlementKind.City => 8,
            SettlementKind.Town => 4,
            _ => 2,
        };
    }

    public int FreeSlotCount() => SlotCount - LeasedSlots.Count;

    public int? FirstFreeSlotIndex()
    {
        for (int i = 0; i < SlotCount; i++)
            if (!LeasedSlots.ContainsKey(i)) return i;
        return null;
    }
}
