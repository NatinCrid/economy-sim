using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Sim;
using EconomySim.World;
using System.Text;
using System.Text.Json;

namespace EconomySim.Test;

/// <summary>
/// Collects yearly economic snapshots during a long simulation and writes a self-contained
/// HTML report with Chart.js line graphs. Open the resulting file in any browser.
///
/// Three tabs: Overview (aggregate sim stats), Clans (per-clan history with selector),
/// Performance (per-system and per-window timing breakdown).
/// </summary>
public sealed class ChartReport
{
    public List<int> Years { get; } = new();
    public List<int> Population { get; } = new();
    public List<int> LivingFamilies { get; } = new();
    public List<int> Couples { get; } = new();
    // Age demographics — count by LifeStage bucket. Stacked-area-style data.
    public List<int> AgeInfant { get; } = new();        // 0-3
    public List<int> AgeChild { get; } = new();         // 4-8
    public List<int> AgeTeen { get; } = new();          // 9-12
    public List<int> AgeAdolescent { get; } = new();    // 13-17
    public List<int> AgeAdult { get; } = new();         // 18-32
    public List<int> AgeMiddle { get; } = new();        // 33-49
    public List<int> AgeElder { get; } = new();         // 50+
    public List<int> Businesses { get; } = new();
    public List<int> Listings { get; } = new();
    public List<int> CrossClanHires { get; } = new();
    public List<long> TotalFood { get; } = new();
    public List<long> TotalCloth { get; } = new();
    public List<long> TotalSilver { get; } = new();
    public List<int> NewDeathsHunger { get; } = new();
    public List<int> NewDeathsOldAge { get; } = new();
    public List<int> NewDeathsDisease { get; } = new();
    public List<int> NewBirths { get; } = new();
    public List<double> AvgHunger { get; } = new();
    public List<int> FoodListingsQty { get; } = new();
    public List<int> ClothListingsQty { get; } = new();
    public List<int> AvgFoodPrice { get; } = new();
    public List<int> AvgClothPrice { get; } = new();
    public List<int> OwnedSettlements { get; } = new();

    // Settlement ownership events (per year, captured at snapshot time from world counters).
    // Lets the chart render a stacked annual bar showing FirstClaims / Resales / Conquests
    // alongside the cumulative totals (sum of all values across the run).
    public List<int> AnnualFirstClaims { get; } = new();
    public List<int> AnnualResales { get; } = new();
    public List<int> AnnualConquests { get; } = new();
    public List<int> CumulativeFirstClaims { get; } = new();
    public List<int> CumulativeResales { get; } = new();
    public List<int> CumulativeConquests { get; } = new();

    // ── Diplomacy diagnostics (cumulative across the run) ──
    // Pulled from ClanDiplomacySystem's running totals each snapshot. AlliancesFormed is
    // promotions to formal ally status; AlliancesBroken is the reverse. Likewise enemies.
    // DecisionTicksFired is the total number of per-clan decision ticks that ever fired.
    public List<long> CumAlliancesFormed { get; } = new();
    public List<long> CumAlliancesBroken { get; } = new();
    public List<long> CumEnemiesDeclared { get; } = new();
    public List<long> CumEnemiesResolved { get; } = new();
    public List<long> CumDecisionTicksFired { get; } = new();
    // World-wide snapshot of CURRENT formal-ally pair count (each pair counted once via
    // sum-over-clans / 2 since AlliedClans is symmetric).
    public List<int> CurrentAllyPairs { get; } = new();
    public List<int> CurrentEnemyPairs { get; } = new();

    // ── 7 Sins: global averages per year (mean across all living clans) ─────────────
    public List<double> AvgPride { get; } = new();
    public List<double> AvgGreed { get; } = new();
    public List<double> AvgLust { get; } = new();
    public List<double> AvgEnvy { get; } = new();
    public List<double> AvgGluttony { get; } = new();
    public List<double> AvgWrath { get; } = new();
    public List<double> AvgSloth { get; } = new();

    // ── Annual trade volume per item (units traded across all settlements that year) ──
    // Listings snapshot was misleading because fast-turnover goods (e.g. spirit herbs eaten
    // immediately by cultivators) never accumulate in the listings count. These counters
    // track REAL units changing hands — captured by diffing the per-year cumulative qty
    // sum across all settlements.
    public List<long> AnnualFoodTraded { get; } = new();
    public List<long> AnnualClothTraded { get; } = new();
    public List<long> AnnualPillTraded { get; } = new();
    public List<long> AnnualSpiritHerbTraded { get; } = new();
    public List<long> AnnualCommonHerbTraded { get; } = new();
    /// <summary>Cumulative qty traded across all settlements, snapshotted yearly. Annual deltas
    /// are computed from this in WriteHtml.</summary>
    private long _prevCumFood, _prevCumCloth, _prevCumPill, _prevCumSHerb, _prevCumCHerb, _prevCumMyst;

    // Phase 4 — pill market tracking
    public List<int> PillListingsQty { get; } = new();
    public List<int> AvgPillPrice { get; } = new();
    // Spirit herb market (cultivation phase)
    public List<int> SpiritHerbListingsQty { get; } = new();
    public List<int> AvgSpiritHerbPrice { get; } = new();
    // Common herb market (alchemy feedstock + general trade)
    public List<int> CommonHerbListingsQty { get; } = new();
    public List<int> AvgCommonHerbPrice { get; } = new();
    public List<int> TotalCultivators { get; } = new();
    /// <summary>Per-year global count of cultivators at each realm — Qi Refining and above only,
    /// no mortals/mundane. Indexed 0=QiRefining, 1=Foundation, 2=Core, 3=NascentSoul, 4=SpiritSevering,
    /// 5=DaoSeeking, 6=ImmortalAscension, 7=TrueImmortal, 8=DaoLord.</summary>
    public List<int> TotalQiRefining { get; } = new();
    public List<int> TotalFoundation { get; } = new();
    public List<int> TotalCoreFormation { get; } = new();
    public List<int> TotalNascentSoul { get; } = new();
    public List<int> TotalSpiritSevering { get; } = new();
    public List<int> TotalDaoSeeking { get; } = new();
    public List<int> TotalImmortalAscension { get; } = new();
    public List<int> TotalTrueImmortal { get; } = new();
    public List<int> TotalDaoLord { get; } = new();
    // Global aggregates added per user request
    public List<long> TotalSpiritHerbsHeld { get; } = new();
    // Mystical herbs: not market-traded (found → kept or auto-sold for silver). Track world stock,
    // cumulative discovered, and cumulative silver earned from selling them.
    public List<long> TotalMysticalHerbsHeld { get; } = new();
    public List<long> TotalMysticalHerbsFound { get; } = new();
    public List<long> AnnualMysticalHerbTraded { get; } = new();   // units bought/sold on the market
    public List<int> BizFarms { get; } = new();
    public List<int> BizWeavers { get; } = new();
    public List<int> BizHerbGardens { get; } = new();
    public List<int> BizSpiritFarms { get; } = new();
    public List<int> BizStorefronts { get; } = new();
    public List<int> BizTradingPosts { get; } = new();
    public List<int> BizCaravans { get; } = new();
    public List<int> BizSilverMines { get; } = new();
    public List<int> BizAlchemyShops { get; } = new();
    public List<int> BizSmelters { get; } = new();
    public List<int> BizMines { get; } = new();
    public List<int> BizLumberCamps { get; } = new();
    public List<int> BizQuarries { get; } = new();

    /// <summary>Per-year counts of businesses at each level (1..5) for the kinds where upgrades
    /// matter for production. Each list holds Years.Count entries; each entry is an int[5] where
    /// index 0 = L1 count, index 4 = L5 count. Lets the HTML render a stacked-bar showing how
    /// the world is shifting from unupgraded → fully-upgraded over time.</summary>
    public List<int[]> BizLevelsFarm { get; } = new();
    public List<int[]> BizLevelsWeaver { get; } = new();
    public List<int[]> BizLevelsHerbGarden { get; } = new();
    public List<int[]> BizLevelsSpiritFarm { get; } = new();
    public List<int[]> BizLevelsAlchemyShop { get; } = new();
    public List<int[]> BizLevelsStorefront { get; } = new();
    public List<int[]> BizLevelsTradingPost { get; } = new();
    public List<int[]> BizLevelsCaravan { get; } = new();
    public List<int[]> BizLevelsSilverMine { get; } = new();

    // Employment tracking (global, ADULTS ONLY). Three categories defined by silver income:
    //   • Paid: cross-clan biz workers + settlement workers (PERSONAL silver wages)
    //   • Family: managers/workers in own-clan biz (productive but no silver income)
    //   • Unemployed: idle adults (foragers — no biz role, no wage income)
    // Foraging counts as "unemployed" because no silver flows to the worker. The wage-earner %
    // is the key metric: more wages = healthier labor market.
    public List<int> AdultsTotal { get; } = new();
    public List<int> AdultsPaidEmployed { get; } = new();
    public List<int> AdultsFamilyEmployed { get; } = new();
    public List<int> AdultsUnemployed { get; } = new();

    /// <summary>Per-region employment % over time. Key = region id. Each value is a parallel list
    /// of (paid, family, idle) tuples per snapshot year. Drives the per-region employment chart.</summary>
    private readonly Dictionary<int, RegionEmploymentHistory> _regionEmployment = new();

    private sealed class RegionEmploymentHistory
    {
        public string Name = "";
        public List<int> Years = new();
        public List<int> Adults = new();
        public List<int> PaidEmployed = new();
        public List<int> FamilyEmployed = new();
        public List<int> Unemployed = new();
        public List<int> TotalPop = new();   // all living chars (adults + children) in region
        // Cumulative per-item market flow aggregated across the region's settlements.
        public List<long> FoodSilverFlow = new();
        public List<long> ClothSilverFlow = new();
        public List<long> CommonHerbSilverFlow = new();    // HerbGarden output (alchemy feedstock)
        public List<long> HerbSilverFlow = new();          // SpiritHerb (cultivation grade)
        public List<long> PillSilverFlow = new();
        public List<long> TotalSilverFlow = new();
    }

    private int _prevDeathHunger;
    private int _prevDeathOldAge;
    private int _prevDeathDisease;
    private int _prevBirths;

    /// <summary>Per-clan history. Key = clan id. Each entry has parallel lists, one entry per
    /// snapshot year, covering members, silver, food, cloth, sentiment, etc. Lets the HTML
    /// report build interactive per-clan charts (silver-over-time, members-over-time, etc).</summary>
    private readonly Dictionary<int, ClanHistory> _clanHistory = new();
    private readonly Dictionary<int, HouseHistory> _houseHistory = new();

    /// <summary>Absolute in-game clock year that corresponds to report-year 0 (i.e. the warmup
    /// length). The report's whole time axis — Global/clan/house history Years, the map scrubber —
    /// is post-warmup 0-based, but House.FoundedYear / DissolvedDay are stamped on the absolute
    /// clock. Callers set this so house founded/dissolved years can be shifted onto the report axis
    /// (subtract it). Defaults to 0 (no shift) for callers that record on the absolute clock.</summary>
    public int ClockYearAtReportStart { get; set; }

    /// <summary>True for the first (or only) report window. The windower sets it false on every
    /// segment after the first so they emit only their own in-window house events instead of
    /// re-dumping the full pre-segment history (which would "re-found" houses each boundary).
    /// Defaults true so single/CLI reports keep the complete log.</summary>
    public bool IsFirstWindow { get; set; } = true;

    /// <summary>Per-settlement history — parallels ClanHistory but for owned settlements. Tracks
    /// who owns each, governor/worker counts, tax flow, urban food consumption, market activity.
    /// Drives the Settlements tab in the HTML report.</summary>
    private readonly Dictionary<int, SettlementHistory> _settlementHistory = new();

    private sealed class SettlementHistory
    {
        public string Name = "";
        public string Kind = "";
        public string RegionName = "";               // static — captured on first Record()
        public List<int> Years = new();
        public List<string> OwnerName = new();      // "—" when unowned
        public List<int> OwnerClanId = new();        // -1 when unowned (helps cross-link)
        // Pre-rendered ownership-history strings for the settlement detail page. Each entry
        // describes one ownership span — "Y0-Y127: Unowned", "Y128-Y300: Liu clan (172 years)".
        // Computed from per-year OwnerName transitions in WriteSettlementDataJs (one-time pass).
        public List<string> OwnershipHistoryStrings = new();
        // Current DefenderAllyClanIds — names of allied clans for the alliance display.
        // Snapshot at the last Record() call (overwritten each year).
        public List<string> CurrentAllyNames = new();
        public List<int> Governor = new();           // 1 if has governor, 0 else
        public List<int> Workers = new();            // settlement worker count
        public List<int> TenantBiz = new();          // # leased-slot biz active here
        public List<int> ForagePool = new();
        public List<int> ForageCapacity = new();
        public List<int> SilverMine = new();         // 1 if a SilverMine biz sits on the tile
        // Market state — all 5 goods tracked per-settlement.
        public List<int> FoodMarketQty = new();
        public List<int> AvgFoodPrice = new();
        public List<int> ClothMarketQty = new();
        public List<int> AvgClothPrice = new();
        public List<int> PillMarketQty = new();
        public List<int> AvgPillPrice = new();
        public List<int> HerbMarketQty = new();         // spirit herb
        public List<int> CommonHerbMarketQty = new();
        public List<int> AvgCommonHerbPrice = new();
        public List<int> AvgHerbPrice = new();
        // Cumulative silver volume that has flowed through this settlement's market (from any
        // BuyFromMarket transaction). Drives the rankings.
        public List<long> CumMarketSilverFlow = new();
    }

    /// <summary>One-time region snapshot — geography is static, no need to record per-year.</summary>
    private sealed class RegionSnapshot
    {
        public int Id;
        public string Name = "";
        public string Theme = "";
        // Slot position on the world canvas (from Region.MapX/Y/W/H at worldgen). Lets
        // the standalone visualization match the sim's actual layout exactly.
        public float MapX;
        public float MapY;
        public float MapW;
        public float MapH;
        public List<int> Neighbors = new();
        public int TilesTotal;
        public int FarmableTiles;       // Plains + River
        public int ForestTiles;
        public int MountainTiles;
        public int CoastTiles;
        public int SpiritHerbNodes;
        public int OreVeinNodes;
        public int Settlements;
        public int StartingClans;
    }
    private readonly List<RegionSnapshot> _regions = new();

    /// <summary>Per-region demographic history. Tracks where ALL living characters live
    /// (by tile → region), not who owns the land. Lets the visualization show overlays
    /// like population density / cultivator density / combat density in any region,
    /// including unowned ones.</summary>
    private sealed class RegionDemoHistory
    {
        public List<int> Members = new();         // total alive characters in the region
        public List<int> FoundationPlus = new();  // Foundation Establishment or higher
        public List<int> CorePlus = new();        // Core Formation or higher
        public List<int> NascentPlus = new();     // Nascent Soul or higher (elite)
        public List<long> CombatWeight = new();   // realm-weighted combat sum (matches BanditrySystem weights)
        public List<int> EarthPlus = new();       // characters with TalentTier >= Earth (potential cultivators)
        public List<long> TalentSum = new();      // Σ EffectiveTalent across all alive characters (raw potential)
    }
    private readonly Dictionary<int, RegionDemoHistory> _regionDemo = new();

    /// <summary>Cross-region trade flow: per-item, keyed by (sellerRegionId, marketRegionId) →
    /// cumulative units bought. "Where producers send their goods." Populated through
    /// OnTradeBuyHook from BuyFromMarket each time a listing is consumed.</summary>
    private readonly Dictionary<string, Dictionary<(int sellerRegion, int marketRegion), long>> _tradeFlowByItem = new();

    /// <summary>Static hook so PlayerActions.BuyFromMarket can record trade flow without holding
    /// a ChartReport reference. Set during SnapshotRegions(), cleared on next ChartReport's
    /// SnapshotRegions(). Null when no chart report is active.</summary>
    public static Action<string, int, int, int>? OnTradeBuyHook;

    public void RecordTrade(string itemName, int sellerRegionId, int marketRegionId, int units)
    {
        if (units <= 0) return;
        if (!_tradeFlowByItem.TryGetValue(itemName, out var matrix))
            _tradeFlowByItem[itemName] = matrix = new Dictionary<(int, int), long>();
        var key = (sellerRegionId, marketRegionId);
        matrix.TryGetValue(key, out var prev);
        matrix[key] = prev + units;
    }

    /// <summary>Per-window perf timings (start year, end year, total seconds for window).</summary>
    private readonly List<(int Start, int End, double Seconds)> _periodTimings = new();
    /// <summary>Per-window sub-phase totals (ms summed within window per phase name).</summary>
    private readonly List<(int Start, int End, Dictionary<string, double> PhaseDeltas)> _perWindowPhases = new();
    /// <summary>Total per-system wall time (ms) at end of run.</summary>
    private Dictionary<string, double> _systemTimings = new();
    /// <summary>Total per-sub-phase wall time (ms) at end of run, prefixed by system.</summary>
    private Dictionary<string, double> _subPhaseTimings = new();

    private sealed class ClanHistory
    {
        public string SurName = "";
        public string StartingRegionName = "";
        public List<int> Years = new();
        public List<int> Members = new();
        public List<long> Silver = new();
        public List<int> Food = new();
        public List<int> Cloth = new();
        public List<double> Sentiment = new();
        public List<int> Businesses = new();
        public List<int> Settlements = new();
        public List<long> CumTaxIn = new();
        public List<long> CumTaxPaid = new();
        public List<long> CumWagesPaid = new();
        // Per-clan biz-kind breakdown over time — useful to see what each family invested in.
        public List<int> Farms = new();
        public List<int> Weavers = new();
        public List<int> Storefronts = new();
        public List<int> TradingPosts = new();
        public List<int> Caravans = new();
        public List<int> SilverMines = new();
        public List<int> AlchemyShops = new();
        public List<int> SpiritFarms = new();
        public List<int> HerbGardens = new();
        public List<int> Pills = new();        // pill stockpile over time
        // Shadow-tracker output (abstracted mortal population, by age bracket). These will
        // become authoritative once per-character mortal tracking is fully removed.
        public List<int> MortalPopChild = new();
        public List<int> MortalPopAdolescent = new();
        public List<int> MortalPopAdult = new();
        public List<int> MortalPopElder = new();
        public List<long> MortalDeathsHunger = new();
        public List<long> MortalDeathsOldAge = new();
        public List<long> MortalDeathsDisease = new();
        public List<long> MortalDeathsViolence = new();
        public List<double> AvgVitality = new();
        public List<double> PillDesire = new();
        // Demand "target" — how much each item the clan ACTUALLY needs (months × monthly use).
        // Helps see hoarding/scarcity visually alongside actual holdings.
        public List<int> FoodDemand = new();
        public List<int> ClothDemand = new();
        public List<int> PillDemand = new();
        // Cumulative buy/sell silver totals, captured at snapshot time. Per-period deltas are
        // computed in the report renderer (this period − previous period).
        public List<long> CumSpentBuying = new();
        public List<long> CumEarnedSelling = new();
        public List<long> CumBusinessWagesPaid = new();
        public List<long> CumWageIncome = new();
        // Tax + settlement wages are already covered by CumTaxIn/CumTaxPaid/CumWagesPaid above
        // (used by the older tax chart). The budget chart re-uses them. Mining is new:
        public List<long> CumSilverMined = new();     // pure inflow from owned SilverMines
        // Previously-invisible silver flows — all the streams that didn't have counters before.
        public List<long> CumFeeShareIn = new();      // received via region redistribution
        public List<long> CumFeePaidOut = new();      // build / claim / upgrade fees paid
        public List<long> CumRentPaid = new();        // leased-biz rent (fans out via redistribution)
        public List<long> CumRentReceived = new();    // guaranteed 1/4 stake as settlement owner
        public List<long> CumInherited = new();       // from dissolved clan beneficiary shares
        public List<long> CumConsignFeeIn = new();    // received as host stall owner
        public List<long> CumConsignFeeOut = new();   // paid when selling via someone else's stall
        public List<long> CumBanditryLootIn = new();  // looted from successful raids
        public List<long> CumBanditryLossOut = new(); // lost as raid victim
        public List<long> CumBanditryAttempts = new(); // raid attempts initiated (regardless of outcome)
        public List<long> CombatStrength = new(); // cached clan combat power per snapshot — used by dynasty rankings
        public List<long> CumMarketTaxIn = new();     // 7% market tax received as settlement owner
        public List<long> CumMarketTaxOut = new();    // 7% market tax paid as seller in someone else's market
        public List<long> CumMergeIn = new();          // absorbed clans' treasuries (ClanMergeSystem)
        public List<long> CumKinGiftOut = new();       // starting stake handed to split-off branches
        public List<long> CumAssetSaleIn = new();      // silver from selling a settlement / business
        public List<long> CumAssetBuyOut = new();      // silver spent buying a settlement / business
        public List<long> CumForeignTradeOut = new();  // 10% annual foreign-trade fee paid
        public List<long> CumTributeIn = new();        // tribute received as a ruling clan
        public List<long> CumTributeOut = new();       // tribute paid as a vassal
        public List<int> Karma = new();               // +righteous / -demonic, banditry drains it
        // Settlement history snapshot — list of pre-formatted strings ready for HTML rendering.
        // Re-captured every Record() call (overwriting). Capped at 50 entries per Clan with a
        // "dropped" counter for the UI to show "(N earlier events not shown)".
        public List<string> SettlementEventStrings = new();
        public int SettlementEventsDropped;
        // Per-item earned/spent series — cumulative silver, one list per traded item.
        public List<long> CumEarnedFood = new();
        public List<long> CumEarnedCloth = new();
        public List<long> CumEarnedCommonHerb = new();
        public List<long> CumEarnedSpiritHerb = new();
        public List<long> CumEarnedMortalPill = new();
        public List<long> CumSpentFood = new();
        public List<long> CumSpentCloth = new();
        public List<long> CumSpentCommonHerb = new();
        public List<long> CumSpentSpiritHerb = new();
        public List<long> CumSpentMortalPill = new();
        // Cultivation tracking — spirit herbs held + target, cultivator count, realm distribution
        public List<int> SpiritHerbsHeld = new();
        public List<int> SpiritHerbDemand = new();
        public List<int> CultivatorCount = new();
        // Per-clan realm breakdown — all 10 realms tracked so the chart shows the full ladder
        // climb, not just the Mortal→QiRefining transition.
        public List<int> AtMortal = new();
        public List<int> AtQiRefining = new();
        public List<int> AtFoundation = new();
        public List<int> AtCoreFormation = new();
        public List<int> AtNascentSoul = new();
        public List<int> AtSpiritSevering = new();
        public List<int> AtDaoSeeking = new();
        public List<int> AtImmortalAscension = new();
        public List<int> AtTrueImmortal = new();
        public List<int> AtDaoLord = new();
        // 7-sin time series — captured at every chart snapshot. Lets you watch how a clan's
        // personality drifts over centuries (e.g., wars push Wrath up, peace lets it normalize).
        public List<int> Pride = new();
        public List<int> Greed = new();
        public List<int> Lust = new();
        public List<int> Envy = new();
        public List<int> Gluttony = new();
        public List<int> Wrath = new();
        public List<int> Sloth = new();
        // Current ally + enemy surnames at the LATEST snapshot (resolved server-side). Plain
        // string lists so the HTML can render them as comma-joined chips without needing the
        // full clan dictionary. Cleared + rebuilt every Record() call.
        public List<string> CurrentAllyClanNames = new();
        public List<string> CurrentEnemyClanNames = new();
    }

    /// <summary>Per-House time-series, mirroring <see cref="ClanHistory"/> but at the political
    /// layer. Captured every full (per-clan stride) snapshot so we can watch a House rise, gain
    /// or shed vassals/branches, and fall over the centuries. RulingClanId is tracked per snapshot
    /// because succession can hand the seat to a different clan mid-life.</summary>
    private sealed class HouseHistory
    {
        public string Name = "";
        public int FoundedYear;
        public List<int> Years = new();
        public List<int> RulingClanId = new();    // can change via succession
        public List<int> BranchCount = new();
        public List<int> VassalCount = new();
        public List<int> MemberClans = new();      // 1 (ruler) + branches + vassals
        public List<long> Combat = new();          // whole-house combat strength
        public List<int> Settlements = new();      // total settlements across all member clans
        public List<long> CumTribute = new();      // cumulative tribute received by the ruling clan
        // Exact membership per snapshot — the branch + vassal clan ids in the House AT that year.
        // (Ruler per snapshot is RulingClanId above.) Drives the popup's per-year roster scrubber.
        public List<List<int>> BranchRoster = new();
        public List<List<int>> VassalRoster = new();
        // Vassal loyalty (0..100) per snapshot: the average across vassals (trend line) and the
        // per-vassal values aligned 1:1 with VassalRoster (so the popup can show each vassal's loyalty
        // at the scrubbed year). Empty/0 when the House has no vassals that snapshot.
        public List<int> VassalLoyaltyAvg = new();
        public List<List<int>> VassalLoyaltyRoster = new();
    }

    /// <summary>Append one snapshot per active House to its <see cref="HouseHistory"/>, aggregating
    /// over its member clans (ruler + branches + vassals). Dissolved Houses simply stop accruing
    /// once they leave world.Houses, so their series naturally covers only their active lifespan.</summary>
    private void CaptureHouseHistory(int year, GameWorld world, Dictionary<int, int> ownedBySettCount)
    {
        foreach (var (id, house) in world.Houses)
        {
            if (!_houseHistory.TryGetValue(id, out var hist))
            {
                hist = new HouseHistory { Name = house.Name, FoundedYear = house.FoundedYear };
                _houseHistory[id] = hist;
            }
            long combat = 0; int setts = 0; int memberClans = 0; long cumTribute = 0;
            void Acc(int cid, bool isRuler)
            {
                if (!world.Clans.TryGetValue(cid, out var c) || c.DissolvedDay.HasValue) return;
                combat += c.CombatStrength;
                setts += ownedBySettCount.GetValueOrDefault(cid);
                memberClans++;
                if (isRuler) cumTribute = c.CumulativeTributeReceived;
            }
            Acc(house.RulingClanId, true);
            foreach (var b in house.BranchClanIds) Acc(b, false);
            foreach (var v in house.VassalClanIds) Acc(v, false);

            hist.Years.Add(year);
            hist.RulingClanId.Add(house.RulingClanId);
            hist.BranchCount.Add(house.BranchClanIds.Count);
            hist.VassalCount.Add(house.VassalClanIds.Count);
            hist.MemberClans.Add(memberClans);
            hist.Combat.Add(combat);
            hist.Settlements.Add(setts);
            hist.CumTribute.Add(cumTribute);
            hist.BranchRoster.Add(new List<int>(house.BranchClanIds));
            hist.VassalRoster.Add(new List<int>(house.VassalClanIds));
            // Loyalty aligned 1:1 with the vassal roster just captured (same order).
            var loy = new List<int>(house.VassalClanIds.Count);
            long loySum = 0;
            foreach (var v in house.VassalClanIds)
            {
                int lv = house.VassalLoyalty.TryGetValue(v, out var x) ? x : 50;
                loy.Add(lv);
                loySum += lv;
            }
            hist.VassalLoyaltyRoster.Add(loy);
            hist.VassalLoyaltyAvg.Add(loy.Count > 0 ? (int)System.Math.Round((double)loySum / loy.Count) : 0);
        }
    }

    /// <summary>One-time geography snapshot. Call once at sim start. Captures per-region
    /// terrain mix, resource nodes, settlement count, starting-clan count — all the static
    /// data the user needs to interpret why some regions thrive and others die out.</summary>
    public void SnapshotRegions(GameWorld world)
    {
        OnTradeBuyHook = (itemName, sellerR, marketR, units) => RecordTrade(itemName, sellerR, marketR, units);
        _regions.Clear();
        foreach (var region in world.Regions.Values.OrderBy(r => r.Id))
        {
            var tiles = world.Tiles.Values.Where(t => t.RegionId == region.Id).ToList();
            int settsHere = world.Settlements.Values.Count(s =>
                world.Tiles.TryGetValue(s.TileId, out var st) && st.RegionId == region.Id);
            int clansHere = world.Clans.Values.Count(c => c.StartingRegionName == region.Name);
            _regions.Add(new RegionSnapshot
            {
                Id = region.Id,
                Name = region.Name,
                Theme = region.DominantTerrain.ToString(),
                MapX = region.MapX,
                MapY = region.MapY,
                MapW = region.MapW,
                MapH = region.MapH,
                Neighbors = new List<int>(region.NeighborRegionIds),
                TilesTotal = tiles.Count,
                FarmableTiles = tiles.Count(t => t.Terrain == Terrain.Plains || t.Terrain == Terrain.River),
                ForestTiles = tiles.Count(t => t.Terrain == Terrain.Forest),
                MountainTiles = tiles.Count(t => t.Terrain == Terrain.Mountain),
                CoastTiles = tiles.Count(t => t.Terrain == Terrain.Coast),
                SpiritHerbNodes = tiles.Sum(t => t.Nodes.Count(n => n.Kind == EconomySim.Economy.ResourceNodeKind.SpiritHerbField)),
                OreVeinNodes = tiles.Sum(t => t.Nodes.Count(n => n.Kind == EconomySim.Economy.ResourceNodeKind.OreVein)),
                Settlements = settsHere,
                StartingClans = clansHere,
            });
        }
    }

    /// <summary>Stashed at every Record() so the JSON emit can pull Houses + other late-added
    /// world state without threading it through the call site. End-of-sim is the only point
    /// where it matters (last Record() wins).</summary>
    private GameWorld? _finalWorld;

    public void Record(int year, GameWorld world) => Record(year, world, includePerClan: true);

    /// <summary>Captures a year-end snapshot for the HTML/JSON report.
    ///
    /// • includePerClan=true: full snapshot, including per-clan trajectory + per-settlement
    ///   trajectory. EXPENSIVE — iterates 1500+ clans and appends 50+ data points to each
    ///   clan's history. Use only at chart-stride intervals.
    /// • includePerClan=false: world-level metrics only (population, conquests, sin averages,
    ///   trade volumes, diplomacy counters). Cheap — fixed work regardless of clan count.
    ///   Use annually so global time-series charts have annual resolution.</summary>
    public void Record(int year, GameWorld world, bool includePerClan)
    {
        _finalWorld = world;
        Years.Add(year);
        Population.Add(world.LivingCharacters.Count());
        LivingFamilies.Add(world.Clans.Values.Count(c => world.CharactersOf(c.Id).Any(m => m.IsAlive)));
        Couples.Add(world.LivingCharacters.Count(c => c.IsMarried) / 2);
        Businesses.Add(world.Businesses.Count);
        Listings.Add(world.Settlements.Values.Sum(s => s.Market.TotalListingCount));
        OwnedSettlements.Add(world.Settlements.Values.Count(s => s.OwnerClanId is not null));

        // Annual trade volume per item — diff this year's cumulative against last year's
        // snapshot to extract the units traded IN THIS YEAR (the metric users actually want
        // to see when judging "is the market active for X").
        long cumFood = 0, cumCloth = 0, cumPill = 0, cumSHerb = 0, cumCHerb = 0, cumMyst = 0;
        foreach (var s in world.Settlements.Values)
        {
            if (s.CumulativeMarketQtyByItem.TryGetValue(world.Core.Food, out var f)) cumFood += f;
            if (s.CumulativeMarketQtyByItem.TryGetValue(world.Core.Cloth, out var c)) cumCloth += c;
            if (s.CumulativeMarketQtyByItem.TryGetValue(world.Core.MortalPill, out var p)) cumPill += p;
            if (s.CumulativeMarketQtyByItem.TryGetValue(world.Core.SpiritHerb, out var sh)) cumSHerb += sh;
            if (s.CumulativeMarketQtyByItem.TryGetValue(world.Core.CommonHerb, out var ch)) cumCHerb += ch;
            if (s.CumulativeMarketQtyByItem.TryGetValue(world.Core.MysticalHerb, out var mh)) cumMyst += mh;
        }
        AnnualFoodTraded.Add(cumFood - _prevCumFood);            _prevCumFood = cumFood;
        AnnualClothTraded.Add(cumCloth - _prevCumCloth);          _prevCumCloth = cumCloth;
        AnnualPillTraded.Add(cumPill - _prevCumPill);             _prevCumPill = cumPill;
        AnnualSpiritHerbTraded.Add(cumSHerb - _prevCumSHerb);     _prevCumSHerb = cumSHerb;
        AnnualCommonHerbTraded.Add(cumCHerb - _prevCumCHerb);     _prevCumCHerb = cumCHerb;
        AnnualMysticalHerbTraded.Add(cumMyst - _prevCumMyst);     _prevCumMyst = cumMyst;

        AnnualFirstClaims.Add(world.YearlyFirstClaims.GetValueOrDefault(year));
        AnnualResales.Add(world.YearlyResales.GetValueOrDefault(year));
        AnnualConquests.Add(world.YearlyConquests.GetValueOrDefault(year));
        CumulativeFirstClaims.Add(world.CumulativeFirstClaims);
        CumulativeResales.Add(world.CumulativeResales);
        CumulativeConquests.Add(world.CumulativeConquests);

        // ── Diplomacy snapshot ──
        // Cumulative counters come from world (mutated by ClanDiplomacySystem). Current pair
        // counts are derived: sum AlliedClans across living clans / 2 (symmetric so each pair
        // counted twice). Same for enemies.
        CumAlliancesFormed.Add(world.CumulativeAlliancesFormed);
        CumAlliancesBroken.Add(world.CumulativeAlliancesBroken);
        CumEnemiesDeclared.Add(world.CumulativeEnemiesDeclared);
        CumEnemiesResolved.Add(world.CumulativeEnemiesResolved);
        CumDecisionTicksFired.Add(world.CumulativeDiplomacyTicksFired);
        int allyHalfPairs = 0, enemyEdges = 0;
        long sumPride = 0, sumGreed = 0, sumLust = 0, sumEnvy = 0,
             sumGluttony = 0, sumWrath = 0, sumSloth = 0;
        int livingClanCount = 0;
        foreach (var c in world.Clans.Values)
        {
            if (c.DissolvedDay.HasValue) continue;
            allyHalfPairs += c.AlliedClans.Count;
            enemyEdges += c.EnemyClans.Count;
            sumPride += c.Pride; sumGreed += c.Greed; sumLust += c.Lust; sumEnvy += c.Envy;
            sumGluttony += c.Gluttony; sumWrath += c.Wrath; sumSloth += c.Sloth;
            livingClanCount++;
        }
        double denom = livingClanCount > 0 ? livingClanCount : 1;
        AvgPride.Add(sumPride / denom);
        AvgGreed.Add(sumGreed / denom);
        AvgLust.Add(sumLust / denom);
        AvgEnvy.Add(sumEnvy / denom);
        AvgGluttony.Add(sumGluttony / denom);
        AvgWrath.Add(sumWrath / denom);
        AvgSloth.Add(sumSloth / denom);
        // Allies are SYMMETRIC pacts (each pair counted twice across both clans' sets); divide
        // by 2 for actual pair count. Enemies are ASYMMETRIC — each clan's enmity is its own
        // directional declaration. The "edge" count is the meaningful number (A→B + B→A may
        // both exist independently). Same column name kept for backwards compat.
        CurrentAllyPairs.Add(allyHalfPairs / 2);
        CurrentEnemyPairs.Add(enemyEdges);

        int hires = 0;
        foreach (var c in world.LivingCharacters)
        {
            if (c.Job.Kind == JobKind.BusinessWorker && c.Job.BusinessId is int bid
                && world.Businesses.TryGetValue(bid, out var b)
                && b.OwnerClanId != c.AffiliationClanId)
                hires++;
        }
        CrossClanHires.Add(hires);

        long food = 0, cloth = 0, silver = 0;
        foreach (var clan in world.Clans.Values)
        {
            food += clan.TotalOf(world.Core.Food);
            cloth += clan.TotalOf(world.Core.Cloth);
            silver += clan.TotalCash(world.Core.Silver, world.Core.Gold);
        }
        TotalFood.Add(food);
        TotalCloth.Add(cloth);
        TotalSilver.Add(silver);

        int curDeathHunger = world.CumulativeDeathsHunger;
        int curDeathOldAge = world.CumulativeDeathsOldAge;
        int curDeathDisease = world.CumulativeDeathsDisease;
        int curBirths = world.CumulativeBirths;
        NewDeathsHunger.Add(curDeathHunger - _prevDeathHunger);
        NewDeathsOldAge.Add(curDeathOldAge - _prevDeathOldAge);
        NewDeathsDisease.Add(curDeathDisease - _prevDeathDisease);
        NewBirths.Add(curBirths - _prevBirths);
        _prevDeathHunger = curDeathHunger;
        _prevDeathOldAge = curDeathOldAge;
        _prevDeathDisease = curDeathDisease;
        _prevBirths = curBirths;

        AvgHunger.Add(Population[^1] == 0 ? 0 : world.LivingCharacters.Average(c => (double)c.Hunger));

        int foodListQty = 0, clothListQty = 0, pillListQty = 0, herbListQty = 0, cherbListQty = 0;
        long foodPriceSum = 0, clothPriceSum = 0, pillPriceSum = 0, herbPriceSum = 0, cherbPriceSum = 0;
        int foodPriceN = 0, clothPriceN = 0, pillPriceN = 0, herbPriceN = 0, cherbPriceN = 0;
        // Bucketed lookups — no longer scan every listing at every settlement just to find
        // the items we care about.
        foreach (var s in world.Settlements.Values)
        {
            foreach (var l in s.Market.ListingsFor(world.Core.Food))
            { foodListQty += l.Qty; foodPriceSum += l.AskPrice; foodPriceN++; }
            foreach (var l in s.Market.ListingsFor(world.Core.Cloth))
            { clothListQty += l.Qty; clothPriceSum += l.AskPrice; clothPriceN++; }
            foreach (var l in s.Market.ListingsFor(world.Core.MortalPill))
            { pillListQty += l.Qty; pillPriceSum += l.AskPrice; pillPriceN++; }
            foreach (var l in s.Market.ListingsFor(world.Core.SpiritHerb))
            { herbListQty += l.Qty; herbPriceSum += l.AskPrice; herbPriceN++; }
            foreach (var l in s.Market.ListingsFor(world.Core.CommonHerb))
            { cherbListQty += l.Qty; cherbPriceSum += l.AskPrice; cherbPriceN++; }
        }
        FoodListingsQty.Add(foodListQty);
        ClothListingsQty.Add(clothListQty);
        PillListingsQty.Add(pillListQty);
        SpiritHerbListingsQty.Add(herbListQty);
        CommonHerbListingsQty.Add(cherbListQty);
        AvgFoodPrice.Add(foodPriceN == 0 ? 0 : (int)(foodPriceSum / foodPriceN));
        AvgClothPrice.Add(clothPriceN == 0 ? 0 : (int)(clothPriceSum / clothPriceN));
        AvgPillPrice.Add(pillPriceN == 0 ? 0 : (int)(pillPriceSum / pillPriceN));
        AvgSpiritHerbPrice.Add(herbPriceN == 0 ? 0 : (int)(herbPriceSum / herbPriceN));
        AvgCommonHerbPrice.Add(cherbPriceN == 0 ? 0 : (int)(cherbPriceSum / cherbPriceN));

        int cultCount = 0;
        int gQi=0, gFnd=0, gCor=0, gNas=0, gSpS=0, gDao=0, gImA=0, gTrI=0, gDLd=0;
        // Per-region demographic tallies. Counts every living character (including
        // mortals) by their location's region, plus realm-tier breakdowns + a
        // realm-weighted combat sum. Used by the visualization to render heatmap
        // overlays for population, cultivator density, etc.
        var rDemo = new Dictionary<int, (int total, int fnd, int core, int nas, long combat, int earthPlus, long talentSum)>();
        foreach (var c in world.LivingCharacters)
        {
            // ── Per-region demographics: ALL living characters count (mortals included) ──
            if (world.Tiles.TryGetValue(c.LocationTileId, out var tile))
            {
                int rid = tile.RegionId;
                rDemo.TryGetValue(rid, out var t);
                t.total++;
                var realm = c.Realm;
                // Cumulative combat weights match BanditrySystem.RealmCombatStrength:
                // Foundation=1, Core=30 (+29), Nascent=1000 (+970), SpiritSev=30k (+29k),
                // Dao=1M (+970k), Immortal=30M (+29M), TrueImm=1B (+970M), DaoLord=30B (+29B)
                if (realm >= EconomySim.Cultivation.CultivationRealm.FoundationEstablishment) { t.fnd++; t.combat += 1; }
                if (realm >= EconomySim.Cultivation.CultivationRealm.CoreFormation)            { t.core++; t.combat += 29; }
                if (realm >= EconomySim.Cultivation.CultivationRealm.NascentSoul)              { t.nas++; t.combat += 970; }
                if (realm >= EconomySim.Cultivation.CultivationRealm.SpiritSevering)           t.combat += 29000;
                if (realm >= EconomySim.Cultivation.CultivationRealm.DaoSeeking)               t.combat += 970000;
                if (realm >= EconomySim.Cultivation.CultivationRealm.ImmortalAscension)        t.combat += 29000000;
                if (realm >= EconomySim.Cultivation.CultivationRealm.TrueImmortal)             t.combat += 970000000L;
                if (realm >= EconomySim.Cultivation.CultivationRealm.DaoLord)                  t.combat += 29000000000L;
                // Talent tracking: count promising bloodlines (Earth tier or above) + sum
                // effective talent for "average talent" overlay computation client-side.
                if (c.TalentTier >= EconomySim.Cultivation.TalentTier.Earth) t.earthPlus++;
                t.talentSum += (long)c.EffectiveTalent();
                rDemo[rid] = t;
            }

            // ── Global cultivator counting (Qi Refining+ only) ──
            // Only count actual cultivators — characters who broke through to Qi Refining or
            // beyond. Mortal-realm chars with a talent + path are still TRYING to cultivate
            // (they consume herbs and roll for breakthrough), but they live, work, eat, and
            // breed like regular mortals. Counting them inflated the "cultivator" stat to
            // ~70% of pop when the real progressed cultivators are ~20%.
            if (c.Realm <= EconomySim.Cultivation.CultivationRealm.Mortal) continue;
            cultCount++;
            switch (c.Realm)
            {
                case EconomySim.Cultivation.CultivationRealm.QiRefining: gQi++; break;
                case EconomySim.Cultivation.CultivationRealm.FoundationEstablishment: gFnd++; break;
                case EconomySim.Cultivation.CultivationRealm.CoreFormation: gCor++; break;
                case EconomySim.Cultivation.CultivationRealm.NascentSoul: gNas++; break;
                case EconomySim.Cultivation.CultivationRealm.SpiritSevering: gSpS++; break;
                case EconomySim.Cultivation.CultivationRealm.DaoSeeking: gDao++; break;
                case EconomySim.Cultivation.CultivationRealm.ImmortalAscension: gImA++; break;
                case EconomySim.Cultivation.CultivationRealm.TrueImmortal: gTrI++; break;
                case EconomySim.Cultivation.CultivationRealm.DaoLord: gDLd++; break;
            }
        }
        TotalCultivators.Add(cultCount);
        TotalQiRefining.Add(gQi); TotalFoundation.Add(gFnd); TotalCoreFormation.Add(gCor);
        TotalNascentSoul.Add(gNas); TotalSpiritSevering.Add(gSpS); TotalDaoSeeking.Add(gDao);
        TotalImmortalAscension.Add(gImA); TotalTrueImmortal.Add(gTrI); TotalDaoLord.Add(gDLd);

        // Snapshot per-region demographics to history. Every region known to the world
        // gets an entry, even if zero people live there this year (homogeneous list lengths).
        foreach (var region in world.Regions.Values)
        {
            if (!_regionDemo.TryGetValue(region.Id, out var rhist))
                _regionDemo[region.Id] = rhist = new RegionDemoHistory();
            rDemo.TryGetValue(region.Id, out var t);
            rhist.Members.Add(t.total);
            rhist.FoundationPlus.Add(t.fnd);
            rhist.CorePlus.Add(t.core);
            rhist.NascentPlus.Add(t.nas);
            rhist.CombatWeight.Add(t.combat);
            rhist.EarthPlus.Add(t.earthPlus);
            rhist.TalentSum.Add(t.talentSum);
        }

        // Global biz counts + spirit herb stockpile + per-kind per-level distribution.
        int gFarm=0, gWeave=0, gHerb=0, gSpirit=0, gStore=0, gTradingPost=0, gCar=0, gSilver=0, gAlch=0, gSmelt=0, gMine=0, gLumb=0, gQuarry=0;
        // Level histograms — index 0 = L1 count, 1 = L2, ... 4 = L5. Anything above gets clamped to L5.
        var lFarm = new int[5]; var lWeave = new int[5]; var lHerb = new int[5]; var lSpirit = new int[5];
        var lStore = new int[5]; var lTP = new int[5]; var lCar = new int[5]; var lSilverMine = new int[5];
        var lAlch = new int[5];
        foreach (var b in world.Businesses.Values)
        {
            int lvlIdx = Math.Clamp(b.Level - 1, 0, 4);
            switch (b.Kind)
            {
                case EconomySim.Economy.BusinessKind.Farm:        gFarm++;        lFarm[lvlIdx]++;       break;
                case EconomySim.Economy.BusinessKind.Weaver:      gWeave++;       lWeave[lvlIdx]++;      break;
                case EconomySim.Economy.BusinessKind.HerbGarden:  gHerb++;        lHerb[lvlIdx]++;       break;
                case EconomySim.Economy.BusinessKind.SpiritFarm:  gSpirit++;      lSpirit[lvlIdx]++;     break;
                case EconomySim.Economy.BusinessKind.Storefront:  gStore++;       lStore[lvlIdx]++;      break;
                case EconomySim.Economy.BusinessKind.TradingPost: gTradingPost++; lTP[lvlIdx]++;         break;
                case EconomySim.Economy.BusinessKind.Caravan:     gCar++;         lCar[lvlIdx]++;        break;
                case EconomySim.Economy.BusinessKind.SilverMine:  gSilver++;      lSilverMine[lvlIdx]++; break;
                case EconomySim.Economy.BusinessKind.AlchemyShop: gAlch++;        lAlch[lvlIdx]++;       break;
                case EconomySim.Economy.BusinessKind.Smelter:     gSmelt++; break;
                case EconomySim.Economy.BusinessKind.Mine:        gMine++;  break;
                case EconomySim.Economy.BusinessKind.LumberCamp:  gLumb++;  break;
                case EconomySim.Economy.BusinessKind.Quarry:      gQuarry++;break;
            }
        }
        BizFarms.Add(gFarm); BizWeavers.Add(gWeave); BizHerbGardens.Add(gHerb);
        BizSpiritFarms.Add(gSpirit); BizStorefronts.Add(gStore); BizTradingPosts.Add(gTradingPost); BizCaravans.Add(gCar);
        BizSilverMines.Add(gSilver); BizAlchemyShops.Add(gAlch); BizSmelters.Add(gSmelt);
        BizMines.Add(gMine); BizLumberCamps.Add(gLumb); BizQuarries.Add(gQuarry);
        BizLevelsFarm.Add(lFarm); BizLevelsWeaver.Add(lWeave); BizLevelsHerbGarden.Add(lHerb);
        BizLevelsSpiritFarm.Add(lSpirit); BizLevelsAlchemyShop.Add(lAlch);
        BizLevelsStorefront.Add(lStore); BizLevelsTradingPost.Add(lTP);
        BizLevelsCaravan.Add(lCar); BizLevelsSilverMine.Add(lSilverMine);

        long totalHerbs = 0;
        foreach (var c in world.Clans.Values) totalHerbs += c.TotalOf(world.Core.SpiritHerb);
        TotalSpiritHerbsHeld.Add(totalHerbs);

        long mystHeld = 0, mystFound = 0;
        foreach (var c in world.Clans.Values)
        {
            mystHeld += c.TotalOf(world.Core.MysticalHerb);
            mystFound += c.CumulativeMysticalHerbsFound;
        }
        TotalMysticalHerbsHeld.Add(mystHeld);
        TotalMysticalHerbsFound.Add(mystFound);
        // AnnualMysticalHerbTraded is captured in the market-volume block above (now a real market good).

        // Age demographics — bucket each living character by LifeStage.
        int aInf = 0, aChild = 0, aTeen = 0, aAdo = 0, aAdult = 0, aMid = 0, aElder = 0;
        foreach (var c in world.LivingCharacters)
        {
            switch (Characters.LifeStages.FromAge(c.Age))
            {
                case Characters.LifeStage.Infant: aInf++; break;
                case Characters.LifeStage.Child: aChild++; break;
                case Characters.LifeStage.Teen: aTeen++; break;
                case Characters.LifeStage.Adolescent: aAdo++; break;
                case Characters.LifeStage.Adult: aAdult++; break;
                case Characters.LifeStage.Middle: aMid++; break;
                case Characters.LifeStage.Elder: aElder++; break;
            }
        }
        AgeInfant.Add(aInf); AgeChild.Add(aChild); AgeTeen.Add(aTeen);
        AgeAdolescent.Add(aAdo); AgeAdult.Add(aAdult); AgeMiddle.Add(aMid); AgeElder.Add(aElder);

        // Employment categorization — count ADULTS by status. Three categories, no
        // "unemployment" — foragers ARE working, just unpaid. Per-region buckets too.
        int paid = 0, family = 0, unemployed = 0, totalAdults = 0;
        var regionBuckets = new Dictionary<int, (int adults, int paid, int family, int unemployed, int totalPop)>();
        // First pass: count TOTAL pop per region (adults + children).
        foreach (var c in world.LivingCharacters)
        {
            int rid = -1;
            if (world.Tiles.TryGetValue(c.LocationTileId, out var ct)) rid = ct.RegionId;
            var rb0 = regionBuckets.GetValueOrDefault(rid);
            rb0.totalPop++;
            regionBuckets[rid] = rb0;
        }
        // Second pass: adult-only categorization (paid/family/unemployed).
        foreach (var c in world.LivingCharacters)
        {
            if (Characters.LifeStages.FromAge(c.Age) < Characters.LifeStage.Adult) continue;
            totalAdults++;
            int regionId = -1;
            if (world.Tiles.TryGetValue(c.LocationTileId, out var t)) regionId = t.RegionId;
            var rb = regionBuckets.GetValueOrDefault(regionId);
            rb.adults++;
            if (c.Job.Kind == EconomySim.Sim.JobKind.SettlementWorker)
            {
                paid++; rb.paid++;
            }
            else if (c.Job.Kind == EconomySim.Sim.JobKind.BusinessWorker
                && c.Job.BusinessId is int bid && world.Businesses.TryGetValue(bid, out var b)
                && b.OwnerClanId != c.AffiliationClanId)
            {
                paid++; rb.paid++;
            }
            else if (c.Job.Kind != EconomySim.Sim.JobKind.Idle)
            {
                family++; rb.family++;
            }
            else
            {
                unemployed++; rb.unemployed++;
            }
            regionBuckets[regionId] = rb;
        }
        AdultsTotal.Add(totalAdults);
        AdultsPaidEmployed.Add(paid);
        AdultsFamilyEmployed.Add(family);
        AdultsUnemployed.Add(unemployed);

        foreach (var region in world.Regions.Values)
        {
            if (!_regionEmployment.TryGetValue(region.Id, out var hist))
            {
                hist = new RegionEmploymentHistory { Name = region.Name };
                _regionEmployment[region.Id] = hist;
            }
            var b = regionBuckets.GetValueOrDefault(region.Id);
            hist.Years.Add(year);
            hist.Adults.Add(b.adults);
            hist.PaidEmployed.Add(b.paid);
            hist.FamilyEmployed.Add(b.family);
            hist.Unemployed.Add(b.unemployed);
            hist.TotalPop.Add(b.totalPop);

            // Aggregate per-item market flow from this region's settlements.
            long fFood = 0, fCloth = 0, fCommonHerb = 0, fHerb = 0, fPill = 0, fTotal = 0;
            foreach (var s in world.Settlements.Values)
            {
                if (!world.Tiles.TryGetValue(s.TileId, out var st)) continue;
                if (st.RegionId != region.Id) continue;
                fTotal += s.CumulativeMarketSilverFlow;
                s.CumulativeMarketSilverByItem.TryGetValue(world.Core.Food, out long v); fFood += v;
                s.CumulativeMarketSilverByItem.TryGetValue(world.Core.Cloth, out v); fCloth += v;
                s.CumulativeMarketSilverByItem.TryGetValue(world.Core.CommonHerb, out v); fCommonHerb += v;
                s.CumulativeMarketSilverByItem.TryGetValue(world.Core.SpiritHerb, out v); fHerb += v;
                s.CumulativeMarketSilverByItem.TryGetValue(world.Core.MortalPill, out v); fPill += v;
            }
            hist.FoodSilverFlow.Add(fFood);
            hist.ClothSilverFlow.Add(fCloth);
            hist.CommonHerbSilverFlow.Add(fCommonHerb);
            hist.HerbSilverFlow.Add(fHerb);
            hist.PillSilverFlow.Add(fPill);
            hist.TotalSilverFlow.Add(fTotal);
        }

        // Per-clan snapshot — one row per clan per snapshot year. Settlements & businesses
        // require iterating their dicts, so this is the most expensive part of the snapshot.
        // Reuse counts across clans by pre-grouping where possible.
        var ownedBySettCount = new Dictionary<int, int>();
        foreach (var s in world.Settlements.Values)
            if (s.OwnerClanId is int oid)
                ownedBySettCount[oid] = ownedBySettCount.GetValueOrDefault(oid) + 1;
        // The cheap global capture is done above this line. Everything below is
        // per-clan + per-settlement history, which is the expensive part. Skip it on
        // non-stride years to keep annual capture cost low.
        if (!includePerClan) return;

        CaptureHouseHistory(year, world, ownedBySettCount);

        // Aggregate biz counts per clan in one pass — break out by kind for the per-clan chart.
        var bizByOwner = new Dictionary<int, (int total, int farms, int weavers, int stores, int tradingPosts, int caravans, int silverMines, int alchemy, int spiritFarms, int herbGardens)>();
        foreach (var b in world.Businesses.Values)
        {
            var t = bizByOwner.GetValueOrDefault(b.OwnerClanId);
            t.total++;
            switch (b.Kind)
            {
                case EconomySim.Economy.BusinessKind.Farm: t.farms++; break;
                case EconomySim.Economy.BusinessKind.Weaver: t.weavers++; break;
                case EconomySim.Economy.BusinessKind.Storefront: t.stores++; break;
                case EconomySim.Economy.BusinessKind.TradingPost: t.tradingPosts++; break;
                case EconomySim.Economy.BusinessKind.Caravan: t.caravans++; break;
                case EconomySim.Economy.BusinessKind.SilverMine: t.silverMines++; break;
                case EconomySim.Economy.BusinessKind.AlchemyShop: t.alchemy++; break;
                case EconomySim.Economy.BusinessKind.SpiritFarm: t.spiritFarms++; break;
                case EconomySim.Economy.BusinessKind.HerbGarden: t.herbGardens++; break;
            }
            bizByOwner[b.OwnerClanId] = t;
        }

        foreach (var clan in world.Clans.Values)
        {
            if (!_clanHistory.TryGetValue(clan.Id, out var hist))
            {
                hist = new ClanHistory
                {
                    SurName = clan.SurName,
                    StartingRegionName = clan.StartingRegionName,
                };
                _clanHistory[clan.Id] = hist;
            }
            int members = world.CharactersOf(clan.Id).Count(m => m.IsAlive);
            var bizT = bizByOwner.GetValueOrDefault(clan.Id);
            hist.Years.Add(year);
            hist.Members.Add(members);
            hist.Silver.Add(clan.TotalCash(world.Core.Silver, world.Core.Gold));
            hist.Food.Add(clan.TotalOf(world.Core.Food));
            hist.Cloth.Add(clan.TotalOf(world.Core.Cloth));
            hist.Sentiment.Add(clan.Sentiment);
            hist.Businesses.Add(bizT.total);
            hist.Settlements.Add(ownedBySettCount.GetValueOrDefault(clan.Id));
            hist.CumTaxIn.Add(clan.CumulativeTaxRevenueSilver);
            hist.CumTaxPaid.Add(clan.CumulativeTaxPaidSilver);
            hist.CumWagesPaid.Add(clan.CumulativeWagesPaidSilver);
            hist.Farms.Add(bizT.farms);
            hist.Weavers.Add(bizT.weavers);
            hist.Storefronts.Add(bizT.stores);
            hist.TradingPosts.Add(bizT.tradingPosts);
            hist.Caravans.Add(bizT.caravans);
            hist.SilverMines.Add(bizT.silverMines);
            hist.AlchemyShops.Add(bizT.alchemy);
            hist.SpiritFarms.Add(bizT.spiritFarms);
            hist.HerbGardens.Add(bizT.herbGardens);
            hist.Pills.Add(clan.TotalOf(world.Core.MortalPill));
            hist.MortalPopChild.Add(clan.MortalPop.Child);
            hist.MortalPopAdolescent.Add(clan.MortalPop.Adolescent);
            hist.MortalPopAdult.Add(clan.MortalPop.Adult);
            hist.MortalPopElder.Add(clan.MortalPop.Elder);
            hist.MortalDeathsHunger.Add(clan.MortalDeathsHunger);
            hist.MortalDeathsOldAge.Add(clan.MortalDeathsOldAge);
            hist.MortalDeathsDisease.Add(clan.MortalDeathsDisease);
            hist.MortalDeathsViolence.Add(clan.MortalDeathsViolence);
            hist.AvgVitality.Add(clan.AvgVitality);
            hist.PillDesire.Add(clan.PillDesire);
            // Demand targets — same math as DecideTrade uses to decide whether to buy/sell.
            // Food: ~12 months stockpile = members × 12. Cloth: ~5 per member. Pills: scaled by desire.
            hist.FoodDemand.Add(members * 12);
            hist.ClothDemand.Add(members * 5);
            hist.PillDemand.Add((int)(clan.PillDesire / 10.0) + 2);
            hist.CumSpentBuying.Add(clan.CumulativeSilverSpentBuying);
            hist.CumEarnedSelling.Add(clan.CumulativeSilverEarnedSelling);
            hist.CumBusinessWagesPaid.Add(clan.CumulativeBusinessWagesPaidSilver);
            hist.CumWageIncome.Add(clan.CumulativeWageIncomeSilver);
            hist.CumSilverMined.Add(clan.CumulativeSilverMinedSilver);
            // Previously-untracked silver streams.
            hist.CumFeeShareIn.Add(clan.CumulativeSilverFromFeeShare);
            hist.CumFeePaidOut.Add(clan.CumulativeSilverPaidAsFee);
            hist.CumRentPaid.Add(clan.CumulativeRentPaid);
            hist.CumRentReceived.Add(clan.CumulativeRentReceived);
            hist.CumInherited.Add(clan.CumulativeSilverInherited);
            hist.CumConsignFeeIn.Add(clan.CumulativeSilverFromConsignFee);
            hist.CumConsignFeeOut.Add(clan.CumulativeSilverPaidAsConsignFee);
            hist.CumBanditryLootIn.Add(clan.CumulativeSilverFromBanditry);
            hist.CumBanditryLossOut.Add(clan.CumulativeSilverLostToBanditry);
            hist.CumBanditryAttempts.Add(clan.CumulativeRaidAttempts);
            hist.CombatStrength.Add(clan.CombatStrength);
            hist.CumMarketTaxIn.Add(clan.CumulativeSilverFromMarketTax);
            hist.CumMarketTaxOut.Add(clan.CumulativeSilverPaidAsMarketTax);
            hist.CumMergeIn.Add(clan.CumulativeSilverFromMerge);
            hist.CumKinGiftOut.Add(clan.CumulativeSilverGiftedToKin);
            hist.CumAssetSaleIn.Add(clan.CumulativeSilverFromAssetSale);
            hist.CumAssetBuyOut.Add(clan.CumulativeSilverSpentOnAssetBuy);
            hist.CumForeignTradeOut.Add(clan.CumulativeSilverPaidAsForeignTradeFee);
            hist.CumTributeIn.Add(clan.CumulativeTributeReceived);
            hist.CumTributeOut.Add(clan.CumulativeTributePaid);
            hist.Karma.Add(clan.Karma);
            // Per-item earned/spent — pluck each tracked item.
            clan.CumulativeSilverEarnedByItem.TryGetValue(world.Core.Food, out long ef); hist.CumEarnedFood.Add(ef);
            clan.CumulativeSilverEarnedByItem.TryGetValue(world.Core.Cloth, out long ec); hist.CumEarnedCloth.Add(ec);
            clan.CumulativeSilverEarnedByItem.TryGetValue(world.Core.CommonHerb, out long ech); hist.CumEarnedCommonHerb.Add(ech);
            clan.CumulativeSilverEarnedByItem.TryGetValue(world.Core.SpiritHerb, out long esh); hist.CumEarnedSpiritHerb.Add(esh);
            clan.CumulativeSilverEarnedByItem.TryGetValue(world.Core.MortalPill, out long emp); hist.CumEarnedMortalPill.Add(emp);
            clan.CumulativeSilverSpentByItem.TryGetValue(world.Core.Food, out long sf); hist.CumSpentFood.Add(sf);
            clan.CumulativeSilverSpentByItem.TryGetValue(world.Core.Cloth, out long sc); hist.CumSpentCloth.Add(sc);
            clan.CumulativeSilverSpentByItem.TryGetValue(world.Core.CommonHerb, out long sch); hist.CumSpentCommonHerb.Add(sch);
            clan.CumulativeSilverSpentByItem.TryGetValue(world.Core.SpiritHerb, out long ssh); hist.CumSpentSpiritHerb.Add(ssh);
            clan.CumulativeSilverSpentByItem.TryGetValue(world.Core.MortalPill, out long smp); hist.CumSpentMortalPill.Add(smp);

            // Cultivation per-clan snapshot — herb stockpile, demand, cultivator count + realm
            // distribution. Demand is annual herb want (6 per cultivator = 6-month buffer).
            hist.SpiritHerbsHeld.Add(clan.TotalOf(world.Core.SpiritHerb));
            int clanCultivators = 0;
            int rMortal=0, rQi=0, rFound=0, rCore=0, rNasc=0, rSever=0, rDao=0, rImm=0, rTrue=0, rLord=0;
            foreach (var c in world.CharactersOf(clan.Id))
            {
                // Mortal-realm chars (even with talent + path) are still functionally mortals —
                // they work, eat, breed like everyone else. Only count actual progressed
                // cultivators in CultivatorCount. Realm-by-realm breakdown still includes
                // Mortal in the realm histogram for completeness.
                if (c.Realm > EconomySim.Cultivation.CultivationRealm.Mortal) clanCultivators++;
                if (c.PrimaryPath == EconomySim.Cultivation.CultivationPath.None
                    && c.Realm == EconomySim.Cultivation.CultivationRealm.Mortal) continue;
                switch (c.Realm)
                {
                    case EconomySim.Cultivation.CultivationRealm.Mortal: rMortal++; break;
                    case EconomySim.Cultivation.CultivationRealm.QiRefining: rQi++; break;
                    case EconomySim.Cultivation.CultivationRealm.FoundationEstablishment: rFound++; break;
                    case EconomySim.Cultivation.CultivationRealm.CoreFormation: rCore++; break;
                    case EconomySim.Cultivation.CultivationRealm.NascentSoul: rNasc++; break;
                    case EconomySim.Cultivation.CultivationRealm.SpiritSevering: rSever++; break;
                    case EconomySim.Cultivation.CultivationRealm.DaoSeeking: rDao++; break;
                    case EconomySim.Cultivation.CultivationRealm.ImmortalAscension: rImm++; break;
                    case EconomySim.Cultivation.CultivationRealm.TrueImmortal: rTrue++; break;
                    case EconomySim.Cultivation.CultivationRealm.DaoLord: rLord++; break;
                }
            }
            hist.CultivatorCount.Add(clanCultivators);
            hist.SpiritHerbDemand.Add(clanCultivators * 6);
            hist.AtMortal.Add(rMortal); hist.AtQiRefining.Add(rQi);
            hist.AtFoundation.Add(rFound); hist.AtCoreFormation.Add(rCore);
            hist.AtNascentSoul.Add(rNasc); hist.AtSpiritSevering.Add(rSever);
            hist.AtDaoSeeking.Add(rDao); hist.AtImmortalAscension.Add(rImm);
            hist.AtTrueImmortal.Add(rTrue); hist.AtDaoLord.Add(rLord);

            // 7-sin snapshot for this clan this tick.
            hist.Pride.Add(clan.Pride);
            hist.Greed.Add(clan.Greed);
            hist.Lust.Add(clan.Lust);
            hist.Envy.Add(clan.Envy);
            hist.Gluttony.Add(clan.Gluttony);
            hist.Wrath.Add(clan.Wrath);
            hist.Sloth.Add(clan.Sloth);

            // Snapshot current allies + enemies (surnames) for the per-clan HTML view.
            // Rebuilt every Record() so the displayed lists track the current diplomatic state.
            hist.CurrentAllyClanNames.Clear();
            foreach (var allyId in clan.AlliedClans)
                if (world.Clans.TryGetValue(allyId, out var ally)) hist.CurrentAllyClanNames.Add(ally.SurName);
            hist.CurrentEnemyClanNames.Clear();
            foreach (var enemyId in clan.EnemyClans)
                if (world.Clans.TryGetValue(enemyId, out var enemy)) hist.CurrentEnemyClanNames.Add(enemy.SurName);

            // Settlement events — re-rendered every snapshot from the (capped 50) clan log.
            // Each entry resolves clanId/settlementId to NAMES so the UI can render directly.
            hist.SettlementEventStrings.Clear();
            foreach (var ev in clan.SettlementHistory)
                hist.SettlementEventStrings.Add(FormatSettlementEvent(world, ev, clan));
            hist.SettlementEventsDropped = clan.SettlementHistoryDropped;
        }

        // (Dissolved clans are refreshed ONCE post-sim in FinalizeDissolvedClans — not here per
        // snapshot — so their deceased NAMES can be resolved from the cold archive after it's
        // flushed. Doing it per-Record would both be redundant (dead clans don't change) and see
        // an incomplete archive.)

        // ── Per-settlement snapshot ──
        // For each settlement, capture owner / staff / market state. Single pass through
        // world.Businesses keyed by tile id collects tenant + silver-mine markers cheaply.
        var bizOnTile = new Dictionary<int, (int tenants, int silverMine)>();
        foreach (var b in world.Businesses.Values)
        {
            var t = bizOnTile.GetValueOrDefault(b.LocationTileId);
            if (b.LocationKind == EconomySim.Economy.BusinessLocationKind.LeasedSlot) t.tenants++;
            if (b.Kind == EconomySim.Economy.BusinessKind.SilverMine) t.silverMine = 1;
            bizOnTile[b.LocationTileId] = t;
        }
        foreach (var s in world.Settlements.Values)
        {
            if (!_settlementHistory.TryGetValue(s.Id, out var shist))
            {
                string regionName = "";
                if (world.Tiles.TryGetValue(s.TileId, out var stile)
                    && world.Regions.TryGetValue(stile.RegionId, out var sregion))
                    regionName = sregion.Name;
                shist = new SettlementHistory
                {
                    Name = s.Name,
                    Kind = s.Kind.ToString(),
                    RegionName = regionName,
                };
                _settlementHistory[s.Id] = shist;
            }
            shist.Years.Add(year);
            if (s.OwnerClanId is int oid && world.Clans.TryGetValue(oid, out var oclan))
            {
                shist.OwnerName.Add(oclan.SurName);
                shist.OwnerClanId.Add(oid);
            }
            else
            {
                shist.OwnerName.Add("—");
                shist.OwnerClanId.Add(-1);
            }
            shist.Governor.Add(s.GovernorCharacterId is not null ? 1 : 0);
            shist.Workers.Add(s.WorkerCharacterIds.Count);
            var tileData = bizOnTile.GetValueOrDefault(s.TileId);
            shist.TenantBiz.Add(tileData.tenants);
            shist.SilverMine.Add(tileData.silverMine);
            shist.ForagePool.Add(s.ForagePool);
            shist.ForageCapacity.Add(s.ForageCapacity);
            // Market listings + avg price for all 5 tracked goods at this settlement.
            int sFoodQty = 0, sClothQty = 0, sPillQty = 0, sHerbQty = 0, sCHerbQty = 0;
            long sFoodPriceSum = 0, sClothPriceSum = 0, sPillPriceSum = 0, sHerbPriceSum = 0, sCHerbPriceSum = 0;
            int sFoodN = 0, sClothN = 0, sPillN = 0, sHerbN = 0, sCHerbN = 0;
            // Bucketed lookups per settlement (same speedup as the global snapshot above).
            foreach (var l in s.Market.ListingsFor(world.Core.Food))
            { sFoodQty += l.Qty; sFoodPriceSum += l.AskPrice; sFoodN++; }
            foreach (var l in s.Market.ListingsFor(world.Core.Cloth))
            { sClothQty += l.Qty; sClothPriceSum += l.AskPrice; sClothN++; }
            foreach (var l in s.Market.ListingsFor(world.Core.MortalPill))
            { sPillQty += l.Qty; sPillPriceSum += l.AskPrice; sPillN++; }
            foreach (var l in s.Market.ListingsFor(world.Core.SpiritHerb))
            { sHerbQty += l.Qty; sHerbPriceSum += l.AskPrice; sHerbN++; }
            foreach (var l in s.Market.ListingsFor(world.Core.CommonHerb))
            { sCHerbQty += l.Qty; sCHerbPriceSum += l.AskPrice; sCHerbN++; }
            shist.FoodMarketQty.Add(sFoodQty);
            shist.AvgFoodPrice.Add(sFoodN == 0 ? 0 : (int)(sFoodPriceSum / sFoodN));
            shist.ClothMarketQty.Add(sClothQty);
            shist.AvgClothPrice.Add(sClothN == 0 ? 0 : (int)(sClothPriceSum / sClothN));
            shist.PillMarketQty.Add(sPillQty);
            shist.AvgPillPrice.Add(sPillN == 0 ? 0 : (int)(sPillPriceSum / sPillN));
            shist.HerbMarketQty.Add(sHerbQty);
            shist.AvgHerbPrice.Add(sHerbN == 0 ? 0 : (int)(sHerbPriceSum / sHerbN));
            shist.CommonHerbMarketQty.Add(sCHerbQty);
            shist.AvgCommonHerbPrice.Add(sCHerbN == 0 ? 0 : (int)(sCHerbPriceSum / sCHerbN));
            shist.CumMarketSilverFlow.Add(s.CumulativeMarketSilverFlow);

            // Snapshot current ally names (overwrites). DefenderAllyClanIds lists up to 4 clan
            // IDs from the most recent purchase; resolve to surnames for display. Skip dissolved
            // clans so the list reflects who would actually show up to defend.
            shist.CurrentAllyNames.Clear();
            foreach (var allyId in s.DefenderAllyClanIds)
            {
                if (!world.Clans.TryGetValue(allyId, out var ally) || ally.DissolvedDay.HasValue) continue;
                shist.CurrentAllyNames.Add(ally.SurName);
            }
        }

        // After all settlements processed, rebuild the OwnershipHistoryStrings — collapse the
        // per-year OwnerName arrays into "Y0-Y127: Unowned" type spans. Cheap O(n) pass.
        foreach (var shist in _settlementHistory.Values)
        {
            shist.OwnershipHistoryStrings.Clear();
            if (shist.Years.Count == 0) continue;
            int spanStart = 0;
            for (int i = 1; i <= shist.Years.Count; i++)
            {
                bool transition = i == shist.Years.Count || shist.OwnerName[i] != shist.OwnerName[spanStart];
                if (!transition) continue;
                int startYear = shist.Years[spanStart];
                int endYear = shist.Years[i - 1];
                string label = shist.OwnerName[spanStart] == "—" ? "Unowned" : $"{shist.OwnerName[spanStart]} clan";
                int duration = endYear - startYear + 1;
                shist.OwnershipHistoryStrings.Add($"Y{startYear}-Y{endYear}: {label} ({duration}y)");
                spanStart = i;
            }
        }
    }

    /// <summary>Pre-render a SettlementEvent for HTML display, resolving clan + settlement IDs
    /// to readable names. Format kept compact: "Y427 Bought Crimson Hollow — Liu clan (480Ks)".
    /// For conquest events (won/lost/defended/failed), appends "; defenders: ally1, ally2" if the
    /// event has a PartyClanIds list with living members.</summary>
    /// <summary>Post-sim, post-archive-flush pass that renders each DISSOLVED clan's event log,
    /// resolving talent NAMES from the cold DissolvedClanArchive (their in-memory DeceasedMembers
    /// were cleared on retirement to fix the heap leak). Call ONCE after the archive is flushed and
    /// BEFORE WriteHtml/WriteJson. If the archive is missing/unreadable, falls back gracefully to
    /// "anonymous talent" names (no crash).</summary>
    public void FinalizeDissolvedClans(GameWorld world, string dissolvedArchivePath)
    {
        // Load archived deceased rosters keyed by clan id, for name resolution.
        var byClan = new Dictionary<int, List<EconomySim.Characters.DeceasedStub>>();
        try
        {
            foreach (var rec in EconomySim.Sim.DissolvedClanArchive.ReadAll(dissolvedArchivePath))
                byClan[rec.Id] = rec.Deceased;
        }
        catch { /* missing/torn archive — proceed without name resolution */ }

        foreach (var (clanId, dead) in world.DissolvedClans)
        {
            if (!_clanHistory.TryGetValue(clanId, out var hist)) continue;
            byClan.TryGetValue(clanId, out var archivedDeceased);
            hist.SettlementEventStrings.Clear();
            foreach (var ev in dead.SettlementHistory)
                hist.SettlementEventStrings.Add(FormatSettlementEvent(world, ev, dead, archivedDeceased));
            hist.SettlementEventsDropped = dead.SettlementHistoryDropped;
        }
    }

    private static string FormatSettlementEvent(GameWorld world, EconomySim.Clans.SettlementEvent ev, Clan? loggingClan = null,
        IReadOnlyList<EconomySim.Characters.DeceasedStub>? deceasedOverride = null)
    {
        string settName = world.Settlements.TryGetValue(ev.SettlementId, out var st) ? st.Name : $"#{ev.SettlementId}";
        // Look in both Clans + DissolvedClans — counterparty may have died out by now and the
        // event log would otherwise lose their historical name.
        string cpName = "";
        if (ev.CounterpartyClanId is int cpId && world.GetAnyClan(cpId) is Clan cp)
            cpName = $"{cp.SurName} (id {cp.Id})";
        string kindLabel = ev.Kind switch
        {
            EconomySim.Clans.SettlementEventKind.FirstClaim => "First-claimed",
            EconomySim.Clans.SettlementEventKind.Bought => "Bought",
            EconomySim.Clans.SettlementEventKind.Sold => "Sold",
            EconomySim.Clans.SettlementEventKind.Conquered => "CONQUERED",
            EconomySim.Clans.SettlementEventKind.LostToConquest => "LOST to conquest of",
            EconomySim.Clans.SettlementEventKind.DefendedFromConquest => "Defended",
            EconomySim.Clans.SettlementEventKind.FailedConquest => "Failed conquest of",
            EconomySim.Clans.SettlementEventKind.AbsorbedClan => "ABSORBED",
            EconomySim.Clans.SettlementEventKind.MergedAway => "MERGED INTO",
            EconomySim.Clans.SettlementEventKind.RaidedSettlement => "raided",
            EconomySim.Clans.SettlementEventKind.RaidedByBandits => "RAIDED by",
            EconomySim.Clans.SettlementEventKind.DefendedFromRaid => "Repelled raid by",
            EconomySim.Clans.SettlementEventKind.FailedRaid => "Failed raid on",
            EconomySim.Clans.SettlementEventKind.PlagueOutbreak => "PLAGUE at",
            EconomySim.Clans.SettlementEventKind.TalentDiscovered => "TALENT DISCOVERED at",
            // Deprecated — kept so old saves still render (no longer emitted by current code):
            EconomySim.Clans.SettlementEventKind.AlliedDefenseWon => "[old] Defended ally",
            EconomySim.Clans.SettlementEventKind.AlliedDefenseLost => "[old] Failed ally defense",
            _ => ev.Kind.ToString(),
        };

        // For clan-level merge events, the settlement field is just metadata (which settlement
        // came along if any). Format these differently so the focus is on the clan, not a place.
        if (ev.Kind == EconomySim.Clans.SettlementEventKind.AbsorbedClan
            || ev.Kind == EconomySim.Clans.SettlementEventKind.MergedAway)
        {
            string s2 = $"Y{ev.Year} {kindLabel} {cpName} clan";
            if (ev.Amount > 0) s2 += $" ({ev.Amount:N0} members)";
            if (world.Settlements.TryGetValue(ev.SettlementId, out var withSett))
                s2 += $" — incl. {withSett.Name}";
            return s2;
        }

        // TalentDiscovered: decode Amount (TalentTier << 16 | BaseTalent) into readable form.
        if (ev.Kind == EconomySim.Clans.SettlementEventKind.TalentDiscovered)
        {
            int tierInt = (int)(ev.Amount >> 16);
            int baseT = (int)(ev.Amount & 0xFFFF);
            string tierName = tierInt switch { 0 => "Mortal", 1 => "Earth", 2 => "Heaven", 3 => "Immortal", 4 => "Saint", 5 => "Divine", _ => "?" };
            string charName = "an anonymous talent";
            if (ev.CounterpartyClanId is int charId)
            {
                // Live character first.
                if (world.Characters.TryGetValue(charId, out var charObj))
                {
                    charName = charObj.FullName;
                }
                // Talents materialize then often die from tribulation, plague (pre-Foundation),
                // or old age — once they're gone, world.Characters drops the record. Their name
                // lives on in the clan's deceased roster: in-memory DeceasedMembers for a LIVING
                // clan, or (for a dissolved clan, whose roster was cleared to fix the heap leak)
                // the archived roster passed in as deceasedOverride from FinalizeDissolvedClans.
                else
                {
                    var deceased = deceasedOverride ?? loggingClan?.DeceasedMembers;
                    if (deceased is not null)
                        foreach (var ds in deceased)
                            if (ds.Id == charId) { charName = ds.FullName; break; }
                }
            }
            return $"Y{ev.Year} TALENT — {charName} ({tierName}, base {baseT}) emerged at {settName}";
        }

        string s = $"Y{ev.Year} {kindLabel} {settName}";
        if (cpName.Length > 0)
        {
            // For conquest events, counterparty is the OTHER side (attacker for the owner;
            // owner for the attacker). Use "vs" so the log reads naturally either way.
            bool isConquest = ev.Kind == EconomySim.Clans.SettlementEventKind.Conquered
                || ev.Kind == EconomySim.Clans.SettlementEventKind.LostToConquest
                || ev.Kind == EconomySim.Clans.SettlementEventKind.DefendedFromConquest
                || ev.Kind == EconomySim.Clans.SettlementEventKind.FailedConquest;
            s += isConquest ? $" vs {cpName} clan" : $" — {cpName} clan";
        }
        if (ev.Amount > 0) s += $" ({ev.Amount.ToString("N0")}s)";
        if (ev.CultivatorsLost > 0) s += $" — {ev.CultivatorsLost} cultivators lost";

        // Coalition list — for attacker-perspective events (the actor was the aggressor),
        // these are the ATTACKING allies. For defender-perspective events, they're the
        // defending allies. Same field stores both; the label switches by event kind.
        if (ev.PartyClanIds is not null && ev.PartyClanIds.Count > 0)
        {
            var allyNames = new List<string>(ev.PartyClanIds.Count);
            foreach (var aid in ev.PartyClanIds)
            {
                if (world.GetAnyClan(aid) is not Clan ac) continue;
                allyNames.Add($"{ac.SurName} (id {ac.Id})");
            }
            if (allyNames.Count > 0)
            {
                bool attackerSide = ev.Kind == EconomySim.Clans.SettlementEventKind.Conquered
                    || ev.Kind == EconomySim.Clans.SettlementEventKind.FailedConquest
                    || ev.Kind == EconomySim.Clans.SettlementEventKind.RaidedSettlement
                    || ev.Kind == EconomySim.Clans.SettlementEventKind.FailedRaid;
                string label = attackerSide ? "attackers" : "defenders";
                s += $"; {label}: {string.Join(", ", allyNames)}";
            }
        }
        return s;
    }

    /// <summary>Test rig calls this after the run with the cumulative per-system and per-phase
    /// timings, plus the per-window arrays. Drives the Performance tab.</summary>
    public void SetPerfData(
        Dictionary<string, double> systemTimings,
        Dictionary<string, double> subPhaseTimings,
        List<(int Start, int End, double Seconds)> periodTimings,
        List<(int Start, int End, Dictionary<string, double> PhaseDeltas)> perWindowPhases)
    {
        _systemTimings = systemTimings;
        _subPhaseTimings = subPhaseTimings;
        _periodTimings.Clear(); _periodTimings.AddRange(periodTimings);
        _perWindowPhases.Clear(); _perWindowPhases.AddRange(perWindowPhases);
    }

    /// <summary>Write a JSON sidecar with all chart data. Consumed by the standalone viewer
    /// (viewer/EconomyViewer.csproj) so long runs (e.g. 10K years) don't have to be rendered
    /// in a browser. Schema is intentionally close to the JS object literals embedded in the
    /// HTML — viewer parses with typed records matching these field names.</summary>
    public void WriteJson(string path)
    {
        // Use compact serialization (no indentation) to keep large reports small.
        // For a 1000y run with ~150 clans this produces ~30MB JSON; for 10K it's ~300MB.
        var opts = new JsonSerializerOptions { WriteIndented = false };

        var global = new Dictionary<string, object>
        {
            ["Years"] = Years,
            ["Population"] = Population,
            ["LivingFamilies"] = LivingFamilies,
            ["Couples"] = Couples,
            ["NewBirths"] = NewBirths,
            ["NewDeathsHunger"] = NewDeathsHunger,
            ["NewDeathsOldAge"] = NewDeathsOldAge,
            ["NewDeathsDisease"] = NewDeathsDisease,
            ["AvgHunger"] = AvgHunger,
            ["TotalFood"] = TotalFood,
            ["TotalCloth"] = TotalCloth,
            ["TotalSilver"] = TotalSilver,
            ["Businesses"] = Businesses,
            ["CrossClanHires"] = CrossClanHires,
            ["OwnedSettlements"] = OwnedSettlements,
            ["Listings"] = Listings,
            ["FoodListingsQty"] = FoodListingsQty,
            ["ClothListingsQty"] = ClothListingsQty,
            ["PillListingsQty"] = PillListingsQty,
            ["SpiritHerbListingsQty"] = SpiritHerbListingsQty,
            ["CommonHerbListingsQty"] = CommonHerbListingsQty,
            ["AvgFoodPrice"] = AvgFoodPrice,
            ["AvgClothPrice"] = AvgClothPrice,
            ["AvgPillPrice"] = AvgPillPrice,
            ["AvgSpiritHerbPrice"] = AvgSpiritHerbPrice,
            ["AvgCommonHerbPrice"] = AvgCommonHerbPrice,
            ["TotalCultivators"] = TotalCultivators,
            ["TotalSpiritHerbsHeld"] = TotalSpiritHerbsHeld,
            ["TotalMysticalHerbsHeld"] = TotalMysticalHerbsHeld,
            ["TotalMysticalHerbsFound"] = TotalMysticalHerbsFound,
            ["AnnualMysticalHerbTraded"] = AnnualMysticalHerbTraded,
            ["AnnualFirstClaims"] = AnnualFirstClaims,
            ["AnnualResales"] = AnnualResales,
            ["AnnualConquests"] = AnnualConquests,
            ["CumulativeFirstClaims"] = CumulativeFirstClaims,
            ["CumulativeResales"] = CumulativeResales,
            ["CumulativeConquests"] = CumulativeConquests,
            ["AnnualFoodTraded"] = AnnualFoodTraded,
            ["AnnualClothTraded"] = AnnualClothTraded,
            ["AnnualPillTraded"] = AnnualPillTraded,
            ["AnnualSpiritHerbTraded"] = AnnualSpiritHerbTraded,
            ["AnnualCommonHerbTraded"] = AnnualCommonHerbTraded,
            ["CumAlliancesFormed"] = CumAlliancesFormed,
            ["CumAlliancesBroken"] = CumAlliancesBroken,
            ["CumEnemiesDeclared"] = CumEnemiesDeclared,
            ["CumEnemiesResolved"] = CumEnemiesResolved,
            ["CumDecisionTicksFired"] = CumDecisionTicksFired,
            ["CurrentAllyPairs"] = CurrentAllyPairs,
            ["CurrentEnemyPairs"] = CurrentEnemyPairs,
            ["AvgPride"] = AvgPride,
            ["AvgGreed"] = AvgGreed,
            ["AvgLust"] = AvgLust,
            ["AvgEnvy"] = AvgEnvy,
            ["AvgGluttony"] = AvgGluttony,
            ["AvgWrath"] = AvgWrath,
            ["AvgSloth"] = AvgSloth,
        };

        var clans = new Dictionary<string, object>();
        foreach (var (id, h) in _clanHistory)
        {
            // Pull live-world political fields (HouseId, ParentClanId) since they're set
            // outside ClanHistory snapshots. They reflect end-of-sim state, not time-series.
            int? liveHouseId = null;
            int? liveParentClanId = null;
            if (_finalWorld is not null && _finalWorld.GetAnyClan(id) is Clan liveClan)
            {
                liveHouseId = liveClan.HouseId;
                liveParentClanId = liveClan.ParentClanId;
            }

            clans[id.ToString()] = new Dictionary<string, object>
            {
                ["Surname"] = h.SurName,
                ["StartingRegionName"] = h.StartingRegionName,
                ["HouseId"] = (object?)liveHouseId ?? "",
                ["ParentClanId"] = (object?)liveParentClanId ?? "",
                ["Years"] = h.Years,
                ["Members"] = h.Members,
                ["Silver"] = h.Silver,
                ["Food"] = h.Food,
                ["Cloth"] = h.Cloth,
                ["Sentiment"] = h.Sentiment,
                ["Businesses"] = h.Businesses,
                ["Settlements"] = h.Settlements,
                ["FoodDemand"] = h.FoodDemand,
                ["ClothDemand"] = h.ClothDemand,
                ["PillDemand"] = h.PillDemand,
                ["Pills"] = h.Pills,
                ["MortalPopChild"] = h.MortalPopChild,
                ["MortalPopAdolescent"] = h.MortalPopAdolescent,
                ["MortalPopAdult"] = h.MortalPopAdult,
                ["MortalPopElder"] = h.MortalPopElder,
                ["MortalDeathsHunger"] = h.MortalDeathsHunger,
                ["MortalDeathsOldAge"] = h.MortalDeathsOldAge,
                ["MortalDeathsDisease"] = h.MortalDeathsDisease,
                ["MortalDeathsViolence"] = h.MortalDeathsViolence,
                ["AvgVitality"] = h.AvgVitality,
                ["PillDesire"] = h.PillDesire,
                ["Karma"] = h.Karma,
                ["Farms"] = h.Farms,
                ["Weavers"] = h.Weavers,
                ["Storefronts"] = h.Storefronts,
                ["TradingPosts"] = h.TradingPosts,
                ["Caravans"] = h.Caravans,
                ["SilverMines"] = h.SilverMines,
                ["AlchemyShops"] = h.AlchemyShops,
                ["SpiritFarms"] = h.SpiritFarms,
                ["HerbGardens"] = h.HerbGardens,
                ["CumTaxIn"] = h.CumTaxIn,
                ["CumTaxPaid"] = h.CumTaxPaid,
                ["CumWagesPaid"] = h.CumWagesPaid,
                ["CumSpentBuying"] = h.CumSpentBuying,
                ["CumEarnedSelling"] = h.CumEarnedSelling,
                ["CumBusinessWagesPaid"] = h.CumBusinessWagesPaid,
                ["CumWageIncome"] = h.CumWageIncome,
                ["CumSilverMined"] = h.CumSilverMined,
                ["CumFeeShareIn"] = h.CumFeeShareIn,
                ["CumFeePaidOut"] = h.CumFeePaidOut,
                ["CumRentPaid"] = h.CumRentPaid,
                ["CumRentReceived"] = h.CumRentReceived,
                ["CumInherited"] = h.CumInherited,
                ["CumConsignFeeIn"] = h.CumConsignFeeIn,
                ["CumConsignFeeOut"] = h.CumConsignFeeOut,
                ["CumMarketTaxIn"] = h.CumMarketTaxIn,
                ["CumMarketTaxOut"] = h.CumMarketTaxOut,
                ["CumMergeIn"] = h.CumMergeIn,
                ["CumKinGiftOut"] = h.CumKinGiftOut,
                ["CumAssetSaleIn"] = h.CumAssetSaleIn,
                ["CumAssetBuyOut"] = h.CumAssetBuyOut,
                ["CumForeignTradeOut"] = h.CumForeignTradeOut,
                ["CumTributeIn"] = h.CumTributeIn,
                ["CumTributeOut"] = h.CumTributeOut,
                ["CumBanditryLootIn"] = h.CumBanditryLootIn,
                ["CumBanditryLossOut"] = h.CumBanditryLossOut,
                ["CumBanditryAttempts"] = h.CumBanditryAttempts,
                ["CombatStrength"] = h.CombatStrength,
                ["CumEarnedFood"] = h.CumEarnedFood,
                ["CumEarnedCloth"] = h.CumEarnedCloth,
                ["CumEarnedCommonHerb"] = h.CumEarnedCommonHerb,
                ["CumEarnedSpiritHerb"] = h.CumEarnedSpiritHerb,
                ["CumEarnedMortalPill"] = h.CumEarnedMortalPill,
                ["CumSpentFood"] = h.CumSpentFood,
                ["CumSpentCloth"] = h.CumSpentCloth,
                ["CumSpentCommonHerb"] = h.CumSpentCommonHerb,
                ["CumSpentSpiritHerb"] = h.CumSpentSpiritHerb,
                ["CumSpentMortalPill"] = h.CumSpentMortalPill,
                ["SpiritHerbsHeld"] = h.SpiritHerbsHeld,
                ["SpiritHerbDemand"] = h.SpiritHerbDemand,
                ["CultivatorCount"] = h.CultivatorCount,
                ["AtMortal"] = h.AtMortal,
                ["AtQiRefining"] = h.AtQiRefining,
                ["AtFoundation"] = h.AtFoundation,
                ["AtCoreFormation"] = h.AtCoreFormation,
                ["AtNascentSoul"] = h.AtNascentSoul,
                ["AtSpiritSevering"] = h.AtSpiritSevering,
                ["AtDaoSeeking"] = h.AtDaoSeeking,
                ["AtImmortalAscension"] = h.AtImmortalAscension,
                ["AtTrueImmortal"] = h.AtTrueImmortal,
                ["AtDaoLord"] = h.AtDaoLord,
                ["Pride"] = h.Pride,
                ["Greed"] = h.Greed,
                ["Lust"] = h.Lust,
                ["Envy"] = h.Envy,
                ["Gluttony"] = h.Gluttony,
                ["Wrath"] = h.Wrath,
                ["Sloth"] = h.Sloth,
                ["SettlementEvents"] = h.SettlementEventStrings,
                ["SettlementEventsDropped"] = h.SettlementEventsDropped,
            };
        }

        var settlements = new Dictionary<string, object>();
        foreach (var (id, s) in _settlementHistory)
        {
            settlements[id.ToString()] = new Dictionary<string, object>
            {
                ["Name"] = s.Name,
                ["Kind"] = s.Kind,
                ["RegionName"] = s.RegionName,
                ["Years"] = s.Years,
                ["OwnerName"] = s.OwnerName,
                ["OwnerClanId"] = s.OwnerClanId,
                ["Governor"] = s.Governor,
                ["Workers"] = s.Workers,
                ["TenantBiz"] = s.TenantBiz,
                ["SilverMine"] = s.SilverMine,
                ["ForagePool"] = s.ForagePool,
                ["ForageCapacity"] = s.ForageCapacity,
                ["FoodMarketQty"] = s.FoodMarketQty,
                ["AvgFoodPrice"] = s.AvgFoodPrice,
                ["ClothMarketQty"] = s.ClothMarketQty,
                ["AvgClothPrice"] = s.AvgClothPrice,
                ["PillMarketQty"] = s.PillMarketQty,
                ["AvgPillPrice"] = s.AvgPillPrice,
                ["HerbMarketQty"] = s.HerbMarketQty,
                ["AvgHerbPrice"] = s.AvgHerbPrice,
                ["CommonHerbMarketQty"] = s.CommonHerbMarketQty,
                ["AvgCommonHerbPrice"] = s.AvgCommonHerbPrice,
                ["CumMarketSilverFlow"] = s.CumMarketSilverFlow,
                ["OwnershipHistory"] = s.OwnershipHistoryStrings,
                ["CurrentAllyNames"] = s.CurrentAllyNames,
            };
        }

        var perf = new Dictionary<string, object>
        {
            ["SystemTimings"] = _systemTimings,
            ["SubPhaseTimings"] = _subPhaseTimings,
            ["PeriodTimings"] = _periodTimings.Select(p => new { p.Start, p.End, p.Seconds }).ToList(),
            ["PerWindowPhases"] = _perWindowPhases.Select(w => new
            {
                w.Start, w.End,
                PhaseDeltas = w.PhaseDeltas,
            }).ToList(),
        };

        var regions = new Dictionary<string, object>();
        foreach (var r in _regions)
        {
            regions[r.Id.ToString()] = new Dictionary<string, object>
            {
                ["Name"] = r.Name,
                ["Theme"] = r.Theme,
                ["TilesTotal"] = r.TilesTotal,
                ["FarmableTiles"] = r.FarmableTiles,
                ["ForestTiles"] = r.ForestTiles,
                ["MountainTiles"] = r.MountainTiles,
                ["CoastTiles"] = r.CoastTiles,
                ["SpiritHerbNodes"] = r.SpiritHerbNodes,
                ["OreVeinNodes"] = r.OreVeinNodes,
                ["Settlements"] = r.Settlements,
                ["StartingClans"] = r.StartingClans,
            };
        }

        // Houses — political coalitions of Clans (active + dissolved). Scalar state is the
        // end-of-sim snapshot; "History" is the per-snapshot time-series (vassal/branch counts,
        // combat, settlements, tribute) captured throughout the House's active life.
        var houses = new Dictionary<string, object>();
        if (_finalWorld is not null)
        {
            Dictionary<string, object> HouseObj(int id, EconomySim.Clans.House h, object dissolvedDay)
            {
                var obj = new Dictionary<string, object>
                {
                    ["Name"] = h.Name,
                    ["RulingClanId"] = h.RulingClanId,
                    // Report-axis (post-warmup) founded year, matching History.Years below.
                    ["FoundedYear"] = System.Math.Max(0, h.FoundedYear - ClockYearAtReportStart),
                    ["Inheritance"] = h.Inheritance.ToString(),
                    ["BranchClanIds"] = h.BranchClanIds,
                    ["VassalClanIds"] = h.VassalClanIds,
                    ["VassalOrigins"] = h.VassalOrigins.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value.ToString()),
                    ["DissolvedDay"] = dissolvedDay,
                };
                if (_houseHistory.TryGetValue(id, out var hh))
                    obj["History"] = new Dictionary<string, object>
                    {
                        ["Years"] = hh.Years,
                        ["RulingClanId"] = hh.RulingClanId,
                        ["BranchCount"] = hh.BranchCount,
                        ["VassalCount"] = hh.VassalCount,
                        ["MemberClans"] = hh.MemberClans,
                        ["Combat"] = hh.Combat,
                        ["Settlements"] = hh.Settlements,
                        ["CumTribute"] = hh.CumTribute,
                    };
                return obj;
            }
            foreach (var (id, h) in _finalWorld.Houses)
                houses[id.ToString()] = HouseObj(id, h, (object?)h.DissolvedDay ?? "");
            foreach (var (id, h) in _finalWorld.DissolvedHouses)
                houses[id.ToString()] = HouseObj(id, h, h.DissolvedDay ?? 0);
        }

        var root = new Dictionary<string, object>
        {
            ["Global"] = global,
            ["Clans"] = clans,
            ["Settlements"] = settlements,
            ["Regions"] = regions,
            ["Houses"] = houses,
            ["Perf"] = perf,
        };

        using var fs = File.Create(path);
        JsonSerializer.Serialize(fs, root, opts);
    }

    /// <summary>HTML emit stride — only every Nth year is included in the HTML's embedded JS
    /// arrays so browsers can render the resulting file. Chosen to target ~200 data points per
    /// chart regardless of sim length: 1000y → stride 5, 10000y → stride 50, 50000y → stride
    /// 250. JSON export is unaffected (viewer uses full annual data).</summary>
    private int HtmlStride => Math.Max(1, Years.Count / 200);

    /// <summary>Downsample a list to every Nth element (returns a new list). Used to thin
    /// HTML chart data so big runs stay openable in a browser.</summary>
    private static List<T> DownsampleList<T>(IList<T> source, int stride)
    {
        if (stride <= 1) return source.ToList();
        var result = new List<T>(source.Count / stride + 1);
        for (int i = 0; i < source.Count; i += stride) result.Add(source[i]);
        return result;
    }

    /// <summary>Same as DownsampleList but returns the projected string already joined for
    /// embedding in a JS array literal.</summary>
    private static string JoinStrided<T>(IList<T> source, int stride)
        => string.Join(",", DownsampleList(source, stride));

    private static string JoinStridedFmt<T>(IList<T> source, int stride, Func<T, string> fmt)
        => string.Join(",", DownsampleList(source, stride).Select(fmt));

    public void WriteHtml(string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!doctype html><html><head><meta charset=\"utf-8\">");
        sb.AppendLine("<title>Economy Sim - Long-Run Report</title>");
        sb.AppendLine("<script src=\"https://cdn.jsdelivr.net/npm/chart.js\"></script>");
        sb.AppendLine("<style>");
        sb.AppendLine("*{box-sizing:border-box}");
        sb.AppendLine("body{font-family:system-ui,sans-serif;background:#14141a;color:#ddd;margin:0;padding:14px 20px;max-width:1700px;margin-inline:auto}");
        sb.AppendLine("h1{color:#9bd;margin:4px 0 12px;font-size:20px;font-weight:500}");
        sb.AppendLine("h2{color:#8ad;margin:20px 0 8px;border-bottom:1px solid #2a2a35;padding-bottom:4px;font-size:14px;font-weight:500;cursor:pointer;display:flex;align-items:center;justify-content:space-between;user-select:none}");
        sb.AppendLine("h2:hover{color:#9bd}");
        sb.AppendLine("h2::after{content:\"▼\";font-size:10px;color:#666;margin-left:8px;transition:transform .15s}");
        sb.AppendLine("h2.collapsed::after{transform:rotate(-90deg)}");
        sb.AppendLine(".tabs{display:flex;gap:2px;border-bottom:2px solid #2a2a35;margin-top:8px;position:sticky;top:0;background:#14141a;z-index:20;padding-top:4px}");
        sb.AppendLine(".tab-btn{background:#1f1f2a;color:#aaa;border:none;padding:8px 20px;cursor:pointer;font-size:13px;border-radius:4px 4px 0 0;border-bottom:2px solid transparent}");
        sb.AppendLine(".tab-btn:hover{background:#2a2a3a;color:#ddd}");
        sb.AppendLine(".tab-btn.active{background:#2a2a3a;color:#fff;border-bottom-color:#8af}");
        sb.AppendLine(".tab-content{display:none;padding-top:12px}");
        sb.AppendLine(".tab-content.active{display:block}");
        sb.AppendLine(".grid{display:grid;grid-template-columns:repeat(3,1fr);gap:8px}");
        sb.AppendLine(".grid-2{display:grid;grid-template-columns:1fr 1fr;gap:8px}");
        sb.AppendLine("@media (max-width:1200px){.grid{grid-template-columns:repeat(2,1fr)}}");
        sb.AppendLine(".chart{background:#1c1c25;padding:6px 8px;border-radius:4px;border:1px solid #25252e;position:relative}");
        sb.AppendLine(".chart canvas{max-height:190px}");
        // Expand button — appears on hover at top-right of each chart, opens the chart in a modal.
        sb.AppendLine(".chart-expand-btn{position:absolute;top:6px;right:8px;background:#2a2a35;border:1px solid #444;color:#bbb;padding:2px 8px;border-radius:3px;cursor:pointer;font-size:11px;opacity:0;transition:opacity .12s;z-index:5}");
        sb.AppendLine(".chart:hover .chart-expand-btn{opacity:1}");
        sb.AppendLine(".chart-expand-btn:hover{background:#3a3a48;color:#fff;border-color:#666}");
        // Modal overlay — fills the screen, holds an enlarged chart with full legend visible.
        sb.AppendLine(".chart-modal{display:none;position:fixed;inset:0;background:rgba(0,0,0,.85);z-index:100;padding:30px}");
        sb.AppendLine(".chart-modal.active{display:flex;flex-direction:column}");
        sb.AppendLine(".chart-modal-content{flex:1;background:#1c1c25;border-radius:8px;padding:24px 28px;display:flex;flex-direction:column;position:relative;border:1px solid #2a2a35;overflow:hidden}");
        sb.AppendLine(".chart-modal-content canvas{flex:1;max-height:none!important;width:100%!important;height:100%!important}");
        sb.AppendLine(".chart-modal-close{position:absolute;top:14px;right:18px;background:#c44;border:none;color:#fff;padding:8px 16px;border-radius:4px;cursor:pointer;font-size:14px;font-weight:600;z-index:101}");
        sb.AppendLine(".chart-modal-close:hover{background:#e55}");
        sb.AppendLine(".note{color:#888;font-size:11px;margin:2px 0 8px;font-style:italic}");
        sb.AppendLine(".controls{background:#1c1c25;padding:10px 12px;border-radius:4px;margin-bottom:10px;display:flex;flex-wrap:wrap;gap:10px;align-items:center;position:sticky;top:42px;z-index:15;border:1px solid #25252e}");
        sb.AppendLine(".controls select,.controls input{background:#14141a;color:#ddd;border:1px solid #2a2a35;padding:4px 6px;border-radius:3px;font-size:12px}");
        sb.AppendLine(".controls label{display:inline-flex;align-items:center;gap:4px;font-size:12px;color:#bbb}");
        sb.AppendLine(".clan-summary{background:#1c1c25;padding:8px 12px;border-radius:4px;margin-bottom:10px;font-size:12px;color:#ccc;border:1px solid #25252e;line-height:1.7}");
        sb.AppendLine(".clan-summary span{display:inline-block;margin-right:12px;padding:1px 6px;background:#14141a;border-radius:3px}");
        sb.AppendLine(".clan-summary b{color:#fff}");
        sb.AppendLine(".section-body{margin-bottom:14px}");
        sb.AppendLine(".section-body.collapsed{display:none}");
        sb.AppendLine("#sett-rankings{font-size:11px;line-height:1.5;background:#1c1c25;padding:8px 12px;border-radius:4px;margin-bottom:10px;border:1px solid #25252e;color:#aaa}");
        sb.AppendLine("#sett-rankings b{color:#9bd}");
        sb.AppendLine("</style></head><body>");
        sb.AppendLine($"<h1>Economy Sim Report — {Years.Count} year window</h1>");

        // ── Tab buttons ──
        sb.AppendLine("<div class=\"tabs\">");
        sb.AppendLine("  <button class=\"tab-btn active\" onclick=\"showTab('overview')\">Overview</button>");
        sb.AppendLine("  <button class=\"tab-btn\" onclick=\"showTab('regions')\">Regions</button>");
        sb.AppendLine("  <button class=\"tab-btn\" onclick=\"showTab('clans')\">Clans</button>");
        sb.AppendLine("  <button class=\"tab-btn\" onclick=\"showTab('settlements')\">Settlements</button>");
        sb.AppendLine("  <button class=\"tab-btn\" onclick=\"showTab('biz')\">Biz</button>");
        sb.AppendLine("  <button class=\"tab-btn\" onclick=\"showTab('trade')\">Trade</button>");
        sb.AppendLine("  <button class=\"tab-btn\" onclick=\"showTab('cultivators')\">Cultivators</button>");
        sb.AppendLine("  <button class=\"tab-btn\" onclick=\"showTab('perf')\">Performance</button>");
        sb.AppendLine("</div>");

        // ── OVERVIEW TAB ──
        sb.AppendLine("<div id=\"tab-overview\" class=\"tab-content active\">");
        sb.AppendLine($"<div class=\"note\">Hover lines to see year-by-year values. Years tracked: {Years.Count}.</div>");

        AddSection(sb, "Population & Families");
        sb.AppendLine("<div class=\"grid\">");
        AddChart(sb, "pop", "Living characters", Years,
            new[] { ("Population", Population.Select(v => (double)v).ToList(), "#7bd") });
        AddChart(sb, "fams", "Surviving families & couples", Years, new[] {
            ("Living families", LivingFamilies.Select(v => (double)v).ToList(), "#fd9"),
            ("Couples",          Couples.Select(v => (double)v).ToList(),         "#bf8"),
        });
        // Age demographic breakdown — 7 life stages stacked together. Show as a single chart
        // with all stages overlaid; users can mouse over for exact counts. Useful for spotting
        // age-pyramid distortions like the "graying" of long-lived cultivator pops.
        AddChart(sb, "ages", "Population by age stage", Years, new[] {
            ("Infant (0-3)",      AgeInfant.Select(v => (double)v).ToList(),      "#fac"),
            ("Child (4-8)",       AgeChild.Select(v => (double)v).ToList(),       "#fa6"),
            ("Teen (9-12)",       AgeTeen.Select(v => (double)v).ToList(),        "#cd6"),
            ("Adolescent (13-17)",AgeAdolescent.Select(v => (double)v).ToList(),  "#7d8"),
            ("Adult (18-32)",     AgeAdult.Select(v => (double)v).ToList(),       "#7bd"),
            ("Middle (33-49)",    AgeMiddle.Select(v => (double)v).ToList(),      "#88f"),
            ("Elder (50+)",       AgeElder.Select(v => (double)v).ToList(),       "#c8d"),
        });
        sb.AppendLine("</div>");

        AddSection(sb, "Births & Deaths (per year)");
        sb.AppendLine("<div class=\"grid\">");
        AddChart(sb, "vital", "Vital events / year", Years, new[] {
            ("Births",        NewBirths.Select(v => (double)v).ToList(),        "#7d8"),
            ("Hunger deaths", NewDeathsHunger.Select(v => (double)v).ToList(),  "#e87"),
            ("Disease",       NewDeathsDisease.Select(v => (double)v).ToList(), "#c8d"),
            ("Old age",       NewDeathsOldAge.Select(v => (double)v).ToList(),  "#aaa"),
        });
        AddChart(sb, "hunger", "Average hunger across pop", Years,
            new[] { ("Avg hunger", AvgHunger, "#fa6") });
        sb.AppendLine("</div>");

        AddSection(sb, "Inventory totals (across all families)");
        sb.AppendLine("<div class=\"grid\">");
        AddChart(sb, "food", "Total food held", Years,
            new[] { ("Food", TotalFood.Select(v => (double)v).ToList(), "#cd6") });
        AddChart(sb, "cloth", "Total cloth held", Years,
            new[] { ("Cloth", TotalCloth.Select(v => (double)v).ToList(), "#88f") });
        AddChart(sb, "silver", "Total silver held", Years,
            new[] { ("Silver", TotalSilver.Select(v => (double)v).ToList(), "#dca") });
        AddChart(sb, "biz", "Businesses, hires, owned settlements", Years, new[] {
            ("Businesses",        Businesses.Select(v => (double)v).ToList(),       "#9bd"),
            ("Cross-clan hires",  CrossClanHires.Select(v => (double)v).ToList(),   "#a8a"),
            ("Owned settlements", OwnedSettlements.Select(v => (double)v).ToList(), "#fac"),
        });
        sb.AppendLine("</div>");

        // Settlement-ownership churn — sieges and resales should be RARE. A sudden spike here
        // is a useful red flag. Two views: annual events (bar chart) and lifetime cumulative
        // (line chart, monotonic). Conquest counted independently from voluntary resales so
        // we can see "demonic path" eras vs "merchant house" eras at a glance.
        int lifetimeFirstClaims = CumulativeFirstClaims.Count > 0 ? CumulativeFirstClaims[^1] : 0;
        int lifetimeResales = CumulativeResales.Count > 0 ? CumulativeResales[^1] : 0;
        int lifetimeConquests = CumulativeConquests.Count > 0 ? CumulativeConquests[^1] : 0;
        AddSection(sb, $"Settlement ownership events (lifetime: {lifetimeFirstClaims} first-claims, {lifetimeResales} resales, {lifetimeConquests} conquests)");
        sb.AppendLine("<div class=\"grid\">");
        AddChart(sb, "settEventsAnnual", "Settlement events per year", Years, new[] {
            ("First-claims (Y100+ unowned buys)", AnnualFirstClaims.Select(v => (double)v).ToList(),  "#7d8"),
            ("Resales (voluntary)",                AnnualResales.Select(v => (double)v).ToList(),     "#7bd"),
            ("Conquests (forced)",                 AnnualConquests.Select(v => (double)v).ToList(),   "#e54"),
        });
        AddChart(sb, "settEventsCum", "Settlement events cumulative", Years, new[] {
            ("First-claims", CumulativeFirstClaims.Select(v => (double)v).ToList(), "#7d8"),
            ("Resales",      CumulativeResales.Select(v => (double)v).ToList(),     "#7bd"),
            ("Conquests",    CumulativeConquests.Select(v => (double)v).ToList(),   "#e54"),
        });
        sb.AppendLine("</div>");

        AddSection(sb, "Markets");
        sb.AppendLine("<div class=\"grid\">");
        // Annual UNITS traded per item — the meaningful "market activity" metric. Listings
        // (escrow snapshot) under-counts fast-turnover goods that get bought instantly.
        AddChart(sb, "traded", "Units traded per year (real market activity)", Years, new[] {
            ("Food traded",       AnnualFoodTraded.Select(v => (double)v).ToList(),       "#cd6"),
            ("Cloth traded",      AnnualClothTraded.Select(v => (double)v).ToList(),      "#88f"),
            ("Pill traded",       AnnualPillTraded.Select(v => (double)v).ToList(),       "#fa6"),
            ("Common Herb traded",AnnualCommonHerbTraded.Select(v => (double)v).ToList(), "#bf8"),
            ("Spirit Herb traded",AnnualSpiritHerbTraded.Select(v => (double)v).ToList(), "#9fd"),
        });
        AddChart(sb, "listings", "Active listing quantities (escrow snapshot)", Years, new[] {
            ("Food listings",  FoodListingsQty.Select(v => (double)v).ToList(),  "#cd6"),
            ("Cloth listings", ClothListingsQty.Select(v => (double)v).ToList(), "#88f"),
            ("Pill listings",  PillListingsQty.Select(v => (double)v).ToList(),  "#fa6"),
            ("Common Herb listings", CommonHerbListingsQty.Select(v => (double)v).ToList(), "#bf8"),
            ("Spirit Herb listings", SpiritHerbListingsQty.Select(v => (double)v).ToList(), "#9fd"),
        });
        AddChart(sb, "prices", "Avg ask price across listings", Years, new[] {
            ("Avg food $",  AvgFoodPrice.Select(v => (double)v).ToList(),  "#cd6"),
            ("Avg cloth $", AvgClothPrice.Select(v => (double)v).ToList(), "#88f"),
            ("Avg pill $",  AvgPillPrice.Select(v => (double)v).ToList(),  "#fa6"),
            ("Avg common herb $", AvgCommonHerbPrice.Select(v => (double)v).ToList(), "#bf8"),
            ("Avg spirit herb $", AvgSpiritHerbPrice.Select(v => (double)v).ToList(), "#9fd"),
        });
        sb.AppendLine("</div>");

        AddSection(sb, "Cultivation");
        sb.AppendLine("<div class=\"note\">Earth+ talent adults are auto-assigned the Qi path and begin cultivating. Spirit herbs accelerate progress (each herb = +5). Tribulation at Peak substage: success advances realm, failure costs vitality + substage.</div>");
        sb.AppendLine("<div class=\"grid\">");
        AddChart(sb, "cult", "Total living cultivators", Years, new[] {
            ("Cultivators", TotalCultivators.Select(v => (double)v).ToList(), "#9fd"),
        });
        AddChart(sb, "globalHerbs", "Total spirit herbs held (across all clans)", Years, new[] {
            ("Herbs held", TotalSpiritHerbsHeld.Select(v => (double)v).ToList(), "#9fd"),
        });
        // Mystical herbs — rare cultivation resource; found, then kept or auto-sold for silver (not
        // market-traded). Two charts: world stock + cumulative discovered, and the silver they earn.
        AddChart(sb, "globalMystHerbs", "Mystical herbs (held now vs cumulative found)", Years, new[] {
            ("Held (world)", TotalMysticalHerbsHeld.Select(v => (double)v).ToList(), "#c9a0e0"),
            ("Found (cumulative)", TotalMysticalHerbsFound.Select(v => (double)v).ToList(), "#e0b86a"),
        });
        AddChart(sb, "globalMystTraded", "Mystical herbs traded on the market (units/yr)", Years, new[] {
            ("Traded/yr", AnnualMysticalHerbTraded.Select(v => (double)v).ToList(), "#8fce8f"),
        });
        sb.AppendLine("</div>");

        AddSection(sb, "Diplomacy (clan-to-clan relations)");
        sb.AppendLine("<div class=\"note\">Alliances are mutual pacts seeded at settlement first-claim + decision-tick promotions. Enemies are asymmetric (one-side declarations). Ally pairs is half of `sum(AlliedClans.Count)`; enemy edges is the raw sum of `sum(EnemyClans.Count)` (directional).</div>");
        sb.AppendLine("<div class=\"grid\">");
        AddChart(sb, "diploStanding", "Current ally pairs & enemy edges", Years, new[] {
            ("Ally pairs",    CurrentAllyPairs.Select(v => (double)v).ToList(),  "#7d8"),
            ("Enemy edges",   CurrentEnemyPairs.Select(v => (double)v).ToList(), "#e54"),
        });
        AddChart(sb, "diploCum", "Cumulative diplomatic events", Years, new[] {
            ("Alliances formed", CumAlliancesFormed.Select(v => (double)v).ToList(),  "#7d8"),
            ("Alliances broken", CumAlliancesBroken.Select(v => (double)v).ToList(),  "#aaa"),
            ("Enemies declared", CumEnemiesDeclared.Select(v => (double)v).ToList(),  "#e54"),
            ("Enemies resolved", CumEnemiesResolved.Select(v => (double)v).ToList(),  "#cb8"),
        });
        sb.AppendLine("</div>");

        // ── DYNASTY RANKINGS ──
        // Combat-dominant power score: log10(combat+1)*400 + settlements*20 + log10(silver+1)*5.
        // Combat reigns supreme — a clan with serious cultivators outranks one squatting on
        // dead settlements. The era selector lets you see who actually ruled at any point.
        AddSection(sb, "Greatest Dynasties (combat-dominant power score)");
        sb.AppendLine("<div class=\"note\">Score = log10(combat+1)·400 + settlements·20 + log10(silver+1)·5. Combat dominates — a clan with Nascent Soul cultivators is mathematically more powerful than one squatting on stale settlements. Pick an era to see the top 10 ruling dynasties at that point in history.</div>");
        sb.AppendLine("<div class=\"controls\">");
        sb.AppendLine("  <label>Era: <select id=\"dynasty-era\" onchange=\"renderDynastyRankings()\"></select></label>");
        sb.AppendLine("</div>");
        sb.AppendLine("<div id=\"dynasty-rankings\" class=\"clan-summary\" style=\"font-size:13px;line-height:1.7\"></div>");

        AddSection(sb, "Seven Sins (global average per year)");
        sb.AppendLine("<div class=\"note\">Each clan rolls 7 sin scores 0-100 at worldgen (Gaussian around 50, stddev 15). Drift up from acts (raids, conquests, hoarding, breakthroughs); drift down from acts of virtue (marriages, alliances, sales, sentiment recovery). Annual 1-step regression toward 50 if no events fire. All 7 averaged across living clans here — per-clan values are in each clan's section.</div>");
        sb.AppendLine("<div class=\"grid\">");
        AddChart(sb, "sinsAll", "All 7 sins overlaid", Years, new[] {
            ("Pride",    AvgPride,    "#d88"),
            ("Greed",    AvgGreed,    "#dc6"),
            ("Lust",     AvgLust,     "#c8d"),
            ("Envy",     AvgEnvy,     "#6c8"),
            ("Gluttony", AvgGluttony, "#cb8"),
            ("Wrath",    AvgWrath,    "#e54"),
            ("Sloth",    AvgSloth,    "#888"),
        });
        sb.AppendLine("</div>");

        AddSection(sb, "Businesses (count by kind, global)");
        sb.AppendLine("<div class=\"grid\">");
        AddChart(sb, "bizFood", "Food/cloth production biz", Years, new[] {
            ("Farms",       BizFarms.Select(v => (double)v).ToList(),       "#cd6"),
            ("Weavers",     BizWeavers.Select(v => (double)v).ToList(),     "#88f"),
            ("HerbGardens", BizHerbGardens.Select(v => (double)v).ToList(), "#bf8"),
            ("SpiritFarms", BizSpiritFarms.Select(v => (double)v).ToList(), "#9fd"),
        });
        AddChart(sb, "bizUrban", "Urban / settlement biz", Years, new[] {
            ("Storefronts",   BizStorefronts.Select(v => (double)v).ToList(),   "#7d8"),
            ("TradingPosts",  BizTradingPosts.Select(v => (double)v).ToList(),  "#fac"),
            ("Caravans",      BizCaravans.Select(v => (double)v).ToList(),      "#fa6"),
            ("AlchemyShops", BizAlchemyShops.Select(v => (double)v).ToList(), "#c8d"),
            ("SilverMines",  BizSilverMines.Select(v => (double)v).ToList(),  "#dca"),
        });
        AddChart(sb, "bizExtract", "Extraction biz (mining/quarrying)", Years, new[] {
            ("Mines",       BizMines.Select(v => (double)v).ToList(),       "#999"),
            ("LumberCamps", BizLumberCamps.Select(v => (double)v).ToList(), "#a86"),
            ("Quarries",    BizQuarries.Select(v => (double)v).ToList(),    "#abc"),
            ("Smelters",    BizSmelters.Select(v => (double)v).ToList(),    "#c66"),
        });
        sb.AppendLine("</div>");

        AddSection(sb, "Employment (adults)");
        sb.AppendLine("<div class=\"note\">'Unemployed' = no silver income (foragers + idle). 'Family labor' = own-clan biz work, productive but unpaid. 'Paid' = cross-clan + settlement workers earning wages.</div>");
        sb.AppendLine("<div class=\"grid\">");
        AddChart(sb, "emp", "Adults by employment status (global)", Years, new[] {
            ("Paid (wages)", AdultsPaidEmployed.Select(v => (double)v).ToList(), "#7d8"),
            ("Family labor", AdultsFamilyEmployed.Select(v => (double)v).ToList(), "#8be"),
            ("Unemployed",   AdultsUnemployed.Select(v => (double)v).ToList(),    "#c66"),
        });
        var unempPct = new List<double>();
        for (int i = 0; i < Years.Count; i++)
            unempPct.Add(AdultsTotal[i] == 0 ? 0 : 100.0 * AdultsUnemployed[i] / AdultsTotal[i]);
        AddChart(sb, "empPct", "Unemployment % of adults (no silver income)", Years, new[] {
            ("Unemployment %", unempPct, "#c66"),
        });
        sb.AppendLine("</div>");

        // Per-region unemployment % — higher = weaker labor market.
        if (_regionEmployment.Count > 0)
        {
            var palette = new[] { "#7bd", "#fa6", "#bf8", "#fd9", "#88f", "#c8d", "#e87" };
            var regionSeries = new List<(string, List<double>, string)>();
            var popSeries = new List<(string, List<double>, string)>();
            var totalFlowSeries = new List<(string, List<double>, string)>();
            var foodFlowSeries = new List<(string, List<double>, string)>();
            var herbFlowSeries = new List<(string, List<double>, string)>();
            var clothFlowSeries = new List<(string, List<double>, string)>();
            int colorIdx = 0;
            foreach (var (rid, hist) in _regionEmployment)
            {
                var pct = new List<double>();
                for (int i = 0; i < hist.Years.Count; i++)
                    pct.Add(hist.Adults[i] == 0 ? 0 : 100.0 * hist.Unemployed[i] / hist.Adults[i]);
                regionSeries.Add(($"{hist.Name}", pct, palette[colorIdx % palette.Length]));
                popSeries.Add(($"{hist.Name}", hist.TotalPop.Select(v => (double)v).ToList(), palette[colorIdx % palette.Length]));
                totalFlowSeries.Add(($"{hist.Name}", hist.TotalSilverFlow.Select(v => (double)v).ToList(), palette[colorIdx % palette.Length]));
                foodFlowSeries.Add(($"{hist.Name}", hist.FoodSilverFlow.Select(v => (double)v).ToList(), palette[colorIdx % palette.Length]));
                herbFlowSeries.Add(($"{hist.Name}", hist.HerbSilverFlow.Select(v => (double)v).ToList(), palette[colorIdx % palette.Length]));
                clothFlowSeries.Add(($"{hist.Name}", hist.ClothSilverFlow.Select(v => (double)v).ToList(), palette[colorIdx % palette.Length]));
                colorIdx++;
            }
            AddChart(sb, "regionPop", "Total population per region", Years, popSeries.ToArray());
            AddChart(sb, "empRegion", "Unemployment % per region", Years, regionSeries.ToArray());
        }

        AddSection(sb, "Per-region market activity (cumulative silver flow)");
        sb.AppendLine("<div class=\"note\">Shows which regions are economically active and what they trade most. High food flow = grain-exporter or grain-importer region; high herb flow = cultivator destination.</div>");
        if (_regionEmployment.Count > 0)
        {
            var palette = new[] { "#7bd", "#fa6", "#bf8", "#fd9", "#88f", "#c8d", "#e87" };
            var totalFlow = new List<(string, List<double>, string)>();
            var foodFlow = new List<(string, List<double>, string)>();
            var herbFlow = new List<(string, List<double>, string)>();
            var commonHerbFlow = new List<(string, List<double>, string)>();
            var clothFlow = new List<(string, List<double>, string)>();
            var pillFlow = new List<(string, List<double>, string)>();
            int idx = 0;
            foreach (var (rid, hist) in _regionEmployment)
            {
                totalFlow.Add((hist.Name, hist.TotalSilverFlow.Select(v => (double)v).ToList(), palette[idx % palette.Length]));
                foodFlow.Add((hist.Name, hist.FoodSilverFlow.Select(v => (double)v).ToList(), palette[idx % palette.Length]));
                herbFlow.Add((hist.Name, hist.HerbSilverFlow.Select(v => (double)v).ToList(), palette[idx % palette.Length]));
                commonHerbFlow.Add((hist.Name, hist.CommonHerbSilverFlow.Select(v => (double)v).ToList(), palette[idx % palette.Length]));
                clothFlow.Add((hist.Name, hist.ClothSilverFlow.Select(v => (double)v).ToList(), palette[idx % palette.Length]));
                pillFlow.Add((hist.Name, hist.PillSilverFlow.Select(v => (double)v).ToList(), palette[idx % palette.Length]));
                idx++;
            }
            sb.AppendLine("<div class=\"grid\">");
            AddChart(sb, "regionFlowTotal", "Total cumulative silver flow", Years, totalFlow.ToArray());
            AddChart(sb, "regionFlowFood", "Food market — silver flow per region", Years, foodFlow.ToArray());
            AddChart(sb, "regionFlowCloth", "Cloth market — silver flow per region", Years, clothFlow.ToArray());
            AddChart(sb, "regionFlowCommonHerb", "Common herb market — silver flow per region (alchemy feedstock)", Years, commonHerbFlow.ToArray());
            AddChart(sb, "regionFlowHerb", "Spirit herb market — silver flow per region", Years, herbFlow.ToArray());
            AddChart(sb, "regionFlowPill", "Mortal pill market — silver flow per region", Years, pillFlow.ToArray());
            sb.AppendLine("</div>");
        }

        sb.AppendLine("</div>"); // /tab-overview

        // ── REGIONS TAB ──
        // Static geography snapshot (captured once at sim start). Lets the user see why
        // some regions are food-rich (high farmable tile count) vs cultivation-heavy (high
        // SpiritHerb node count) vs dead (Coast — no resource nodes at all).
        sb.AppendLine("<div id=\"tab-regions\" class=\"tab-content\">");
        sb.AppendLine("<div class=\"note\">Geography snapshot at world creation. Random region names — if two share a name, they get '#1'/'#2' suffixes (sort order = region id). Theme drives the tile mix; tile mix drives what businesses can be built.</div>");
        sb.AppendLine("<table style=\"width:100%;border-collapse:collapse;font-size:12px;margin-top:10px\">");
        sb.AppendLine("<thead><tr style=\"background:#1f1f2a;color:#ddd\">");
        sb.AppendLine("<th style=\"padding:6px 10px;text-align:left;border:1px solid #25252e\">#</th>");
        sb.AppendLine("<th style=\"padding:6px 10px;text-align:left;border:1px solid #25252e\">Region</th>");
        sb.AppendLine("<th style=\"padding:6px 10px;text-align:left;border:1px solid #25252e\">Theme</th>");
        sb.AppendLine("<th style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">Farmable</th>");
        sb.AppendLine("<th style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">Forest</th>");
        sb.AppendLine("<th style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">Mountain</th>");
        sb.AppendLine("<th style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">Coast</th>");
        sb.AppendLine("<th style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">SpiritHerb</th>");
        sb.AppendLine("<th style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">OreVein</th>");
        sb.AppendLine("<th style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">Setts</th>");
        sb.AppendLine("<th style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">Starting clans</th>");
        sb.AppendLine("</tr></thead><tbody>");
        int rowIdx = 0;
        foreach (var r in _regions)
        {
            string bg = rowIdx++ % 2 == 0 ? "#14141a" : "#1a1a22";
            sb.Append($"<tr style=\"background:{bg}\">");
            sb.Append($"<td style=\"padding:6px 10px;border:1px solid #25252e\">{r.Id}</td>");
            sb.Append($"<td style=\"padding:6px 10px;border:1px solid #25252e\"><b>{r.Name}</b></td>");
            sb.Append($"<td style=\"padding:6px 10px;border:1px solid #25252e\">{r.Theme}</td>");
            sb.Append($"<td style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">{r.FarmableTiles}</td>");
            sb.Append($"<td style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">{r.ForestTiles}</td>");
            sb.Append($"<td style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">{r.MountainTiles}</td>");
            sb.Append($"<td style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">{r.CoastTiles}</td>");
            sb.Append($"<td style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">{r.SpiritHerbNodes}</td>");
            sb.Append($"<td style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">{r.OreVeinNodes}</td>");
            sb.Append($"<td style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">{r.Settlements}</td>");
            sb.AppendLine($"<td style=\"padding:6px 10px;text-align:right;border:1px solid #25252e\">{r.StartingClans}</td></tr>");
        }
        sb.AppendLine("</tbody></table>");
        sb.AppendLine("<div class=\"note\" style=\"margin-top:14px\">Reading the table: a region with high <b>Farmable</b> + low <b>SpiritHerb</b> is a food breadbasket (plains/river themes); high <b>Mountain</b> + high <b>SpiritHerb</b> is a cultivation hub but food-starved; <b>Coast</b> regions have many dead tiles (no resource nodes) and tend to be the worst place to start.</div>");
        sb.AppendLine("</div>"); // /tab-regions

        // ── CLANS TAB ──
        sb.AppendLine("<div id=\"tab-clans\" class=\"tab-content\">");
        sb.AppendLine("<div class=\"note\">Pick a clan from the dropdown to see its history across the entire sim. Charts update live.</div>");
        sb.AppendLine("<div class=\"controls\">");
        sb.AppendLine("  <label>Clan: <select id=\"clan-select\" onchange=\"renderClan()\"></select></label>");
        sb.AppendLine("  <label>Lookup id: <input type=\"number\" id=\"clan-id-lookup\" min=\"0\" placeholder=\"e.g. 256\" style=\"width:80px\" onkeydown=\"if(event.key==='Enter')selectClanById()\"><button onclick=\"selectClanById()\">Go</button></label>");
        sb.AppendLine("  <label><input type=\"checkbox\" id=\"clan-only-survivors\" checked onchange=\"populateClanList()\"> Surviving clans only</label>");
        sb.AppendLine("  <label>Sort by: <select id=\"clan-sort\" onchange=\"populateClanList()\">");
        sb.AppendLine("    <option value=\"silver\">Final silver</option>");
        sb.AppendLine("    <option value=\"members\">Final members</option>");
        sb.AppendLine("    <option value=\"settlements\">Settlements owned</option>");
        sb.AppendLine("    <option value=\"power\">Cultivation power</option>");
        sb.AppendLine("    <option value=\"name\">Surname (A-Z)</option>");
        sb.AppendLine("  </select></label>");
        sb.AppendLine("</div>");
        sb.AppendLine("<div id=\"clan-summary\" class=\"clan-summary\"></div>");
        sb.AppendLine("<div class=\"grid\">");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-members\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-silver\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-food\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-cloth\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-sentiment\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-biz-breakdown\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-tax\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-wages\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-pills\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-vitality\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-mortalpop\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-budget\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-cumflow\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-earned-by-item\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-spent-by-item\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-karma\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-herbs\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-realms\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-sins\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"clan-banditry\"></canvas></div>");
        sb.AppendLine("</div>");
        // Diplomacy panel — current allies + enemies as chip lists.
        sb.AppendLine("<h2>Diplomacy</h2>");
        sb.AppendLine("<div id=\"clan-diplomacy\" class=\"clan-summary\" style=\"font-size:12px;line-height:1.6\"></div>");
        // Settlement-event log for the selected clan — chronological list, capped 50.
        sb.AppendLine("<h2>Settlement events for this clan</h2>");
        sb.AppendLine("<div id=\"clan-sett-events\" class=\"clan-summary\" style=\"font-size:12px;line-height:1.6\"></div>");
        sb.AppendLine("</div>"); // /tab-clans

        // ── SETTLEMENTS TAB ──
        sb.AppendLine("<div id=\"tab-settlements\" class=\"tab-content\">");
        sb.AppendLine("<div class=\"note\">Pick a settlement to see its history: who's owned it, governor/staffing, tenant biz count, market activity, forage pool fullness.</div>");
        sb.AppendLine("<div class=\"controls\">");
        sb.AppendLine("  <label>Settlement: <select id=\"sett-select\" onchange=\"renderSett()\"></select></label>");
        sb.AppendLine("  <label>Sort by: <select id=\"sett-sort\" onchange=\"populateSettList()\">");
        sb.AppendLine("    <option value=\"cash\">Cumulative market cash flow</option>");
        sb.AppendLine("    <option value=\"name\">Name (A-Z)</option>");
        sb.AppendLine("    <option value=\"kind\">Kind (City→Village)</option>");
        sb.AppendLine("    <option value=\"tenants\">Final tenant count</option>");
        sb.AppendLine("  </select></label>");
        sb.AppendLine("</div>");
        sb.AppendLine("<div id=\"sett-rankings\" class=\"clan-summary\" style=\"font-size:12px;line-height:1.6\"></div>");
        sb.AppendLine("<div id=\"sett-summary\" class=\"clan-summary\"></div>");
        sb.AppendLine("<div id=\"sett-ownership-history\" class=\"clan-summary\" style=\"font-size:12px;line-height:1.6\"></div>");
        sb.AppendLine("<div class=\"grid\">");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"sett-owner\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"sett-staffing\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"sett-tenants\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"sett-forage\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"sett-cashflow\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"sett-marketqty\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"sett-marketprices\"></canvas></div>");
        sb.AppendLine("</div>");
        sb.AppendLine("</div>"); // /tab-settlements

        // ── BIZ TAB ──
        // Per-business-kind upgrade-level distribution over time. Stacked area charts show
        // how the world's biz mix shifts from "all L1" to "many upgraded" as clans invest.
        sb.AppendLine("<div id=\"tab-biz\" class=\"tab-content\">");
        sb.AppendLine("<div class=\"note\">Each chart is a stacked area of how many businesses exist at L1, L2, L3, L4, L5 over time. Watch the L1 (gray) shrink and the higher-level colors grow as clans invest in upgrades. Currently the NPC AI upgrades Caravans (when at-capacity), SpiritFarms (when cultivator demand unmet), and AlchemyShops (when herb supply is plentiful).</div>");
        sb.AppendLine("<div class=\"grid\">");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"biz-farm-levels\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"biz-weaver-levels\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"biz-herbgarden-levels\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"biz-spiritfarm-levels\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"biz-alchemy-levels\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"biz-storefront-levels\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"biz-tradingpost-levels\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"biz-caravan-levels\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"biz-silvermine-levels\"></canvas></div>");
        sb.AppendLine("</div>");
        sb.AppendLine("</div>"); // /tab-biz

        // ── TRADE TAB ──
        // Cross-regional trade flow matrices. For each item, a heatmap-table where rows are
        // SELLER regions and columns are BUYER regions. Diagonal = same-region trade.
        // Off-diagonal = inter-region trade. Lets you see exporters vs importers per item.
        sb.AppendLine("<div id=\"tab-trade\" class=\"tab-content\">");
        sb.AppendLine("<div class=\"note\">Cross-regional trade flow (cumulative units bought over the whole sim). Rows = SELLER's home region (where the producer lives). Columns = BUYER's home region (where the consumer lives). Diagonal cells = same-region trade. Off-diagonal cells = inter-regional flow (caught regardless of which side owns the TradingPost). Brighter cells = more volume.</div>");
        sb.AppendLine("<div id=\"trade-tables\"></div>");
        sb.AppendLine("</div>"); // /tab-trade

        // ── CULTIVATORS TAB ──
        // Global cultivator counts by realm — Qi Refining and above, no mortals. Shows the
        // overall cultivation stratification of the world over time. Stacked area highlights
        // how mass moves from Qi → Foundation → Core → Nascent Soul etc as time passes.
        sb.AppendLine("<div id=\"tab-cultivators\" class=\"tab-content\">");
        sb.AppendLine("<div class=\"note\">Total living cultivators by realm across the whole world. Mortals + mundane excluded. Each line = one realm tier. Use the legend to toggle individual realms on/off.</div>");
        sb.AppendLine("<div class=\"grid\">");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"cult-stacked\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"cult-total\"></canvas></div>");
        sb.AppendLine("  <div class=\"chart\"><canvas id=\"cult-high-tier\"></canvas></div>");
        sb.AppendLine("</div>");
        sb.AppendLine("</div>"); // /tab-cultivators

        // ── PERFORMANCE TAB ──
        sb.AppendLine("<div id=\"tab-perf\" class=\"tab-content\">");
        sb.AppendLine("<div class=\"note\" id=\"perf-headline\">Performance summary loads when this tab opens.</div>");
        AddSection(sb, "Per-system cost — wall vs CPU");
        sb.AppendLine("<div class=\"note\"><span style=\"color:#6c6\">&#9632; green</span> = a parallel group's wall (what you actually wait for). "
            + "<span style=\"color:#e94\">&#9632; amber</span> = a grouped system's CPU time — it overlaps with its group-mates, so do NOT add it to the wall. "
            + "<span style=\"color:#7bd\">&#9632; blue</span> = a sequential system (its CPU is its wall). Lower is better.</div>");
        sb.AppendLine("<div class=\"chart\"><canvas id=\"perf-systems\"></canvas></div>");
        AddSection(sb, "Per-window cost (ms/year) — does it scale with sim age?");
        sb.AppendLine("<div class=\"chart\"><canvas id=\"perf-window\"></canvas></div>");
        AddSection(sb, "Phase growth across windows — which phases climb late-game?");
        sb.AppendLine("<div class=\"note\">Each line is one sub-phase's ms/year per window. A line that climbs left&rarr;right scales with sim age (the late-game crawl); a flat line is a fixed cost.</div>");
        sb.AppendLine("<div class=\"chart\"><canvas id=\"perf-phase-growth\"></canvas></div>");
        AddSection(sb, "Sub-phase breakdown (cumulative ms, top 20)");
        sb.AppendLine("<div class=\"chart\"><canvas id=\"perf-phases\"></canvas></div>");
        sb.AppendLine("</div>"); // /tab-perf

        // ── DATA + JAVASCRIPT ──
        sb.AppendLine("<script>");
        WriteClanDataJs(sb);
        WriteSettlementDataJs(sb);
        WriteBizLevelsDataJs(sb);
        WriteTradeFlowDataJs(sb);
        WriteCultivatorsDataJs(sb);
        WritePerfDataJs(sb);
        WriteTabJs(sb);
        sb.AppendLine("</script>");

        // Collapsible section JS — click any h2 to fold/unfold the chart block underneath.
        // State persists in localStorage so user's collapsed sections stay collapsed.
        sb.AppendLine(@"<script>
(function() {
  // ─── Section collapsing ───
  function findFollowing(h2) {
    const items = [];
    let n = h2.nextElementSibling;
    while (n && n.tagName !== 'H2') { items.push(n); n = n.nextElementSibling; }
    return items;
  }
  function toggle(h2, collapsed) {
    h2.classList.toggle('collapsed', collapsed);
    findFollowing(h2).forEach(el => { el.style.display = collapsed ? 'none' : ''; });
    const key = 'collapse:' + h2.textContent.trim();
    if (collapsed) localStorage.setItem(key, '1'); else localStorage.removeItem(key);
  }
  document.querySelectorAll('h2').forEach(h2 => {
    const key = 'collapse:' + h2.textContent.trim();
    if (localStorage.getItem(key)) toggle(h2, true);
    h2.addEventListener('click', () => toggle(h2, !h2.classList.contains('collapsed')));
  });

  // ─── Chart expand / modal ───
  // Inject an Expand button into every .chart container. Click → opens a fullscreen modal
  // that re-renders the chart in a larger canvas with the FULL legend visible (some inline
  // charts hide their legend for space). Uses Chart.getChart() to grab the source chart's
  // config, deep-clones it (JSON round-trip is fine since all configs are plain data), and
  // builds a fresh Chart in the modal canvas.
  window.expandChart = function(canvas) {
    if (!canvas || !window.Chart) return;
    const src = Chart.getChart(canvas);
    if (!src) return;
    const modalCanvas = document.getElementById('chart-modal-canvas');
    if (window._modalChart) { window._modalChart.destroy(); window._modalChart = null; }
    const cfg = {
      type: src.config.type,
      data: src.config.data,
      options: JSON.parse(JSON.stringify(src.config.options || {}))
    };
    cfg.options.plugins = cfg.options.plugins || {};
    cfg.options.plugins.legend = {
      display: true, position: 'right',
      labels: { color: '#ddd', font: { size: 13 }, boxWidth: 18, padding: 8 }
    };
    if (cfg.options.plugins.title) {
      cfg.options.plugins.title.font = { size: 16 };
      cfg.options.plugins.title.padding = 14;
    }
    cfg.options.maintainAspectRatio = false;
    cfg.options.responsive = true;
    window._modalChart = new Chart(modalCanvas, cfg);
    document.getElementById('chart-modal').classList.add('active');
  };
  window.closeChartModal = function() {
    document.getElementById('chart-modal').classList.remove('active');
    if (window._modalChart) { window._modalChart.destroy(); window._modalChart = null; }
  };
  document.querySelectorAll('.chart').forEach(div => {
    const canvas = div.querySelector('canvas');
    if (!canvas) return;
    const btn = document.createElement('button');
    btn.className = 'chart-expand-btn';
    btn.innerHTML = '⛶ Expand';
    btn.title = 'Expand chart to view with full legend';
    btn.addEventListener('click', (e) => { e.stopPropagation(); window.expandChart(canvas); });
    div.appendChild(btn);
  });
  const modal = document.getElementById('chart-modal');
  if (modal) modal.addEventListener('click', (e) => {
    if (e.target === e.currentTarget) window.closeChartModal();
  });
  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') window.closeChartModal();
  });
})();
</script>");

        // Modal markup — single shared canvas, repopulated each time Expand is clicked.
        sb.AppendLine("<div id=\"chart-modal\" class=\"chart-modal\">");
        sb.AppendLine("  <button class=\"chart-modal-close\" onclick=\"closeChartModal()\">Close ✕</button>");
        sb.AppendLine("  <div class=\"chart-modal-content\"><canvas id=\"chart-modal-canvas\"></canvas></div>");
        sb.AppendLine("</div>");

        sb.AppendLine("</body></html>");
        File.WriteAllText(path, sb.ToString());
    }

    private void WriteSettlementDataJs(StringBuilder sb)
    {
        int stride = HtmlStride;
        sb.AppendLine("const SETT_DATA = {");
        foreach (var (id, s) in _settlementHistory)
        {
            sb.Append($"  {id}: {{");
            sb.Append($"name:'{s.Name.Replace("'", "")}',");
            sb.Append($"kind:'{s.Kind}',");
            sb.Append($"region:'{s.RegionName.Replace("'", "")}',");
            sb.Append($"years:[{JoinStrided(s.Years, stride)}],");
            // Owner names as JS string array; OwnerClanId for cross-link.
            var downName = DownsampleList(s.OwnerName, stride);
            sb.Append("ownerName:[");
            for (int i = 0; i < downName.Count; i++) { sb.Append("'").Append(downName[i].Replace("'", "")).Append("'"); if (i < downName.Count - 1) sb.Append(','); }
            sb.Append("],");
            sb.Append($"ownerId:[{JoinStrided(s.OwnerClanId, stride)}],");
            sb.Append($"governor:[{JoinStrided(s.Governor, stride)}],");
            sb.Append($"workers:[{JoinStrided(s.Workers, stride)}],");
            sb.Append($"tenants:[{JoinStrided(s.TenantBiz, stride)}],");
            sb.Append($"foragePool:[{JoinStrided(s.ForagePool, stride)}],");
            sb.Append($"forageCap:[{JoinStrided(s.ForageCapacity, stride)}],");
            sb.Append($"silverMine:[{JoinStrided(s.SilverMine, stride)}],");
            sb.Append($"foodMarketQty:[{JoinStrided(s.FoodMarketQty, stride)}],");
            sb.Append($"foodPrice:[{JoinStrided(s.AvgFoodPrice, stride)}],");
            sb.Append($"clothMarketQty:[{JoinStrided(s.ClothMarketQty, stride)}],");
            sb.Append($"clothPrice:[{JoinStrided(s.AvgClothPrice, stride)}],");
            sb.Append($"pillMarketQty:[{JoinStrided(s.PillMarketQty, stride)}],");
            sb.Append($"pillPrice:[{JoinStrided(s.AvgPillPrice, stride)}],");
            sb.Append($"herbMarketQty:[{JoinStrided(s.HerbMarketQty, stride)}],");
            sb.Append($"herbPrice:[{JoinStrided(s.AvgHerbPrice, stride)}],");
            sb.Append($"cherbMarketQty:[{JoinStrided(s.CommonHerbMarketQty, stride)}],");
            sb.Append($"cherbPrice:[{JoinStrided(s.AvgCommonHerbPrice, stride)}],");
            sb.Append($"cashFlow:[{JoinStrided(s.CumMarketSilverFlow, stride)}],");
            // Ownership-history strings + current ally names — pre-resolved on the server side.
            sb.Append("ownerHistory:[");
            for (int i = 0; i < s.OwnershipHistoryStrings.Count; i++)
            { sb.Append("'").Append(s.OwnershipHistoryStrings[i].Replace("'", "\\'")).Append("'"); if (i < s.OwnershipHistoryStrings.Count - 1) sb.Append(','); }
            sb.Append("],");
            sb.Append("allies:[");
            for (int i = 0; i < s.CurrentAllyNames.Count; i++)
            { sb.Append("'").Append(s.CurrentAllyNames[i].Replace("'", "\\'")).Append("'"); if (i < s.CurrentAllyNames.Count - 1) sb.Append(','); }
            sb.Append("]");
            sb.AppendLine("},");
        }
        sb.AppendLine("};");
    }

    private void WriteBizLevelsDataJs(StringBuilder sb)
    {
        int stride = HtmlStride;
        string EmitSeries(List<int[]> data, int levelIdx)
        {
            var sb2 = new StringBuilder();
            // Apply stride to align with Years downsampling.
            for (int i = 0; i < data.Count; i += stride)
            {
                if (i > 0) sb2.Append(',');
                sb2.Append(data[i][levelIdx]);
            }
            return sb2.ToString();
        }
        sb.AppendLine("const BIZ_LEVELS = {");
        void EmitKind(string key, List<int[]> data)
        {
            sb.Append($"  {key}: {{");
            sb.Append($"l1:[{EmitSeries(data, 0)}],");
            sb.Append($"l2:[{EmitSeries(data, 1)}],");
            sb.Append($"l3:[{EmitSeries(data, 2)}],");
            sb.Append($"l4:[{EmitSeries(data, 3)}],");
            sb.Append($"l5:[{EmitSeries(data, 4)}]");
            sb.AppendLine("},");
        }
        EmitKind("Farm", BizLevelsFarm);
        EmitKind("Weaver", BizLevelsWeaver);
        EmitKind("HerbGarden", BizLevelsHerbGarden);
        EmitKind("SpiritFarm", BizLevelsSpiritFarm);
        EmitKind("AlchemyShop", BizLevelsAlchemyShop);
        EmitKind("Storefront", BizLevelsStorefront);
        EmitKind("TradingPost", BizLevelsTradingPost);
        EmitKind("Caravan", BizLevelsCaravan);
        EmitKind("SilverMine", BizLevelsSilverMine);
        sb.AppendLine("};");
    }

    private void WriteCultivatorsDataJs(StringBuilder sb)
    {
        int stride = HtmlStride;
        sb.Append("const CULT_DATA = {");
        sb.Append($"years:[{JoinStrided(Years, stride)}],");
        sb.Append($"qi:[{JoinStrided(TotalQiRefining, stride)}],");
        sb.Append($"foundation:[{JoinStrided(TotalFoundation, stride)}],");
        sb.Append($"core:[{JoinStrided(TotalCoreFormation, stride)}],");
        sb.Append($"nascent:[{JoinStrided(TotalNascentSoul, stride)}],");
        sb.Append($"spiritSev:[{JoinStrided(TotalSpiritSevering, stride)}],");
        sb.Append($"daoSeek:[{JoinStrided(TotalDaoSeeking, stride)}],");
        sb.Append($"immAsc:[{JoinStrided(TotalImmortalAscension, stride)}],");
        sb.Append($"trueImm:[{JoinStrided(TotalTrueImmortal, stride)}],");
        sb.Append($"daoLord:[{JoinStrided(TotalDaoLord, stride)}],");
        sb.Append($"total:[{JoinStrided(TotalCultivators, stride)}]");
        sb.AppendLine("};");
    }

    private void WriteTradeFlowDataJs(StringBuilder sb)
    {
        // Emit a list of region names (in id order) + per-item flow matrices.
        // TRADE_REGIONS = ["Whispering Forest #1", ...]
        // TRADE_FLOWS = { Food: [[r0r0, r0r1, ...], [r1r0, ...], ...], Cloth: [...], ... }
        sb.Append("const TRADE_REGIONS = [");
        for (int i = 0; i < _regions.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("'").Append(_regions[i].Name.Replace("'", "")).Append("'");
        }
        sb.AppendLine("];");
        // Region terrains in the same id order — consumed by the standalone
        // world_map.html visualization so the map matches the sim's worldgen.
        sb.Append("const REGION_TERRAINS = [");
        for (int i = 0; i < _regions.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("'").Append(_regions[i].Theme).Append("'");
        }
        sb.AppendLine("];");
        // Per-region slot positions (x, y, w, h) so the visualization can reproduce
        // the sim's exact layout. Without these, the visualization invents its own grid
        // and adjacency disagrees with the sim.
        sb.Append("const REGION_POSITIONS = [");
        for (int i = 0; i < _regions.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var r = _regions[i];
            sb.Append('[').Append(r.MapX.ToString("0.##")).Append(',')
                .Append(r.MapY.ToString("0.##")).Append(',')
                .Append(r.MapW.ToString("0.##")).Append(',')
                .Append(r.MapH.ToString("0.##")).Append(']');
        }
        sb.AppendLine("];");
        // Per-region neighbor ids — authoritative adjacency graph from the sim.
        sb.Append("const REGION_NEIGHBORS = [");
        for (int i = 0; i < _regions.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('[').Append(string.Join(",", _regions[i].Neighbors)).Append(']');
        }
        sb.AppendLine("];");
        // Per-region demographic time series — keyed by region id. Lets the standalone
        // world_map.html render heatmap overlays for population / cultivator / combat
        // density even on UNOWNED regions (where people live, not who owns the land).
        int demoStride = HtmlStride;
        sb.AppendLine("const REGION_DEMOGRAPHICS = {");
        foreach (var kv in _regionDemo)
        {
            var h = kv.Value;
            sb.Append("  ").Append(kv.Key).Append(":{");
            sb.Append("members:[").Append(JoinStrided(h.Members, demoStride)).Append("],");
            sb.Append("foundation:[").Append(JoinStrided(h.FoundationPlus, demoStride)).Append("],");
            sb.Append("core:[").Append(JoinStrided(h.CorePlus, demoStride)).Append("],");
            sb.Append("nascent:[").Append(JoinStrided(h.NascentPlus, demoStride)).Append("],");
            sb.Append("combat:[").Append(JoinStrided(h.CombatWeight, demoStride)).Append("],");
            sb.Append("earthPlus:[").Append(JoinStrided(h.EarthPlus, demoStride)).Append("],");
            sb.Append("talentSum:[").Append(JoinStrided(h.TalentSum, demoStride)).Append(']');
            sb.AppendLine("},");
        }
        sb.AppendLine("};");
        // Build a region-id → index lookup; -1 means "unknown".
        var idToIdx = new Dictionary<int, int>();
        for (int i = 0; i < _regions.Count; i++) idToIdx[_regions[i].Id] = i;
        sb.Append("const TRADE_FLOWS = {");
        bool first = true;
        foreach (var (itemName, matrix) in _tradeFlowByItem)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append($"'{itemName}':[");
            for (int r = 0; r < _regions.Count; r++)
            {
                if (r > 0) sb.Append(',');
                sb.Append('[');
                for (int c = 0; c < _regions.Count; c++)
                {
                    if (c > 0) sb.Append(',');
                    long v = 0;
                    matrix.TryGetValue((_regions[r].Id, _regions[c].Id), out v);
                    sb.Append(v);
                }
                sb.Append(']');
            }
            sb.Append(']');
        }
        sb.AppendLine("};");
    }

    private void WriteClanDataJs(StringBuilder sb)
    {
        // Emit CLAN_DATA as JS object map: id -> {surname, years, members, silver, ...}.
        // All arrays downsampled by HtmlStride to keep the HTML browser-openable on big runs.
        int stride = HtmlStride;
        sb.AppendLine("const CLAN_DATA = {");
        foreach (var (id, h) in _clanHistory)
        {
            sb.Append($"  {id}: {{");
            sb.Append($"surname:'{h.SurName.Replace("'", "")}',");
            sb.Append($"origin:'{h.StartingRegionName.Replace("'", "")}',");
            sb.Append($"years:[{JoinStrided(h.Years, stride)}],");
            sb.Append($"members:[{JoinStrided(h.Members, stride)}],");
            sb.Append($"silver:[{JoinStrided(h.Silver, stride)}],");
            sb.Append($"food:[{JoinStrided(h.Food, stride)}],");
            sb.Append($"cloth:[{JoinStrided(h.Cloth, stride)}],");
            sb.Append($"sentiment:[{JoinStridedFmt(h.Sentiment, stride, v => v.ToString("0.#"))}],");
            sb.Append($"biz:[{JoinStrided(h.Businesses, stride)}],");
            sb.Append($"settlements:[{JoinStrided(h.Settlements, stride)}],");
            sb.Append($"taxIn:[{JoinStrided(h.CumTaxIn, stride)}],");
            sb.Append($"taxPaid:[{JoinStrided(h.CumTaxPaid, stride)}],");
            sb.Append($"wages:[{JoinStrided(h.CumWagesPaid, stride)}],");
            sb.Append($"farms:[{JoinStrided(h.Farms, stride)}],");
            sb.Append($"weavers:[{JoinStrided(h.Weavers, stride)}],");
            sb.Append($"stores:[{JoinStrided(h.Storefronts, stride)}],");
            sb.Append($"tradingPosts:[{JoinStrided(h.TradingPosts, stride)}],");
            sb.Append($"caravans:[{JoinStrided(h.Caravans, stride)}],");
            sb.Append($"silverMines:[{JoinStrided(h.SilverMines, stride)}],");
            sb.Append($"alchemy:[{JoinStrided(h.AlchemyShops, stride)}],");
            sb.Append($"spiritFarms:[{JoinStrided(h.SpiritFarms, stride)}],");
            sb.Append($"herbGardens:[{JoinStrided(h.HerbGardens, stride)}],");
            sb.Append($"pills:[{JoinStrided(h.Pills, stride)}],");
            // Abstracted mortal population — 4 age brackets, captured by MortalPopShadowTracker.
            sb.Append($"mpopChild:[{JoinStrided(h.MortalPopChild, stride)}],");
            sb.Append($"mpopAdol:[{JoinStrided(h.MortalPopAdolescent, stride)}],");
            sb.Append($"mpopAdult:[{JoinStrided(h.MortalPopAdult, stride)}],");
            sb.Append($"mpopElder:[{JoinStrided(h.MortalPopElder, stride)}],");
            sb.Append($"avgVit:[{JoinStridedFmt(h.AvgVitality, stride, v => v.ToString("0.#"))}],");
            sb.Append($"pillDesire:[{JoinStridedFmt(h.PillDesire, stride, v => v.ToString("0.#"))}],");
            sb.Append($"foodDemand:[{JoinStrided(h.FoodDemand, stride)}],");
            sb.Append($"clothDemand:[{JoinStrided(h.ClothDemand, stride)}],");
            sb.Append($"pillDemand:[{JoinStrided(h.PillDemand, stride)}],");
            sb.Append($"cumSpent:[{JoinStrided(h.CumSpentBuying, stride)}],");
            sb.Append($"cumEarned:[{JoinStrided(h.CumEarnedSelling, stride)}],");
            sb.Append($"cumBizWages:[{JoinStrided(h.CumBusinessWagesPaid, stride)}],");
            sb.Append($"cumWageIncome:[{JoinStrided(h.CumWageIncome, stride)}],");
            sb.Append($"cumMined:[{JoinStrided(h.CumSilverMined, stride)}],");
            // Previously-hidden streams now exposed.
            sb.Append($"cumFeeShareIn:[{JoinStrided(h.CumFeeShareIn, stride)}],");
            sb.Append($"cumFeePaidOut:[{JoinStrided(h.CumFeePaidOut, stride)}],");
            sb.Append($"cumRentPaid:[{JoinStrided(h.CumRentPaid, stride)}],");
            sb.Append($"cumRentRecv:[{JoinStrided(h.CumRentReceived, stride)}],");
            sb.Append($"cumInherited:[{JoinStrided(h.CumInherited, stride)}],");
            sb.Append($"cumConsignIn:[{JoinStrided(h.CumConsignFeeIn, stride)}],");
            sb.Append($"cumConsignOut:[{JoinStrided(h.CumConsignFeeOut, stride)}],");
            sb.Append($"cumMarketTaxIn:[{JoinStrided(h.CumMarketTaxIn, stride)}],");
            sb.Append($"cumMarketTaxOut:[{JoinStrided(h.CumMarketTaxOut, stride)}],");
            sb.Append($"cumMergeIn:[{JoinStrided(h.CumMergeIn, stride)}],");
            sb.Append($"cumKinGiftOut:[{JoinStrided(h.CumKinGiftOut, stride)}],");
            sb.Append($"cumAssetSaleIn:[{JoinStrided(h.CumAssetSaleIn, stride)}],");
            sb.Append($"cumAssetBuyOut:[{JoinStrided(h.CumAssetBuyOut, stride)}],");
            sb.Append($"cumForeignTradeOut:[{JoinStrided(h.CumForeignTradeOut, stride)}],");
            sb.Append($"cumTributeIn:[{JoinStrided(h.CumTributeIn, stride)}],");
            sb.Append($"cumTributeOut:[{JoinStrided(h.CumTributeOut, stride)}],");
            sb.Append($"cumBanditIn:[{JoinStrided(h.CumBanditryLootIn, stride)}],");
            sb.Append($"cumBanditOut:[{JoinStrided(h.CumBanditryLossOut, stride)}],");
            sb.Append($"karma:[{JoinStrided(h.Karma, stride)}],");
            // Per-item earned/spent series.
            sb.Append($"earnFood:[{JoinStrided(h.CumEarnedFood, stride)}],");
            sb.Append($"earnCloth:[{JoinStrided(h.CumEarnedCloth, stride)}],");
            sb.Append($"earnCHerb:[{JoinStrided(h.CumEarnedCommonHerb, stride)}],");
            sb.Append($"earnSHerb:[{JoinStrided(h.CumEarnedSpiritHerb, stride)}],");
            sb.Append($"earnPill:[{JoinStrided(h.CumEarnedMortalPill, stride)}],");
            sb.Append($"spendFood:[{JoinStrided(h.CumSpentFood, stride)}],");
            sb.Append($"spendCloth:[{JoinStrided(h.CumSpentCloth, stride)}],");
            sb.Append($"spendCHerb:[{JoinStrided(h.CumSpentCommonHerb, stride)}],");
            sb.Append($"spendSHerb:[{JoinStrided(h.CumSpentSpiritHerb, stride)}],");
            sb.Append($"spendPill:[{JoinStrided(h.CumSpentMortalPill, stride)}],");
            sb.Append($"herbsHeld:[{JoinStrided(h.SpiritHerbsHeld, stride)}],");
            sb.Append($"herbDemand:[{JoinStrided(h.SpiritHerbDemand, stride)}],");
            sb.Append($"cultivators:[{JoinStrided(h.CultivatorCount, stride)}],");
            sb.Append($"atMortal:[{JoinStrided(h.AtMortal, stride)}],");
            sb.Append($"atQi:[{JoinStrided(h.AtQiRefining, stride)}],");
            sb.Append($"atFound:[{JoinStrided(h.AtFoundation, stride)}],");
            sb.Append($"atCore:[{JoinStrided(h.AtCoreFormation, stride)}],");
            sb.Append($"atNasc:[{JoinStrided(h.AtNascentSoul, stride)}],");
            sb.Append($"atSever:[{JoinStrided(h.AtSpiritSevering, stride)}],");
            sb.Append($"atDao:[{JoinStrided(h.AtDaoSeeking, stride)}],");
            sb.Append($"atImm:[{JoinStrided(h.AtImmortalAscension, stride)}],");
            sb.Append($"atTrue:[{JoinStrided(h.AtTrueImmortal, stride)}],");
            sb.Append($"atLord:[{JoinStrided(h.AtDaoLord, stride)}],");
            // 7 sins per-clan time series.
            sb.Append($"pride:[{JoinStrided(h.Pride, stride)}],");
            sb.Append($"greed:[{JoinStrided(h.Greed, stride)}],");
            sb.Append($"lust:[{JoinStrided(h.Lust, stride)}],");
            sb.Append($"envy:[{JoinStrided(h.Envy, stride)}],");
            sb.Append($"gluttony:[{JoinStrided(h.Gluttony, stride)}],");
            sb.Append($"wrath:[{JoinStrided(h.Wrath, stride)}],");
            sb.Append($"sloth:[{JoinStrided(h.Sloth, stride)}],");
            // Raid attempts diagnostic series.
            sb.Append($"raidAttempts:[{JoinStrided(h.CumBanditryAttempts, stride)}],");
            // Combat strength per snapshot — powers the dynasty rankings.
            sb.Append($"combat:[{JoinStrided(h.CombatStrength, stride)}],");
            // Current allies + enemies (snapshot of latest state).
            sb.Append("allies:[");
            for (int i = 0; i < h.CurrentAllyClanNames.Count; i++)
            { sb.Append("'").Append(h.CurrentAllyClanNames[i].Replace("'", "\\'")).Append("'"); if (i < h.CurrentAllyClanNames.Count - 1) sb.Append(','); }
            sb.Append("],");
            sb.Append("enemies:[");
            for (int i = 0; i < h.CurrentEnemyClanNames.Count; i++)
            { sb.Append("'").Append(h.CurrentEnemyClanNames[i].Replace("'", "\\'")).Append("'"); if (i < h.CurrentEnemyClanNames.Count - 1) sb.Append(','); }
            sb.Append("],");
            // Settlement event log — pre-rendered server-side, cap-aware. UI displays as list.
            sb.Append("settEvents:[");
            for (int i = 0; i < h.SettlementEventStrings.Count; i++)
            { sb.Append("'").Append(h.SettlementEventStrings[i].Replace("'", "\\'")).Append("'"); if (i < h.SettlementEventStrings.Count - 1) sb.Append(','); }
            sb.Append("],");
            sb.Append($"settEventsDropped:{h.SettlementEventsDropped},");
            // HouseId pulled from live world at emit time (not in ClanHistory snapshots since
            // House membership is a late-added political layer). Used by world_map.html to
            // color clans/regions by house affiliation in the House filter view. Emit 0 when
            // the clan has no house OR the live world snapshot is unavailable.
            int liveHouseIdJs = 0;
            if (_finalWorld is not null && _finalWorld.Clans.TryGetValue(id, out var liveClanForHouseJs))
                liveHouseIdJs = liveClanForHouseJs.HouseId ?? 0;
            sb.Append($"houseId:{liveHouseIdJs}");
            sb.AppendLine("},");
        }
        sb.AppendLine("};");

        // HOUSE_DATA — political coalitions. Captured once from the live world at end of sim.
        // Keyed by house id. Used by world_map.html for the House filter + ranking panel.
        sb.AppendLine("const HOUSE_DATA = {");
        if (_finalWorld is not null)
        {
            foreach (var (id, h) in _finalWorld.Houses)
                EmitHouse(sb, id, h, isDissolved: false);
            foreach (var (id, h) in _finalWorld.DissolvedHouses)
                EmitHouse(sb, id, h, isDissolved: true);
        }
        sb.AppendLine("};");
    }

    /// <summary>Serialize one House entry as JS object literal for embedding in the chart HTML.
    /// Includes the per-snapshot history arrays (from <see cref="_houseHistory"/>) so the map's
    /// house popup can chart how the House evolved.</summary>
    private void EmitHouse(StringBuilder sb, int id, EconomySim.Clans.House h, bool isDissolved)
    {
        // Shift founded onto the report's post-warmup axis so it lines up with the map scrubber
        // and the per-snapshot history (which are 0-based post-warmup). Clamp ≥ 0.
        int foundedAxis = System.Math.Max(0, h.FoundedYear - ClockYearAtReportStart);
        sb.Append($"  {id}: {{");
        sb.Append($"name:'{h.Name.Replace("'", "")}',");
        sb.Append($"rulingClanId:{h.RulingClanId},");
        sb.Append($"founded:{foundedAxis},");
        sb.Append($"inheritance:'{h.Inheritance}',");
        sb.Append("branches:[");
        for (int i = 0; i < h.BranchClanIds.Count; i++) { if (i > 0) sb.Append(','); sb.Append(h.BranchClanIds[i]); }
        sb.Append("],");
        sb.Append("vassals:[");
        for (int i = 0; i < h.VassalClanIds.Count; i++) { if (i > 0) sb.Append(','); sb.Append(h.VassalClanIds[i]); }
        sb.Append("],");
        // How each vassal joined — keyed by clan id → 'war' | 'voluntary'. Lets the house popup
        // tag war vassals (landless, ceded all settlements) vs voluntary ones (kept everything).
        sb.Append("origins:{");
        bool firstO = true;
        foreach (var (vid, origin) in h.VassalOrigins)
        {
            if (!firstO) sb.Append(','); firstO = false;
            string oStr = origin switch
            {
                EconomySim.Clans.VassalOrigin.War => "war",
                EconomySim.Clans.VassalOrigin.Demoted => "demoted",
                _ => "voluntary",
            };
            sb.Append($"{vid}:'{oStr}'");
        }
        sb.Append("},");
        sb.Append($"dissolved:{(isDissolved ? "true" : "false")},");
        // Dissolution year (0 = still active), on the report's post-warmup axis (same shift as
        // founded). Lets the map's time-scrubber show a House during its actual lifespan
        // [founded, dissolvedYear) instead of hiding every house that ever dissolved.
        int dissolvedYear = h.DissolvedDay.HasValue
            ? System.Math.Max(0, h.DissolvedDay.Value / EconomySim.Core.InGameDate.DaysPerYear - ClockYearAtReportStart)
            : 0;
        sb.Append($"dissolvedYear:{dissolvedYear},");
        // Per-snapshot history — empty arrays if this House was never captured (shouldn't happen).
        sb.Append("hist:{");
        if (_houseHistory.TryGetValue(id, out var hh))
        {
            sb.Append($"years:[{string.Join(",", hh.Years)}],");
            sb.Append($"ruler:[{string.Join(",", hh.RulingClanId)}],");
            sb.Append($"branches:[{string.Join(",", hh.BranchCount)}],");
            sb.Append($"vassals:[{string.Join(",", hh.VassalCount)}],");
            sb.Append($"members:[{string.Join(",", hh.MemberClans)}],");
            sb.Append($"combat:[{string.Join(",", hh.Combat)}],");
            sb.Append($"setts:[{string.Join(",", hh.Settlements)}],");
            sb.Append($"tribute:[{string.Join(",", hh.CumTribute)}],");
            // Per-snapshot member rosters (branch + vassal ids) for the popup's year scrubber.
            sb.Append("branchRoster:[");
            for (int k = 0; k < hh.BranchRoster.Count; k++) { if (k > 0) sb.Append(','); sb.Append('[').Append(string.Join(",", hh.BranchRoster[k])).Append(']'); }
            sb.Append("],vassalRoster:[");
            for (int k = 0; k < hh.VassalRoster.Count; k++) { if (k > 0) sb.Append(','); sb.Append('[').Append(string.Join(",", hh.VassalRoster[k])).Append(']'); }
            // Vassal loyalty: average trend + per-vassal values aligned with vassalRoster.
            sb.Append("],loyaltyAvg:[").Append(string.Join(",", hh.VassalLoyaltyAvg));
            sb.Append("],loyaltyRoster:[");
            for (int k = 0; k < hh.VassalLoyaltyRoster.Count; k++) { if (k > 0) sb.Append(','); sb.Append('[').Append(string.Join(",", hh.VassalLoyaltyRoster[k])).Append(']'); }
            sb.Append("]");
        }
        sb.Append("}");
        // House event log — flat chronological [yearOnReportAxis, "text"] pairs (founding, vassals
        // joining/defecting/absorbed, succession, dissolution). Years shifted onto the post-warmup
        // axis to match the scrubber. Single quotes/backslashes/newlines stripped for safe embedding.
        // In a WINDOWED run, only the FIRST segment emits a house's pre-window history; later
        // segments emit just the events that occurred WITHIN their own window. Otherwise every
        // segment re-dumps the house's whole back-catalog clamped to year 0, making the house look
        // "re-founded" at each 2000y boundary. (IsFirstWindow defaults true, so a single/CLI report
        // keeps the full log.)
        sb.Append(",log:[");
        bool firstEv = true;
        foreach (var ev in h.Events)
        {
            if (!IsFirstWindow && ev.Year < ClockYearAtReportStart) continue;  // belongs to an earlier segment
            if (!firstEv) sb.Append(',');
            firstEv = false;
            int evY = System.Math.Max(0, ev.Year - ClockYearAtReportStart);
            string txt = ev.Text.Replace("\\", "").Replace("'", "").Replace("\n", " ").Replace("\r", "");
            sb.Append('[').Append(evY).Append(",'").Append(txt).Append("']");
        }
        sb.Append("]");
        sb.AppendLine("},");
    }

    private void WritePerfDataJs(StringBuilder sb)
    {
        // True measured wall = sum of the per-window real-time seconds (outer Stopwatch),
        // independent of the per-system CPU bars (which over-count the parallel groups).
        double totalWallSec = _periodTimings.Sum(p => p.Seconds);
        sb.AppendLine($"const TOTAL_WALL_SEC = {totalWallSec:0.#};");

        sb.Append("const SYSTEM_TIMINGS = [");
        foreach (var (name, ms) in _systemTimings.OrderByDescending(kv => kv.Value))
            sb.Append($"['{name.Replace("'", "")}',{ms:0}],");
        sb.AppendLine("];");

        sb.Append("const SUBPHASE_TIMINGS = [");
        foreach (var (name, ms) in _subPhaseTimings.OrderByDescending(kv => kv.Value))
            sb.Append($"['{name.Replace("'", "")}',{ms:0}],");
        sb.AppendLine("];");

        sb.Append("const WINDOW_TIMINGS = [");
        foreach (var (start, end, seconds) in _periodTimings)
        {
            int years = end - start;
            double msPerYear = years > 0 ? seconds * 1000.0 / years : 0;
            sb.Append($"{{label:'Y{start}-Y{end}',msPerYear:{msPerYear:0.#}}},");
        }
        sb.AppendLine("];");

        // Per-window phase deltas: {label, phases: {phaseName: msPerYear, ...}}
        sb.AppendLine("const WINDOW_PHASES = [");
        foreach (var (start, end, deltas) in _perWindowPhases)
        {
            int years = end - start;
            sb.Append($"  {{label:'Y{start}-Y{end}',phases:{{");
            foreach (var (phase, ms) in deltas)
            {
                double msPerYear = years > 0 ? ms / years : 0;
                sb.Append($"'{phase.Replace("'", "")}':{msPerYear:0.#},");
            }
            sb.AppendLine("}},");
        }
        sb.AppendLine("];");
    }

    private static void WriteTabJs(StringBuilder sb)
    {
        sb.Append(@"
function showTab(name) {
  document.querySelectorAll('.tab-content').forEach(el => el.classList.remove('active'));
  document.querySelectorAll('.tab-btn').forEach(el => el.classList.remove('active'));
  document.getElementById('tab-' + name).classList.add('active');
  event.target.classList.add('active');
  if (name === 'perf'  && !window._perfRendered)  { renderPerf();  window._perfRendered  = true; }
  if (name === 'clans' && !window._clansInit)     { populateClanList(); window._clansInit = true; }
  if (name === 'settlements' && !window._settsInit) { populateSettList(); window._settsInit = true; }
  if (name === 'biz'   && !window._bizRendered)   { renderBiz();   window._bizRendered   = true; }
  if (name === 'trade' && !window._tradeRendered) { renderTrade(); window._tradeRendered = true; }
  if (name === 'cultivators' && !window._cultRendered) { renderCultivators(); window._cultRendered = true; }
}

const CLAN_COLORS = {
  members:'#7bd', silver:'#dca', food:'#cd6', cloth:'#88f',
  sentiment:'#fa6', biz:'#9bd', settlements:'#fac',
  taxIn:'#7d8', taxPaid:'#e87', wages:'#c8d'
};

function populateClanList() {
  const sel = document.getElementById('clan-select');
  const onlySurvivors = document.getElementById('clan-only-survivors').checked;
  const sortBy = document.getElementById('clan-sort').value;
  const prev = sel.value;
  sel.innerHTML = '';
  let entries = Object.entries(CLAN_DATA);
  if (onlySurvivors)
    entries = entries.filter(([id, d]) => d.members[d.members.length - 1] > 0);
  function clanPower(d) {
    if (!d.atQi || d.atQi.length === 0) return 0;
    const i = d.atQi.length - 1;
    // Matches BanditrySystem.RealmCombatStrength — the same weights the sim uses for actual
    // combat. Qi Refining is excluded (combat-useless per sim). One Spirit Severing literally
    // outperforms 30,000 Foundation cultivators in a real fight, so the ranking reflects that.
    return (d.atFound[i]||0)*1
         + (d.atCore[i] ||0)*30
         + (d.atNasc[i] ||0)*1000
         + (d.atSever[i]||0)*30000
         + (d.atDao[i]  ||0)*1000000
         + (d.atImm[i]  ||0)*30000000
         + (d.atTrue[i] ||0)*1000000000
         + (d.atLord[i] ||0)*30000000000;
  }
  entries.sort((a, b) => {
    const da = a[1], db = b[1];
    if (sortBy === 'name') return da.surname.localeCompare(db.surname);
    if (sortBy === 'members') return db.members[db.members.length-1] - da.members[da.members.length-1];
    if (sortBy === 'settlements') return db.settlements[db.settlements.length-1] - da.settlements[da.settlements.length-1];
    if (sortBy === 'power') return clanPower(db) - clanPower(da);
    return db.silver[db.silver.length-1] - da.silver[da.silver.length-1];
  });
  for (const [id, d] of entries) {
    const opt = document.createElement('option');
    opt.value = id;
    const last = d.members.length - 1;
    const originLabel = d.origin ? ` — ${d.origin}` : '';
    const powerSuffix = (sortBy === 'power') ? ` — power ${clanPower(d).toLocaleString()}` : '';
    opt.textContent = `${d.surname} (id ${id})${originLabel} — ${d.members[last]} members, ${d.silver[last].toLocaleString()}s, ${d.settlements[last]} sett${powerSuffix}`;
    sel.appendChild(opt);
  }
  if (prev && CLAN_DATA[prev]) sel.value = prev;
  renderClan();
}

// Jump straight to a clan by id. If the clan exists but isn't in the dropdown
// (e.g. dissolved while the survivors-only filter is on), broaden the filter
// and repopulate so the option becomes selectable.
function selectClanById() {
  const inputEl = document.getElementById('clan-id-lookup');
  const raw = inputEl.value.trim();
  if (raw === '') return;
  const id = String(parseInt(raw, 10));
  if (!CLAN_DATA[id]) {
    alert(`No clan with id ${raw} in this report.`);
    return;
  }
  const sel = document.getElementById('clan-select');
  // If id isn't currently in the dropdown, broaden the filter and try again.
  let option = Array.from(sel.options).find(o => o.value === id);
  if (!option) {
    document.getElementById('clan-only-survivors').checked = false;
    populateClanList();
    option = Array.from(sel.options).find(o => o.value === id);
  }
  if (option) {
    sel.value = id;
    renderClan();
  }
}

let _clanCharts = {};
function renderClan() {
  const sel = document.getElementById('clan-select');
  if (!sel.value) return;
  const d = CLAN_DATA[sel.value];
  const last = d.members.length - 1;
  document.getElementById('clan-summary').innerHTML =
    `<span><b>${d.surname}</b> family (id ${sel.value})</span>` +
    `<span>Origin: <b>${d.origin || '?'}</b></span>` +
    `<span>Members: <b>${d.members[last]}</b></span>` +
    `<span>Silver: <b>${d.silver[last].toLocaleString()}</b></span>` +
    `<span>Food / cloth: <b>${d.food[last]} / ${d.cloth[last]}</b></span>` +
    `<span>Sentiment: <b>${d.sentiment[last]}</b></span>` +
    `<span>Biz / setts: <b>${d.biz[last]} / ${d.settlements[last]}</b></span>` +
    `<span>Cultivators: <b>${d.cultivators[last]}</b> (Mortal ${d.atMortal[last]}, QiRefining ${d.atQi[last]})</span>` +
    `<span>Spirit herbs: <b>${d.herbsHeld[last]}</b> / target ${d.herbDemand[last]}</span>` +
    `<span>Pills: <b>${d.pills[last]}</b></span>` +
    `<span>Avg vitality: <b>${d.avgVit[last]}</b></span>`;
  drawClanChart('clan-members', 'Members over time', d.years, d.members, CLAN_COLORS.members);
  drawClanChart('clan-silver', 'Silver over time', d.years, d.silver, CLAN_COLORS.silver);
  drawClanMulti('clan-food', 'Food: held vs demand (12 mo target)', d.years, [
    {label:'Food held', data:d.food, color:CLAN_COLORS.food},
    {label:'Food target', data:d.foodDemand, color:'#666'},
  ]);
  drawClanMulti('clan-cloth', 'Cloth: held vs demand (5/member target)', d.years, [
    {label:'Cloth held', data:d.cloth, color:CLAN_COLORS.cloth},
    {label:'Cloth target', data:d.clothDemand, color:'#666'},
  ]);
  drawClanChart('clan-sentiment', 'Sentiment (0-100)', d.years, d.sentiment, CLAN_COLORS.sentiment);
  drawClanMulti('clan-biz-breakdown', 'Businesses by kind + settlements', d.years, [
    {label:'Farms',         data:d.farms,        color:'#cd6'},
    {label:'Weavers',       data:d.weavers,      color:'#88f'},
    {label:'HerbGardens',   data:d.herbGardens,  color:'#bf8'},
    {label:'SpiritFarms',   data:d.spiritFarms,  color:'#9fd'},
    {label:'Storefronts',   data:d.stores,       color:'#7d8'},
    {label:'TradingPosts',  data:d.tradingPosts, color:'#fac'},
    {label:'Caravans',      data:d.caravans,     color:'#fa6'},
    {label:'SilverMines',   data:d.silverMines,  color:'#dca'},
    {label:'AlchemyShops',  data:d.alchemy,      color:'#c8d'},
    {label:'Settlements',   data:d.settlements,  color:'#fac'},
  ]);
  drawClanMulti('clan-tax', 'Cumulative tax in / paid', d.years, [
    {label:'Tax in (owner)', data:d.taxIn, color:CLAN_COLORS.taxIn},
    {label:'Tax paid (tenant)', data:d.taxPaid, color:CLAN_COLORS.taxPaid},
  ]);
  drawClanChart('clan-wages', 'Cumulative wages paid', d.years, d.wages, CLAN_COLORS.wages);
  drawClanMulti('clan-pills', 'Pills: held vs desire-based target', d.years, [
    {label:'Pills held', data:d.pills, color:'#fa6'},
    {label:'Pill target', data:d.pillDemand, color:'#666'},
  ]);
  drawClanMulti('clan-vitality', 'Avg Vitality + Pill Desire', d.years, [
    {label:'Avg Vitality', data:d.avgVit, color:'#7d8'},
    {label:'Pill Desire (0-100)', data:d.pillDesire, color:'#fa6'},
  ]);
  drawClanMortalPopStacked('clan-mortalpop', 'Mortal population by age bracket (abstracted)', d.years, d);

  // Budget = period-over-period deltas of EVERY silver stream we track. Inflow positive,
  // outflow negative. Net should sum to the actual silver-on-hand delta — finally.
  const yrs = d.years;
  const dlt = (arr) => arr.map((v, i) => v - (i > 0 ? arr[i-1] : 0));
  const earnedDelta = dlt(d.cumEarned);
  const spentDelta = dlt(d.cumSpent).map(v => -v);
  const wageInDelta = dlt(d.cumWageIncome);
  const wageOutDelta = dlt(d.cumBizWages).map(v => -v);
  const taxInDelta = dlt(d.taxIn);
  const taxOutDelta = dlt(d.taxPaid).map(v => -v);
  const settWagesDelta = dlt(d.wages).map(v => -v);
  const minedDelta = dlt(d.cumMined);
  const feeInDelta = dlt(d.cumFeeShareIn);
  const feeOutDelta = dlt(d.cumFeePaidOut).map(v => -v);
  const rentInDelta = dlt(d.cumRentRecv);
  const rentOutDelta = dlt(d.cumRentPaid).map(v => -v);
  const inheritDelta = dlt(d.cumInherited);
  const consignInDelta = dlt(d.cumConsignIn);
  const consignOutDelta = dlt(d.cumConsignOut).map(v => -v);
  const banditInDelta = dlt(d.cumBanditIn);
  const banditOutDelta = dlt(d.cumBanditOut).map(v => -v);
  const marketTaxInDelta = dlt(d.cumMarketTaxIn);
  const marketTaxOutDelta = dlt(d.cumMarketTaxOut).map(v => -v);
  const mergeInDelta = dlt(d.cumMergeIn);
  const kinGiftOutDelta = dlt(d.cumKinGiftOut).map(v => -v);
  const assetSaleInDelta = dlt(d.cumAssetSaleIn);
  const assetBuyOutDelta = dlt(d.cumAssetBuyOut).map(v => -v);
  const foreignTradeOutDelta = dlt(d.cumForeignTradeOut).map(v => -v);
  const tributeInDelta = dlt(d.cumTributeIn);
  const tributeOutDelta = dlt(d.cumTributeOut).map(v => -v);
  const netDelta = yrs.map((_, i) =>
    earnedDelta[i] + spentDelta[i] + wageInDelta[i] + wageOutDelta[i] +
    taxInDelta[i] + taxOutDelta[i] + settWagesDelta[i] + minedDelta[i] +
    feeInDelta[i] + feeOutDelta[i] + rentInDelta[i] + rentOutDelta[i] +
    inheritDelta[i] + consignInDelta[i] + consignOutDelta[i] +
    banditInDelta[i] + banditOutDelta[i] +
    marketTaxInDelta[i] +
    mergeInDelta[i] + kinGiftOutDelta[i] + assetSaleInDelta[i] + assetBuyOutDelta[i] +
    foreignTradeOutDelta[i] + tributeInDelta[i] + tributeOutDelta[i]);
    // NOTE: marketTaxOutDelta is deliberately NOT summed -- the sellers CumEarnedSelling already
    // records proceeds NET of the 7 percent market tax, so the tax is baked into Selling earned.
    // Adding it again double-counted (it was the entire residual gap at 1000y). It stays below
    // as a labeled memo line so the sellers tax burden is still visible.
  // Reconciliation line: the modeled flows above should equal the clans actual silver-on-hand
  // change. Whatever is left over is the OPENING BALANCE (the year-0 endowment, which is not a
  // flow) plus sub-unit rounding from integer splits. Carry it explicitly so the stacked bars
  // provably sum to real silver, and make Net the ground-truth silver delta (gap == 0 by build).
  const actualSilverDelta = dlt(d.silver);
  const reconDelta = actualSilverDelta.map((v, i) => v - netDelta[i]);
  drawClanMulti('clan-budget', 'Budget per period (all silver flows, inflow + / outflow −)', yrs, [
    {label:'Selling earned',      data:earnedDelta,     color:'#7d8'},
    {label:'Wage income',         data:wageInDelta,     color:'#bf8'},
    {label:'Tax in (as owner)',   data:taxInDelta,      color:'#9bd'},
    {label:'Market tax (7%, owner)', data:marketTaxInDelta, color:'#5fa'},
    {label:'Silver mined',        data:minedDelta,      color:'#dca'},
    {label:'Rent received',       data:rentInDelta,     color:'#5cc'},
    {label:'Fee share (region)',  data:feeInDelta,      color:'#9c9'},
    {label:'Consign fees in',     data:consignInDelta,  color:'#cdc'},
    {label:'Inheritance',         data:inheritDelta,    color:'#9fa'},
    {label:'Banditry loot',       data:banditInDelta,   color:'#fc8'},
    {label:'Buying spent',        data:spentDelta,      color:'#e87'},
    {label:'Biz wages paid',      data:wageOutDelta,    color:'#c66'},
    {label:'Tax paid (tenant)',   data:taxOutDelta,     color:'#a8a'},
    {label:'Market tax paid (memo, in net sell)', data:marketTaxOutDelta, color:'#a55'},
    {label:'Settlement wages',    data:settWagesDelta,  color:'#c8d'},
    {label:'Rent paid (tenant)',  data:rentOutDelta,    color:'#d77'},
    {label:'Build/upgrade fees',  data:feeOutDelta,     color:'#b86'},
    {label:'Consign fees out',    data:consignOutDelta, color:'#d99'},
    {label:'Banditry losses',     data:banditOutDelta,  color:'#c44'},
    {label:'Merge windfall',      data:mergeInDelta,    color:'#6c9'},
    {label:'Asset sale',          data:assetSaleInDelta,color:'#8d7'},
    {label:'Tribute in',          data:tributeInDelta,  color:'#7cc'},
    {label:'Kin gift out',        data:kinGiftOutDelta, color:'#b77'},
    {label:'Asset buy',           data:assetBuyOutDelta,color:'#c87'},
    {label:'Foreign-trade fee',   data:foreignTradeOutDelta, color:'#a76'},
    {label:'Tribute out',         data:tributeOutDelta, color:'#b67'},
    {label:'Opening bal + rounding', data:reconDelta,   color:'#888'},
    {label:'Net (= actual silver Δ)', data:actualSilverDelta, color:'#fff'},
  ]);
  drawClanMulti('clan-cumflow', 'Cumulative cashflow (all streams)', yrs, [
    {label:'Earned (sell)',      data:d.cumEarned,       color:'#7d8'},
    {label:'Wage income',        data:d.cumWageIncome,   color:'#bf8'},
    {label:'Tax revenue',        data:d.taxIn,           color:'#9bd'},
    {label:'Market tax in (7%)', data:d.cumMarketTaxIn,  color:'#5fa'},
    {label:'Silver mined',       data:d.cumMined,        color:'#dca'},
    {label:'Rent received',      data:d.cumRentRecv,     color:'#5cc'},
    {label:'Fee share',          data:d.cumFeeShareIn,   color:'#9c9'},
    {label:'Consign fees in',    data:d.cumConsignIn,    color:'#cdc'},
    {label:'Inheritance',        data:d.cumInherited,    color:'#9fa'},
    {label:'Banditry loot',      data:d.cumBanditIn,     color:'#fc8'},
    {label:'Spent (buy)',        data:d.cumSpent,        color:'#e87'},
    {label:'Biz wages',          data:d.cumBizWages,     color:'#c66'},
    {label:'Tax paid',           data:d.taxPaid,         color:'#a8a'},
    {label:'Market tax paid (memo)', data:d.cumMarketTaxOut, color:'#a55'},
    {label:'Settlement wages',   data:d.wages,           color:'#c8d'},
    {label:'Rent paid',          data:d.cumRentPaid,     color:'#d77'},
    {label:'Build/upgrade fees', data:d.cumFeePaidOut,   color:'#b86'},
    {label:'Consign fees out',   data:d.cumConsignOut,   color:'#d99'},
    {label:'Banditry losses',    data:d.cumBanditOut,    color:'#c44'},
    {label:'Merge windfall',     data:d.cumMergeIn,      color:'#6c9'},
    {label:'Asset sale in',      data:d.cumAssetSaleIn,  color:'#8d7'},
    {label:'Tribute in',         data:d.cumTributeIn,    color:'#7cc'},
    {label:'Kin gift out',       data:d.cumKinGiftOut,   color:'#b77'},
    {label:'Asset buy out',      data:d.cumAssetBuyOut,  color:'#c87'},
    {label:'Foreign-trade fee',  data:d.cumForeignTradeOut, color:'#a76'},
    {label:'Tribute out',        data:d.cumTributeOut,   color:'#b67'},
  ]);

  // Per-item earned / spent — how much each clan made selling food / cloth / herb / pills.
  // Sells on the left, buys mirrored as outflow on the right.
  drawClanMulti('clan-earned-by-item', 'Cumulative silver earned, per item', yrs, [
    {label:'Food',         data:d.earnFood,   color:'#cd6'},
    {label:'Cloth',        data:d.earnCloth,  color:'#88f'},
    {label:'Common herb',  data:d.earnCHerb,  color:'#bf8'},
    {label:'Spirit herb',  data:d.earnSHerb,  color:'#9fd'},
    {label:'Mortal pill',  data:d.earnPill,   color:'#fa6'},
  ]);
  drawClanMulti('clan-spent-by-item', 'Cumulative silver spent, per item', yrs, [
    {label:'Food',         data:d.spendFood,  color:'#cd6'},
    {label:'Cloth',        data:d.spendCloth, color:'#88f'},
    {label:'Common herb',  data:d.spendCHerb, color:'#bf8'},
    {label:'Spirit herb',  data:d.spendSHerb, color:'#9fd'},
    {label:'Mortal pill',  data:d.spendPill,  color:'#fa6'},
  ]);

  // Karma — +ve = righteous, -ve = demonic. Currently only banditry shifts it (-10 per raid).
  drawClanChart('clan-karma', 'Karma over time (positive=righteous / negative=demonic)', yrs, d.karma, '#c9d');

  // Spirit herbs held vs demand — see whether the clan is feeding its cultivators.
  drawClanMulti('clan-herbs', 'Spirit herbs: held vs demand (6 mo per cultivator)', yrs, [
    {label:'Spirit herbs held', data:d.herbsHeld, color:'#9fd'},
    {label:'Demand target', data:d.herbDemand, color:'#666'},
  ]);

  // Realm distribution over time — all 10 realms tracked. Toggle individual lines via the
  // Chart.js legend if it gets noisy.
  drawClanMulti('clan-realms', 'Cultivation: members by realm', yrs, [
    {label:'Total',           data:d.cultivators, color:'#9fd'},
    {label:'Mortal',          data:d.atMortal,    color:'#888'},
    {label:'Qi Refining',     data:d.atQi,        color:'#fa6'},
    {label:'Foundation',      data:d.atFound,     color:'#cd6'},
    {label:'Core Formation',  data:d.atCore,      color:'#7d8'},
    {label:'Nascent Soul',    data:d.atNasc,      color:'#8be'},
    {label:'Spirit Severing', data:d.atSever,     color:'#88f'},
    {label:'Dao Seeking',     data:d.atDao,       color:'#c8d'},
    {label:'Immortal Ascension', data:d.atImm,    color:'#fac'},
    {label:'True Immortal',   data:d.atTrue,      color:'#dca'},
    {label:'Dao Lord',        data:d.atLord,      color:'#fff'},
  ]);

  // 7 Sins for this clan — see how this clan's personality drifted vs the global average.
  drawClanMulti('clan-sins', '7 Sins over time (0-100; 50 = baseline)', yrs, [
    {label:'Pride',    data:d.pride,    color:'#d88'},
    {label:'Greed',    data:d.greed,    color:'#dc6'},
    {label:'Lust',     data:d.lust,     color:'#c8d'},
    {label:'Envy',     data:d.envy,     color:'#6c8'},
    {label:'Gluttony', data:d.gluttony, color:'#cb8'},
    {label:'Wrath',    data:d.wrath,    color:'#e54'},
    {label:'Sloth',    data:d.sloth,    color:'#888'},
  ]);

  // Banditry diagnostic — attempts vs loot. Gap between the two = failed/aborted raids.
  drawClanMulti('clan-banditry', 'Banditry: attempts vs successful loot', yrs, [
    {label:'Raid attempts (cum)', data:d.raidAttempts, color:'#fc8'},
    {label:'Silver looted (cum)', data:d.cumBanditIn,  color:'#7d8'},
  ]);

  // Diplomacy summary — current allies + enemies as chip lists.
  const allyChips = (d.allies && d.allies.length > 0)
    ? d.allies.map(n => `<span style='display:inline-block;padding:2px 8px;margin:2px;background:#1a3a1a;color:#9d9;border-radius:3px'>${n}</span>`).join(' ')
    : `<span style='color:#888'>none</span>`;
  const enemyChips = (d.enemies && d.enemies.length > 0)
    ? d.enemies.map(n => `<span style='display:inline-block;padding:2px 8px;margin:2px;background:#3a1a1a;color:#d99;border-radius:3px'>${n}</span>`).join(' ')
    : `<span style='color:#888'>none</span>`;
  document.getElementById('clan-diplomacy').innerHTML =
    `<div><b>Allies (${d.allies ? d.allies.length : 0}):</b> ${allyChips}</div>` +
    `<div style='margin-top:8px'><b>Enemies (${d.enemies ? d.enemies.length : 0}):</b> ${enemyChips}</div>`;

  // Settlement event log — filterable, expandable. Stash full list globally so the expand
  // button can open it in a new tab.
  window._currentClanSettEvents = d.settEvents || [];
  window._currentClanSurname = d.surname || '';
  renderClanEventsFiltered();
}

function classifyEvent(e) {
  // Crude string-match classification by event label substring.
  if (e.includes('CONQUERED') || e.includes('LOST to conquest') || e.includes('Defended ') || e.includes('Failed conquest')) return 'conquest';
  if (e.includes('First-claimed') || e.includes('Bought') || e.includes('Sold')) return 'trade';
  if (e.includes('ABSORBED') || e.includes('MERGED INTO')) return 'merge';
  if (e.includes('raided') || e.includes('RAIDED') || e.includes('Repelled raid') || e.includes('Failed raid')) return 'raid';
  if (e.includes('PLAGUE')) return 'plague';
  return 'other';
}
window._clanEventFilters = window._clanEventFilters || {conquest:true, trade:true, merge:true, raid:true, plague:true, other:true};

function toggleEventFilter(kind) {
  window._clanEventFilters[kind] = !window._clanEventFilters[kind];
  renderClanEventsFiltered();
}

function renderClanEventsFiltered() {
  const events = window._currentClanSettEvents || [];
  const filters = window._clanEventFilters;
  const filtered = events.filter(e => filters[classifyEvent(e)] !== false);
  const totalCount = events.length;
  const showCount = Math.min(50, filtered.length);
  const recent = filtered.slice(-showCount).reverse(); // newest first

  function btn(kind, label, color) {
    const on = filters[kind] !== false;
    return `<button data-filter-kind='${kind}' style='margin:0 4px;padding:3px 8px;border:1px solid #25252e;background:${on?color:'#1c1c25'};color:${on?'#fff':'#777'};cursor:pointer;border-radius:3px;font-size:11px'>${label}</button>`;
  }
  let html = `<div style='margin-bottom:8px'>
    Show: ${btn('conquest','Conquest','#7a4040')} ${btn('trade','Trade','#406a8a')} ${btn('merge','Merge','#7a5a7a')} ${btn('raid','Raid','#a06030')} ${btn('plague','Plague','#5a7050')} ${btn('other','Other','#404040')}
    <span style='color:#777;margin-left:12px'>${filtered.length} of ${totalCount} events match filter; showing newest ${recent.length}.</span>
    <button id='clan-events-expand' style='float:right;padding:3px 10px;border:1px solid #4a4a55;background:#2a2a35;color:#fff;cursor:pointer;border-radius:3px;font-size:11px'>Expand full log →</button>
  </div>`;
  if (recent.length === 0) html += `<div style='color:#777'>No events matching filter.</div>`;
  else html += recent.map(e => `<div>${e}</div>`).join('');
  const container = document.getElementById('clan-sett-events');
  container.innerHTML = html;
  // Wire handlers AFTER innerHTML — avoids HTML-attribute-quoting hell with nested quotes.
  container.querySelectorAll('button[data-filter-kind]').forEach(b => {
    b.addEventListener('click', () => toggleEventFilter(b.getAttribute('data-filter-kind')));
  });
  const expand = container.querySelector('#clan-events-expand');
  if (expand) expand.addEventListener('click', openFullEventLog);
}

function openFullEventLog() {
  const events = window._currentClanSettEvents || [];
  const filters = window._clanEventFilters;
  const filtered = events.filter(e => filters[classifyEvent(e)] !== false);
  const surname = window._currentClanSurname || 'clan';
  const w = window.open('', '_blank');
  if (!w) { alert('Pop-up blocked — allow pop-ups for this page'); return; }
  const html = `<!doctype html><html><head><title>Full event log: ${surname}</title>
    <style>body{background:#14141a;color:#ddd;font-family:Segoe UI,sans-serif;padding:20px;font-size:12px;line-height:1.6}
    h1{font-size:18px;color:#fff}div.ev{padding:2px 0;border-bottom:1px solid #25252e}</style></head>
    <body><h1>${surname} — full event log (${filtered.length} of ${events.length} events; filtered as currently set)</h1>
    ${filtered.map(e => `<div class='ev'>${e}</div>`).join('')}
    </body></html>`;
  w.document.write(html);
  w.document.close();
}

function drawClanChart(id, title, years, data, color) {
  if (_clanCharts[id]) _clanCharts[id].destroy();
  _clanCharts[id] = new Chart(document.getElementById(id), {
    type: 'line',
    data: {labels: years, datasets: [{label:title, data:data, borderColor:color, backgroundColor:color+'33', pointRadius:0, borderWidth:1.5, fill:false}]},
    options: {plugins:{title:{display:true,text:title,color:'#ddd'},legend:{display:false}}, scales:{x:{ticks:{color:'#999',maxTicksLimit:12},grid:{color:'#333'}},y:{ticks:{color:'#999'},grid:{color:'#333'}}}}
  });
}

function drawClanMulti(id, title, years, series) {
  if (_clanCharts[id]) _clanCharts[id].destroy();
  _clanCharts[id] = new Chart(document.getElementById(id), {
    type: 'line',
    data: {labels: years, datasets: series.map(s => ({label:s.label, data:s.data, borderColor:s.color, backgroundColor:s.color+'33', pointRadius:0, borderWidth:1.5, fill:false}))},
    options: {plugins:{title:{display:true,text:title,color:'#ddd'},legend:{labels:{color:'#bbb'}}}, scales:{x:{ticks:{color:'#999',maxTicksLimit:12},grid:{color:'#333'}},y:{ticks:{color:'#999'},grid:{color:'#333'}}}}
  });
}

// Stacked area chart of the four mortal age brackets — shows total mortal pop with each
// bracket's contribution visible. Useful for spotting demographic crises (e.g. plague wipe
// of children, or famine that hits adult bracket without elders).
function drawClanMortalPopStacked(id, title, years, d) {
  if (_clanCharts[id]) _clanCharts[id].destroy();
  if (!d.mpopChild) return;
  const datasets = [
    {label:'Child (0-12)',      data:d.mpopChild, backgroundColor:'#7bd', borderColor:'#7bd', borderWidth:1, pointRadius:0, fill:true},
    {label:'Adolescent (13-17)',data:d.mpopAdol,  backgroundColor:'#cd6', borderColor:'#cd6', borderWidth:1, pointRadius:0, fill:true},
    {label:'Adult (18-59)',     data:d.mpopAdult, backgroundColor:'#9c8', borderColor:'#9c8', borderWidth:1, pointRadius:0, fill:true},
    {label:'Elder (60+)',       data:d.mpopElder, backgroundColor:'#c97', borderColor:'#c97', borderWidth:1, pointRadius:0, fill:true},
  ];
  _clanCharts[id] = new Chart(document.getElementById(id), {
    type: 'line',
    data: {labels: years, datasets: datasets},
    options: {
      plugins:{title:{display:true,text:title,color:'#ddd'},legend:{labels:{color:'#bbb'}}},
      scales:{x:{ticks:{color:'#999',maxTicksLimit:12},grid:{color:'#333'}},
              y:{stacked:true,ticks:{color:'#999'},grid:{color:'#333'}}}
    }
  });
}

// ── Settlements tab ──
const SETT_KIND_ORDER = {'City':0, 'Town':1, 'Village':2};
function populateSettList() {
  const sel = document.getElementById('sett-select');
  const sortBy = document.getElementById('sett-sort').value;
  const prev = sel.value;
  sel.innerHTML = '';
  let entries = Object.entries(SETT_DATA);
  entries.sort((a, b) => {
    const da = a[1], db = b[1];
    if (sortBy === 'kind') {
      const ka = SETT_KIND_ORDER[da.kind] ?? 99;
      const kb = SETT_KIND_ORDER[db.kind] ?? 99;
      if (ka !== kb) return ka - kb;
      return da.name.localeCompare(db.name);
    }
    if (sortBy === 'tenants') {
      return db.tenants[db.tenants.length-1] - da.tenants[da.tenants.length-1];
    }
    if (sortBy === 'cash') {
      return db.cashFlow[db.cashFlow.length-1] - da.cashFlow[da.cashFlow.length-1];
    }
    return da.name.localeCompare(db.name);
  });
  for (const [id, s] of entries) {
    const opt = document.createElement('option');
    opt.value = id;
    const last = s.years.length - 1;
    const regionLabel = s.region ? ` — ${s.region}` : '';
    opt.textContent = `${s.name} (${s.kind})${regionLabel} — owner: ${s.ownerName[last]}, tenants: ${s.tenants[last]}, cash flow ${s.cashFlow[last].toLocaleString()}s`;
    sel.appendChild(opt);
  }

  // Rankings strip — top 10 settlements by cumulative market silver flow.
  const ranked = Object.entries(SETT_DATA)
    .map(([id, s]) => ({id, s, cf: s.cashFlow[s.cashFlow.length-1]}))
    .sort((a, b) => b.cf - a.cf)
    .slice(0, 10);
  let html = '<b>Top 10 markets by cumulative cash flow:</b><br>';
  for (let i = 0; i < ranked.length; i++) {
    const r = ranked[i];
    const last = r.s.years.length - 1;
    const regionStr = r.s.region ? ` [${r.s.region}]` : '';
    html += `${i+1}. ${r.s.name} (${r.s.kind})${regionStr} — ${r.cf.toLocaleString()}s flowed; owner ${r.s.ownerName[last]}<br>`;
  }
  document.getElementById('sett-rankings').innerHTML = html;

  if (prev && SETT_DATA[prev]) sel.value = prev;
  renderSett();
}

let _settCharts = {};
function renderSett() {
  const sel = document.getElementById('sett-select');
  if (!sel.value) return;
  const s = SETT_DATA[sel.value];
  const last = s.years.length - 1;
  const allyStr = (s.allies && s.allies.length > 0) ? s.allies.join(', ') : 'none';
  document.getElementById('sett-summary').innerHTML =
    `<span><b>${s.name}</b> (${s.kind})</span>` +
    `<span>Region: <b>${s.region || '?'}</b></span>` +
    `<span>Owner: <b>${s.ownerName[last]}</b></span>` +
    `<span>Defender allies: <b>${allyStr}</b></span>` +
    `<span>Governor: <b>${s.governor[last] ? 'yes' : 'no'}</b></span>` +
    `<span>Workers: <b>${s.workers[last]}</b></span>` +
    `<span>Tenants: <b>${s.tenants[last]}</b></span>` +
    `<span>Silver mine: <b>${s.silverMine[last] ? 'yes' : 'no'}</b></span>` +
    `<span>Forage: <b>${s.foragePool[last]} / ${s.forageCap[last]}</b></span>` +
    `<span>Cum cash flow: <b>${s.cashFlow[last].toLocaleString()}</b></span>` +
    `<span>Market: <b>F${s.foodMarketQty[last]}@${s.foodPrice[last]}</b>, ` +
      `<b>C${s.clothMarketQty[last]}@${s.clothPrice[last]}</b>, ` +
      `<b>P${s.pillMarketQty[last]}@${s.pillPrice[last]}</b>, ` +
      `<b>SH${s.herbMarketQty[last]}@${s.herbPrice[last]}</b>, ` +
      `<b>CH${(s.cherbMarketQty?s.cherbMarketQty[last]:0)}@${(s.cherbPrice?s.cherbPrice[last]:0)}</b></span>`;

  // Ownership history — spans of contiguous ownership rendered with NAMES, not IDs.
  let oh = '<b>Ownership history</b><br>';
  if (!s.ownerHistory || s.ownerHistory.length === 0) oh += '<span style=\'color:#777\'>(no transitions)</span>';
  else oh += s.ownerHistory.map(line => `<div>${line}</div>`).join('');
  document.getElementById('sett-ownership-history').innerHTML = oh;

  drawSettChart('sett-owner', 'Owner clan id over time (−1 = unowned)', s.years, s.ownerId, '#fac');
  drawSettMulti('sett-staffing', 'Staffing: governor + workers', s.years, [
    {label:'Governor present', data:s.governor, color:'#7d8'},
    {label:'Workers',          data:s.workers,  color:'#fa6'},
  ]);
  drawSettMulti('sett-tenants', 'Tenant biz + silver mine flag', s.years, [
    {label:'Tenant biz',  data:s.tenants,    color:'#9bd'},
    {label:'Silver mine', data:s.silverMine, color:'#dca'},
  ]);
  drawSettMulti('sett-forage', 'Forage pool fullness', s.years, [
    {label:'Forage pool',     data:s.foragePool,   color:'#bf8'},
    {label:'Forage capacity', data:s.forageCap,    color:'#666'},
  ]);
  drawSettChart('sett-cashflow', 'Cumulative silver volume through this market', s.years, s.cashFlow, '#9fd');
  drawSettMulti('sett-marketqty', 'Market listings by item', s.years, [
    {label:'Food',         data:s.foodMarketQty,  color:'#cd6'},
    {label:'Cloth',        data:s.clothMarketQty, color:'#88f'},
    {label:'Pill',         data:s.pillMarketQty,  color:'#fa6'},
    {label:'Spirit Herb',  data:s.herbMarketQty,  color:'#9fd'},
    {label:'Common Herb',  data:s.cherbMarketQty || [], color:'#bf8'},
  ]);
  drawSettMulti('sett-marketprices', 'Avg price per item at this market', s.years, [
    {label:'Food $',         data:s.foodPrice,  color:'#cd6'},
    {label:'Cloth $',        data:s.clothPrice, color:'#88f'},
    {label:'Pill $',         data:s.pillPrice,  color:'#fa6'},
    {label:'Spirit Herb $',  data:s.herbPrice,  color:'#9fd'},
    {label:'Common Herb $',  data:s.cherbPrice || [], color:'#bf8'},
  ]);
}

function drawSettChart(id, title, years, data, color) {
  if (_settCharts[id]) _settCharts[id].destroy();
  _settCharts[id] = new Chart(document.getElementById(id), {
    type: 'line',
    data: {labels: years, datasets: [{label:title, data:data, borderColor:color, backgroundColor:color+'33', pointRadius:0, borderWidth:1.5, fill:false}]},
    options: {plugins:{title:{display:true,text:title,color:'#ddd'},legend:{display:false}}, scales:{x:{ticks:{color:'#999',maxTicksLimit:12},grid:{color:'#333'}},y:{ticks:{color:'#999'},grid:{color:'#333'}}}}
  });
}

function drawSettMulti(id, title, years, series) {
  if (_settCharts[id]) _settCharts[id].destroy();
  _settCharts[id] = new Chart(document.getElementById(id), {
    type: 'line',
    data: {labels: years, datasets: series.map(s => ({label:s.label, data:s.data, borderColor:s.color, backgroundColor:s.color+'33', pointRadius:0, borderWidth:1.5, fill:false}))},
    options: {plugins:{title:{display:true,text:title,color:'#ddd'},legend:{labels:{color:'#bbb'}}}, scales:{x:{ticks:{color:'#999',maxTicksLimit:12},grid:{color:'#333'}},y:{ticks:{color:'#999'},grid:{color:'#333'}}}}
  });
}

function renderBiz() {
  // Years axis: we need the same downsampled years as everything else. CLAN_DATA[firstClan].years works.
  let firstClan = null;
  for (const k in CLAN_DATA) { firstClan = CLAN_DATA[k]; break; }
  if (!firstClan) return;
  const years = firstClan.years;
  const palette = ['#5a5a66','#88c4ff','#7d8','#fa6','#fc7']; // L1 gray → L5 warm
  function stackedArea(canvasId, kindKey, kindLabel) {
    const d = BIZ_LEVELS[kindKey];
    if (!d) return;
    new Chart(document.getElementById(canvasId), {
      type: 'line',
      data: {
        labels: years,
        datasets: [
          {label:'L1', data:d.l1, backgroundColor:palette[0], borderColor:palette[0], fill:true, stack:'lv'},
          {label:'L2', data:d.l2, backgroundColor:palette[1], borderColor:palette[1], fill:true, stack:'lv'},
          {label:'L3', data:d.l3, backgroundColor:palette[2], borderColor:palette[2], fill:true, stack:'lv'},
          {label:'L4', data:d.l4, backgroundColor:palette[3], borderColor:palette[3], fill:true, stack:'lv'},
          {label:'L5', data:d.l5, backgroundColor:palette[4], borderColor:palette[4], fill:true, stack:'lv'},
        ]
      },
      options: {
        responsive:true, maintainAspectRatio:false,
        plugins: {title:{display:true,text:kindLabel+' — count by level',color:'#ddd'},legend:{labels:{color:'#bbb'}}},
        scales: {x:{ticks:{color:'#999'},grid:{color:'#222'}},y:{stacked:true,ticks:{color:'#999'},grid:{color:'#222'}}},
        elements:{point:{radius:0}}
      }
    });
  }
  stackedArea('biz-farm-levels','Farm','Farms');
  stackedArea('biz-weaver-levels','Weaver','Weavers');
  stackedArea('biz-herbgarden-levels','HerbGarden','Herb Gardens');
  stackedArea('biz-spiritfarm-levels','SpiritFarm','Spirit Farms');
  stackedArea('biz-alchemy-levels','AlchemyShop','Alchemy Shops');
  stackedArea('biz-storefront-levels','Storefront','Storefronts');
  stackedArea('biz-tradingpost-levels','TradingPost','Trading Posts');
  stackedArea('biz-caravan-levels','Caravan','Caravans');
  stackedArea('biz-silvermine-levels','SilverMine','Silver Mines');
}

function renderTrade() {
  const root = document.getElementById('trade-tables');
  root.innerHTML = '';
  const items = Object.keys(TRADE_FLOWS);
  if (items.length === 0) { root.innerHTML='<div class=note>No trade flow data recorded.</div>'; return; }
  for (const item of items) {
    const matrix = TRADE_FLOWS[item];
    let max = 0;
    for (const row of matrix) for (const v of row) if (v > max) max = v;
    let totals = matrix.map(row => row.reduce((a,b) => a+b, 0));
    let grandTotal = totals.reduce((a,b) => a+b, 0);
    let h = `<h2 style='margin-top:20px'>${item} — total units moved: ${grandTotal.toLocaleString()}</h2>`;
    h += `<table style='width:100%;border-collapse:collapse;font-size:11px;margin-top:8px'>`;
    h += `<thead><tr style='background:#1f1f2a;color:#ddd'>`;
    h += `<th style='padding:4px 8px;text-align:left;border:1px solid #25252e'>Seller → Market</th>`;
    for (let c = 0; c < TRADE_REGIONS.length; c++)
      h += `<th style='padding:4px 8px;text-align:right;border:1px solid #25252e'>${TRADE_REGIONS[c]}</th>`;
    h += `<th style='padding:4px 8px;text-align:right;border:1px solid #25252e;background:#2a2a35'><b>Out total</b></th></tr></thead><tbody>`;
    for (let r = 0; r < TRADE_REGIONS.length; r++) {
      h += `<tr>`;
      h += `<td style='padding:4px 8px;border:1px solid #25252e;color:#ddd'><b>${TRADE_REGIONS[r]}</b></td>`;
      for (let c = 0; c < TRADE_REGIONS.length; c++) {
        const v = matrix[r][c];
        const intensity = max > 0 ? v / max : 0;
        const bg = v === 0 ? '#14141a' : (r === c ? `rgba(122,170,255,${0.15+intensity*0.6})` : `rgba(255,180,90,${0.15+intensity*0.6})`);
        h += `<td style='padding:4px 8px;border:1px solid #25252e;text-align:right;background:${bg};color:#ddd'>${v.toLocaleString()}</td>`;
      }
      h += `<td style='padding:4px 8px;border:1px solid #25252e;text-align:right;background:#2a2a35;color:#fff'><b>${totals[r].toLocaleString()}</b></td>`;
      h += `</tr>`;
    }
    h += `</tbody></table>`;
    root.innerHTML += h;
  }
}

function renderCultivators() {
  if (typeof CULT_DATA === 'undefined') return;
  const y = CULT_DATA.years;
  // Realm series — tiered colors, low to high.
  const realms = [
    {key:'qi',        label:'Qi Refining',         color:'#aaa'},
    {key:'foundation',label:'Foundation',          color:'#fa6'},
    {key:'core',      label:'Core Formation',      color:'#cd6'},
    {key:'nascent',   label:'Nascent Soul',        color:'#7d8'},
    {key:'spiritSev', label:'Spirit Severing',     color:'#8be'},
    {key:'daoSeek',   label:'Dao Seeking',         color:'#c8d'},
    {key:'immAsc',    label:'Immortal Ascension',  color:'#fac'},
    {key:'trueImm',   label:'True Immortal',       color:'#dca'},
    {key:'daoLord',   label:'Dao Lord',            color:'#fff'},
  ];
  // 1. Stacked area chart — full realm breakdown.
  new Chart(document.getElementById('cult-stacked'), {
    type: 'line',
    data: {
      labels: y,
      datasets: realms.map(r => ({
        label: r.label,
        data: CULT_DATA[r.key],
        backgroundColor: r.color,
        borderColor: r.color,
        fill: true,
        stack: 'cult',
        pointRadius: 0,
        borderWidth: 1,
      }))
    },
    options: {
      responsive:true, maintainAspectRatio:false,
      plugins:{title:{display:true,text:'Cultivators by realm (stacked)',color:'#ddd'},legend:{labels:{color:'#bbb',font:{size:11}}}},
      scales:{x:{ticks:{color:'#999'},grid:{color:'#222'}},y:{stacked:true,ticks:{color:'#999'},grid:{color:'#222'},beginAtZero:true}}
    }
  });
  // 2. Total cultivators line.
  new Chart(document.getElementById('cult-total'), {
    type: 'line',
    data: { labels: y, datasets: [{label:'Total cultivators (Qi+)', data:CULT_DATA.total, borderColor:'#9fd', backgroundColor:'#9fd33', pointRadius:0, borderWidth:2, fill:false}] },
    options: {responsive:true, maintainAspectRatio:false, plugins:{title:{display:true,text:'Total cultivators (Qi Refining and above)',color:'#ddd'},legend:{labels:{color:'#bbb'}}}, scales:{x:{ticks:{color:'#999'},grid:{color:'#222'}},y:{ticks:{color:'#999'},grid:{color:'#222'},beginAtZero:true}}}
  });
  // 3. High-tier zoom — Core+ only (the rare cultivators), unstacked so each line is readable.
  const highRealms = realms.slice(2); // Core onward
  new Chart(document.getElementById('cult-high-tier'), {
    type: 'line',
    data: {
      labels: y,
      datasets: highRealms.map(r => ({label:r.label, data:CULT_DATA[r.key], borderColor:r.color, backgroundColor:'transparent', pointRadius:0, borderWidth:2, fill:false}))
    },
    options: {responsive:true, maintainAspectRatio:false, plugins:{title:{display:true,text:'High-tier cultivators (Core Formation+)',color:'#ddd'},legend:{labels:{color:'#bbb',font:{size:11}}}}, scales:{x:{ticks:{color:'#999'},grid:{color:'#222'}},y:{ticks:{color:'#999'},grid:{color:'#222'},beginAtZero:true}}}
  });
}

// ── DYNASTY RANKINGS ──
// Combat-dominant power score, computed client-side per snapshot per clan. Combat strength
// drives the score with log scaling (each realm tier ~30× the previous, so log10 keeps it
// reasonable). Settlements add modestly; silver is just a tiebreaker.
function computePowerScore(combat, setts, silver) {
  return Math.log10(combat + 1) * 400 + setts * 20 + Math.log10(silver + 1) * 5;
}
function populateDynastyEras() {
  if (!CLANS_DATA || Object.keys(CLANS_DATA).length === 0) return;
  // Pick the years array from any clan (all clans share the chart Years)
  const sample = Object.values(CLANS_DATA)[0];
  if (!sample || !sample.years) return;
  const years = sample.years;
  const sel = document.getElementById('dynasty-era');
  if (!sel || sel.options.length > 0) return;
  // Offer key milestone years across the run, plus 'Peak' meaning each clan's peak score year.
  const totalYears = years[years.length - 1];
  const milestones = [];
  // Build evenly-spaced milestones (every ~10% of run length, min 5 entries)
  const step = Math.max(50, Math.floor(totalYears / 10));
  for (let y = 0; y <= totalYears; y += step) milestones.push(y);
  if (milestones[milestones.length - 1] !== totalYears) milestones.push(totalYears);
  sel.innerHTML = milestones.map(y => `<option value='${y}'>Year ${y}</option>`).join('');
  sel.value = milestones[Math.max(0, milestones.length - 2)];
}
function renderDynastyRankings() {
  if (!CLANS_DATA || Object.keys(CLANS_DATA).length === 0) {
    document.getElementById('dynasty-rankings').innerHTML = '<i>No clan data loaded.</i>';
    return;
  }
  const sel = document.getElementById('dynasty-era');
  if (!sel) return;
  const targetYear = parseInt(sel.value, 10);
  const sample = Object.values(CLANS_DATA)[0];
  const years = sample.years;
  // Find the snapshot index closest to targetYear.
  let idx = 0;
  for (let i = 0; i < years.length; i++) {
    if (Math.abs(years[i] - targetYear) < Math.abs(years[idx] - targetYear)) idx = i;
  }
  // Build scored ranking.
  const ranked = [];
  for (const [cid, d] of Object.entries(CLANS_DATA)) {
    if (!d.members || idx >= d.members.length) continue;
    const m = d.members[idx];
    if (m < 50) continue;
    const combat = (d.combat && idx < d.combat.length) ? d.combat[idx] : 0;
    const setts = (d.settlements && idx < d.settlements.length) ? d.settlements[idx] : 0;
    const silver = (d.silver && idx < d.silver.length) ? d.silver[idx] : 0;
    const score = computePowerScore(combat, setts, silver);
    ranked.push({id: cid, name: d.surname || '?', m, combat, setts, silver, score});
  }
  ranked.sort((a, b) => b.score - a.score);
  const top = ranked.slice(0, 15);
  // Render as a table.
  let html = `<div><b>Top dynasties at Year ${years[idx]}:</b></div>`;
  html += `<table style='border-collapse:collapse;margin-top:8px;font-size:12px'>`;
  html += `<thead><tr style='border-bottom:1px solid #444;color:#bbb'>` +
          `<th style='padding:4px 12px;text-align:left'>#</th>` +
          `<th style='padding:4px 12px;text-align:left'>Clan</th>` +
          `<th style='padding:4px 12px;text-align:right'>Score</th>` +
          `<th style='padding:4px 12px;text-align:right'>Combat</th>` +
          `<th style='padding:4px 12px;text-align:right'>Settlements</th>` +
          `<th style='padding:4px 12px;text-align:right'>Silver</th>` +
          `<th style='padding:4px 12px;text-align:right'>Members</th>` +
          `</tr></thead><tbody>`;
  for (let i = 0; i < top.length; i++) {
    const c = top[i];
    html += `<tr style='border-bottom:1px solid #2a2a35'>` +
            `<td style='padding:4px 12px'>${i + 1}</td>` +
            `<td style='padding:4px 12px'><b>${c.name}</b> <span style='color:#777'>(${c.id})</span></td>` +
            `<td style='padding:4px 12px;text-align:right'>${Math.round(c.score)}</td>` +
            `<td style='padding:4px 12px;text-align:right'>${c.combat.toLocaleString()}</td>` +
            `<td style='padding:4px 12px;text-align:right'>${c.setts}</td>` +
            `<td style='padding:4px 12px;text-align:right'>${c.silver.toLocaleString()}</td>` +
            `<td style='padding:4px 12px;text-align:right'>${c.m.toLocaleString()}</td>` +
            `</tr>`;
  }
  html += `</tbody></table>`;
  document.getElementById('dynasty-rankings').innerHTML = html;
}

const PERF_GROUP_PREFIX = '[parallel group] ';
// Classify a system-timing row: 'groupWall' = a parallel group's real wall; 'cpu' = a system that
// runs INSIDE a group (overlapping CPU, not additive to wall); 'wall' = a sequential system.
const PERF_GROUP_INNER = (() => {
  const s = new Set();
  SYSTEM_TIMINGS.forEach(([n]) => {
    if (n.startsWith(PERF_GROUP_PREFIX))
      n.slice(PERF_GROUP_PREFIX.length).split(' + ').forEach(x => s.add(x.trim()));
  });
  return s;
})();
function perfClass(n) {
  if (n.startsWith(PERF_GROUP_PREFIX)) return 'groupWall';
  return PERF_GROUP_INNER.has(n) ? 'cpu' : 'wall';
}
const PERF_COLOR = {groupWall:'#6c6', cpu:'#e94', wall:'#7bd'};
const PERF_KIND  = {groupWall:'parallel-group wall', cpu:'grouped CPU (overlaps its group)', wall:'sequential wall'};

function renderPerf() {
  // Headline — true wall (outer clock) + how much the system bars account for. Real wall ≈ the
  // sequential systems' wall + each group's wall (NOT the grouped-CPU bars, which overlap).
  let sysWallMs = 0;
  SYSTEM_TIMINGS.forEach(([n,v]) => { if (perfClass(n) !== 'cpu') sysWallMs += v; });
  const hidden = Math.max(0, TOTAL_WALL_SEC - sysWallMs/1000);
  document.getElementById('perf-headline').innerHTML =
    `Total measured wall: <b>${TOTAL_WALL_SEC.toLocaleString()} s</b> (${(TOTAL_WALL_SEC/60).toFixed(1)} min). ` +
    `System wall accounts for ~${(sysWallMs/1000).toFixed(1)} s; the remaining ~${hidden.toFixed(1)} s is report capture + GC + scheduling. ` +
    `Per-system bars below are colored by kind — grouped-CPU bars overlap, so don't sum them into the wall.`;

  // System totals — bar chart, colored by wall/CPU/group-wall.
  new Chart(document.getElementById('perf-systems'), {
    type: 'bar',
    data: {
      labels: SYSTEM_TIMINGS.map(([n,_]) => n),
      datasets: [{label:'ms', data: SYSTEM_TIMINGS.map(([_,v]) => v),
        backgroundColor: SYSTEM_TIMINGS.map(([n,_]) => PERF_COLOR[perfClass(n)])}]
    },
    options: {indexAxis:'y', plugins:{title:{display:true,text:'System time (ms) — green=group wall, amber=grouped CPU, blue=sequential wall',color:'#ddd'},legend:{display:false},
      tooltip:{callbacks:{afterLabel:(ctx)=>PERF_KIND[perfClass(ctx.label)]}}},
      scales:{x:{ticks:{color:'#999'},grid:{color:'#333'}},y:{ticks:{color:'#999'},grid:{color:'#333'}}}}
  });
  // Per-window ms/year — line chart
  new Chart(document.getElementById('perf-window'), {
    type: 'line',
    data: {
      labels: WINDOW_TIMINGS.map(w => w.label),
      datasets: [{label:'ms/year', data: WINDOW_TIMINGS.map(w => w.msPerYear), borderColor:'#fac', backgroundColor:'#fac33', pointRadius:3, borderWidth:2, fill:false}]
    },
    options: {plugins:{title:{display:true,text:'ms per year by window',color:'#ddd'},legend:{display:false}}, scales:{x:{ticks:{color:'#999'},grid:{color:'#333'}},y:{ticks:{color:'#999'},grid:{color:'#333'},beginAtZero:true}}}
  });
  // Phase growth across windows — multi-line, top 8 phases by total cost.
  const phaseTotals = {};
  WINDOW_PHASES.forEach(w => Object.entries(w.phases).forEach(([p,v]) => phaseTotals[p] = (phaseTotals[p]||0) + v));
  const growthTop = Object.entries(phaseTotals).sort((a,b)=>b[1]-a[1]).slice(0,8).map(e=>e[0]);
  const growthColors = ['#fac','#7bd','#6c6','#e94','#b9f','#fd6','#8df','#f88'];
  new Chart(document.getElementById('perf-phase-growth'), {
    type: 'line',
    data: {
      labels: WINDOW_PHASES.map(w => w.label),
      datasets: growthTop.map((p,i) => ({label:p, data: WINDOW_PHASES.map(w => w.phases[p]||0),
        borderColor:growthColors[i%growthColors.length], backgroundColor:'transparent', pointRadius:2, borderWidth:1.5, fill:false}))
    },
    options: {plugins:{title:{display:true,text:'ms/year per phase by window (climbing = scales with sim age)',color:'#ddd'},legend:{display:true,position:'bottom',labels:{color:'#bbb',font:{size:10},boxWidth:12}}}, scales:{x:{ticks:{color:'#999'},grid:{color:'#333'}},y:{ticks:{color:'#999'},grid:{color:'#333'},beginAtZero:true}}}
  });
  // Sub-phase breakdown — bar chart, top 20
  const top = SUBPHASE_TIMINGS.slice(0, 20);
  new Chart(document.getElementById('perf-phases'), {
    type: 'bar',
    data: {
      labels: top.map(([n,_]) => n),
      datasets: [{label:'ms', data: top.map(([_,v]) => v), backgroundColor:'#8aec'}]
    },
    options: {indexAxis:'y', plugins:{title:{display:true,text:'Top sub-phases (ms)',color:'#ddd'},legend:{display:false}}, scales:{x:{ticks:{color:'#999'},grid:{color:'#333'}},y:{ticks:{color:'#999',font:{size:11}},grid:{color:'#333'}}}}
  });
}

// Overview tab is default-visible, so dynasty rankings need to populate on initial load
// (no showTab() call fires for the active tab). Run after DOM is ready so the select
// element exists.
if (document.readyState === 'loading') {
  document.addEventListener('DOMContentLoaded', () => { populateDynastyEras(); renderDynastyRankings(); });
} else {
  populateDynastyEras(); renderDynastyRankings();
}
");
    }

    private static void AddSection(StringBuilder sb, string title) => sb.AppendLine($"<h2>{title}</h2>");

    private void AddChart(StringBuilder sb, string id, string title, List<int> years, (string label, List<double> data, string color)[] series)
    {
        int stride = HtmlStride;
        sb.AppendLine($"<div class=\"chart\"><canvas id=\"{id}\"></canvas></div>");
        sb.AppendLine("<script>");
        sb.AppendLine($"new Chart(document.getElementById('{id}'), {{");
        sb.AppendLine("  type:'line',");
        sb.Append("  data:{labels:[");
        sb.Append(JoinStrided(years, stride));
        sb.AppendLine("], datasets:[");
        for (int i = 0; i < series.Length; i++)
        {
            var (label, data, color) = series[i];
            sb.Append("    {label:'").Append(label.Replace("'", "")).Append("',");
            sb.Append("borderColor:'").Append(color).Append("',");
            sb.Append("backgroundColor:'").Append(color).Append("33',");
            sb.Append("pointRadius:0,borderWidth:1.5,data:[");
            sb.Append(JoinStridedFmt(data, stride, d => d.ToString("0.##")));
            sb.Append("]}");
            if (i < series.Length - 1) sb.Append(",");
            sb.AppendLine();
        }
        sb.AppendLine("  ]},");
        sb.AppendLine($"  options:{{plugins:{{title:{{display:true,text:'{title}',color:'#ddd'}},legend:{{labels:{{color:'#bbb'}}}}}},scales:{{x:{{ticks:{{color:'#999',maxTicksLimit:12}},grid:{{color:'#333'}}}},y:{{ticks:{{color:'#999'}},grid:{{color:'#333'}}}}}}}}");
        sb.AppendLine("});");
        sb.AppendLine("</script>");
    }
}
