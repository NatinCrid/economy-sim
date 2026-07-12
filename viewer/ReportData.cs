using System.Text.Json;

namespace EconomyViewer;

/// <summary>Typed model for a single clan's snapshot history. Field names match the keys
/// written by EconomySim.Test.ChartReport.WriteJson exactly — keep them in sync.</summary>
public sealed class ClanData
{
    public string Surname { get; set; } = "";
    public string StartingRegionName { get; set; } = "";
    public int[] Years { get; set; } = Array.Empty<int>();
    public int[] Members { get; set; } = Array.Empty<int>();
    public long[] Silver { get; set; } = Array.Empty<long>();
    public int[] Food { get; set; } = Array.Empty<int>();
    public int[] Cloth { get; set; } = Array.Empty<int>();
    public double[] Sentiment { get; set; } = Array.Empty<double>();
    public int[] Businesses { get; set; } = Array.Empty<int>();
    public int[] Settlements { get; set; } = Array.Empty<int>();
    public int[] FoodDemand { get; set; } = Array.Empty<int>();
    public int[] ClothDemand { get; set; } = Array.Empty<int>();
    public int[] PillDemand { get; set; } = Array.Empty<int>();
    public int[] Pills { get; set; } = Array.Empty<int>();
    public double[] AvgVitality { get; set; } = Array.Empty<double>();
    public double[] PillDesire { get; set; } = Array.Empty<double>();
    public int[] Karma { get; set; } = Array.Empty<int>();
    // Biz breakdown
    public int[] Farms { get; set; } = Array.Empty<int>();
    public int[] Weavers { get; set; } = Array.Empty<int>();
    public int[] Storefronts { get; set; } = Array.Empty<int>();
    public int[] TradingPosts { get; set; } = Array.Empty<int>();
    public int[] Caravans { get; set; } = Array.Empty<int>();
    public int[] SilverMines { get; set; } = Array.Empty<int>();
    public int[] AlchemyShops { get; set; } = Array.Empty<int>();
    public int[] SpiritFarms { get; set; } = Array.Empty<int>();
    public int[] HerbGardens { get; set; } = Array.Empty<int>();
    // Cumulative silver flows
    public long[] CumTaxIn { get; set; } = Array.Empty<long>();
    public long[] CumTaxPaid { get; set; } = Array.Empty<long>();
    public long[] CumWagesPaid { get; set; } = Array.Empty<long>();
    public long[] CumSpentBuying { get; set; } = Array.Empty<long>();
    public long[] CumEarnedSelling { get; set; } = Array.Empty<long>();
    public long[] CumBusinessWagesPaid { get; set; } = Array.Empty<long>();
    public long[] CumWageIncome { get; set; } = Array.Empty<long>();
    public long[] CumSilverMined { get; set; } = Array.Empty<long>();
    public long[] CumFeeShareIn { get; set; } = Array.Empty<long>();
    public long[] CumFeePaidOut { get; set; } = Array.Empty<long>();
    public long[] CumRentPaid { get; set; } = Array.Empty<long>();
    public long[] CumRentReceived { get; set; } = Array.Empty<long>();
    public long[] CumInherited { get; set; } = Array.Empty<long>();
    public long[] CumConsignFeeIn { get; set; } = Array.Empty<long>();
    public long[] CumConsignFeeOut { get; set; } = Array.Empty<long>();
    public long[] CumMarketTaxIn { get; set; } = Array.Empty<long>();
    public long[] CumMarketTaxOut { get; set; } = Array.Empty<long>();
    public long[] CumBanditryLootIn { get; set; } = Array.Empty<long>();
    public long[] CumBanditryLossOut { get; set; } = Array.Empty<long>();
    // Per-item earned/spent
    public long[] CumEarnedFood { get; set; } = Array.Empty<long>();
    public long[] CumEarnedCloth { get; set; } = Array.Empty<long>();
    public long[] CumEarnedCommonHerb { get; set; } = Array.Empty<long>();
    public long[] CumEarnedSpiritHerb { get; set; } = Array.Empty<long>();
    public long[] CumEarnedMortalPill { get; set; } = Array.Empty<long>();
    public long[] CumSpentFood { get; set; } = Array.Empty<long>();
    public long[] CumSpentCloth { get; set; } = Array.Empty<long>();
    public long[] CumSpentCommonHerb { get; set; } = Array.Empty<long>();
    public long[] CumSpentSpiritHerb { get; set; } = Array.Empty<long>();
    public long[] CumSpentMortalPill { get; set; } = Array.Empty<long>();
    // Cultivation
    public int[] SpiritHerbsHeld { get; set; } = Array.Empty<int>();
    public int[] SpiritHerbDemand { get; set; } = Array.Empty<int>();
    public int[] CultivatorCount { get; set; } = Array.Empty<int>();
    public int[] AtMortal { get; set; } = Array.Empty<int>();
    public int[] AtQiRefining { get; set; } = Array.Empty<int>();
    public int[] AtFoundation { get; set; } = Array.Empty<int>();
    public int[] AtCoreFormation { get; set; } = Array.Empty<int>();
    public int[] AtNascentSoul { get; set; } = Array.Empty<int>();
    public int[] AtSpiritSevering { get; set; } = Array.Empty<int>();
    public int[] AtDaoSeeking { get; set; } = Array.Empty<int>();
    public int[] AtImmortalAscension { get; set; } = Array.Empty<int>();
    public int[] AtTrueImmortal { get; set; } = Array.Empty<int>();
    public int[] AtDaoLord { get; set; } = Array.Empty<int>();
    // Settlement event log (pre-rendered strings)
    public List<string> SettlementEvents { get; set; } = new();
    public int SettlementEventsDropped { get; set; }
}

public sealed class SettlementData
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public int[] Years { get; set; } = Array.Empty<int>();
    public List<string> OwnerName { get; set; } = new();
    public int[] OwnerClanId { get; set; } = Array.Empty<int>();
    public int[] Governor { get; set; } = Array.Empty<int>();
    public int[] Workers { get; set; } = Array.Empty<int>();
    public int[] TenantBiz { get; set; } = Array.Empty<int>();
    public int[] SilverMine { get; set; } = Array.Empty<int>();
    public int[] ForagePool { get; set; } = Array.Empty<int>();
    public int[] ForageCapacity { get; set; } = Array.Empty<int>();
    public int[] FoodMarketQty { get; set; } = Array.Empty<int>();
    public int[] AvgFoodPrice { get; set; } = Array.Empty<int>();
    public int[] ClothMarketQty { get; set; } = Array.Empty<int>();
    public int[] AvgClothPrice { get; set; } = Array.Empty<int>();
    public int[] PillMarketQty { get; set; } = Array.Empty<int>();
    public int[] AvgPillPrice { get; set; } = Array.Empty<int>();
    public int[] HerbMarketQty { get; set; } = Array.Empty<int>();
    public int[] AvgHerbPrice { get; set; } = Array.Empty<int>();
    public long[] CumMarketSilverFlow { get; set; } = Array.Empty<long>();
    public List<string> OwnershipHistory { get; set; } = new();
    public List<string> CurrentAllyNames { get; set; } = new();
}

public sealed class GlobalData
{
    public int[] Years { get; set; } = Array.Empty<int>();
    public int[] Population { get; set; } = Array.Empty<int>();
    public int[] LivingFamilies { get; set; } = Array.Empty<int>();
    public int[] Couples { get; set; } = Array.Empty<int>();
    public int[] NewBirths { get; set; } = Array.Empty<int>();
    public int[] NewDeathsHunger { get; set; } = Array.Empty<int>();
    public int[] NewDeathsOldAge { get; set; } = Array.Empty<int>();
    public int[] NewDeathsDisease { get; set; } = Array.Empty<int>();
    public double[] AvgHunger { get; set; } = Array.Empty<double>();
    public long[] TotalFood { get; set; } = Array.Empty<long>();
    public long[] TotalCloth { get; set; } = Array.Empty<long>();
    public long[] TotalSilver { get; set; } = Array.Empty<long>();
    public int[] Businesses { get; set; } = Array.Empty<int>();
    public int[] CrossClanHires { get; set; } = Array.Empty<int>();
    public int[] OwnedSettlements { get; set; } = Array.Empty<int>();
    public int[] Listings { get; set; } = Array.Empty<int>();
    public int[] FoodListingsQty { get; set; } = Array.Empty<int>();
    public int[] ClothListingsQty { get; set; } = Array.Empty<int>();
    public int[] PillListingsQty { get; set; } = Array.Empty<int>();
    public int[] SpiritHerbListingsQty { get; set; } = Array.Empty<int>();
    public int[] CommonHerbListingsQty { get; set; } = Array.Empty<int>();
    public int[] AvgFoodPrice { get; set; } = Array.Empty<int>();
    public int[] AvgClothPrice { get; set; } = Array.Empty<int>();
    public int[] AvgPillPrice { get; set; } = Array.Empty<int>();
    public int[] AvgSpiritHerbPrice { get; set; } = Array.Empty<int>();
    public int[] AvgCommonHerbPrice { get; set; } = Array.Empty<int>();
    public int[] TotalCultivators { get; set; } = Array.Empty<int>();
    public int[] TotalSpiritHerbsHeld { get; set; } = Array.Empty<int>();
    public int[] AnnualFirstClaims { get; set; } = Array.Empty<int>();
    public int[] AnnualResales { get; set; } = Array.Empty<int>();
    public int[] AnnualConquests { get; set; } = Array.Empty<int>();
    public int[] CumulativeFirstClaims { get; set; } = Array.Empty<int>();
    public int[] CumulativeResales { get; set; } = Array.Empty<int>();
    public int[] CumulativeConquests { get; set; } = Array.Empty<int>();
    // Annual units traded per item — real market activity metric.
    public long[] AnnualFoodTraded { get; set; } = Array.Empty<long>();
    public long[] AnnualClothTraded { get; set; } = Array.Empty<long>();
    public long[] AnnualPillTraded { get; set; } = Array.Empty<long>();
    public long[] AnnualSpiritHerbTraded { get; set; } = Array.Empty<long>();
    public long[] AnnualCommonHerbTraded { get; set; } = Array.Empty<long>();
}

public sealed class PerfData
{
    public Dictionary<string, double> SystemTimings { get; set; } = new();
    public Dictionary<string, double> SubPhaseTimings { get; set; } = new();
    public List<PeriodTiming> PeriodTimings { get; set; } = new();
    public List<WindowPhases> PerWindowPhases { get; set; } = new();
}

public sealed class PeriodTiming
{
    public int Start { get; set; }
    public int End { get; set; }
    public double Seconds { get; set; }
}

public sealed class WindowPhases
{
    public int Start { get; set; }
    public int End { get; set; }
    public Dictionary<string, double> PhaseDeltas { get; set; } = new();
}

public sealed class Report
{
    public GlobalData Global { get; set; } = new();
    public Dictionary<string, ClanData> Clans { get; set; } = new();
    public Dictionary<string, SettlementData> Settlements { get; set; } = new();
    public PerfData Perf { get; set; } = new();
}

public static class ReportLoader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static Report Load(string path)
    {
        using var fs = File.OpenRead(path);
        var report = JsonSerializer.Deserialize<Report>(fs, Options)
            ?? throw new InvalidDataException("Failed to parse report JSON.");
        return report;
    }
}
