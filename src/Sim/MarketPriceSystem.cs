using EconomySim.Core;
using EconomySim.Economy;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Drives market prices via the supply/demand ratio. LocalStock is maintained authoritatively
/// by PostSellListing/BuyFromMarket/CancelListing (it equals AvailableQty after every change).
/// LocalDemand is spiked upward by real purchases in BuyFromMarket and decays toward a baseline
/// of 10 each month here. CurrentPrice smoothly tracks BasePrice × clamp(demand/stock, 0.5, 2.0)
/// so it actually responds to what clans are doing. Runs monthly. No RNG needed — all signals
/// are now driven by deterministic clan activity.
/// </summary>
public sealed class MarketPriceSystem : ISimulationSystem
{
    private int _lastTickedMonthIndex = int.MinValue;
    private int _lastEmaYear = int.MinValue;

    /// <summary>EMA weight for the annual rolling-avg update. 0.02 ≈ 35-year half-life — slow
    /// adapter so the historical reference doesn't snap to recent spikes. Buyers will pay up to
    /// 2× RollingAvgPrice; persistent shortage gradually shifts the reference upward to a new
    /// "normal," but a one-year price panic doesn't move the long-run anchor.</summary>
    private const double RollingAvgEmaWeight = 0.02;

    /// <summary>Per-month survival fraction of the world's unmet-demand signal (set by failed buys in
    /// BuyFromMarket). ~0.85/mo ≈ a 4-month memory, so it reflects RECENT shortage. Tunable.</summary>
    private const double UnmetDemandMonthlyKeep = 0.85;

    public MarketPriceSystem(int seed = 0)
    {
        // Seed parameter kept for backwards-compat with SimulationFactory call sites; the
        // system no longer needs RNG now that stock + demand come from real trade activity.
        _ = seed;
    }

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        int month = MonthIndex(to);
        if (month == _lastTickedMonthIndex) return;
        if (_lastTickedMonthIndex == int.MinValue) { _lastTickedMonthIndex = month; return; }
        int monthsElapsed = month - _lastTickedMonthIndex;
        _lastTickedMonthIndex = month;

        // Bleed the world's unmet-demand accumulators so they track RECENT shortage (set by failed
        // buys in BuyFromMarket). Compounded for multi-month batches.
        world.DecayUnmetDemand(System.Math.Pow(UnmetDemandMonthlyKeep, monthsElapsed));

        bool annualTick = to.Year != _lastEmaYear;
        if (annualTick) _lastEmaYear = to.Year;

        // Annual: accumulate a world-average market price per item (mean of settlement RollingAvgPrice)
        // for BusinessMarketValue. Built here since we're already walking every quote.
        Dictionary<int, (double sum, int n)>? priceAgg = annualTick ? new() : null;

        foreach (var settlement in world.Settlements.Values)
        {
            foreach (var (itemId, quote) in settlement.Market.Quotes)
            {
                if (!world.ItemDefs.TryGetValue(itemId, out var def)) continue;

                for (int m = 0; m < monthsElapsed; m++)
                {
                    DecayDemand(quote);
                    RecomputePrice(quote, def);
                }

                // Annual rolling-avg update — exponential moving average of CurrentPrice.
                // Initializes lazily so old saves with RollingAvgPrice=0 don't pull the avg
                // to zero on first tick.
                if (annualTick)
                {
                    if (quote.RollingAvgPrice <= 0) quote.RollingAvgPrice = def.BasePrice;
                    quote.RollingAvgPrice = quote.RollingAvgPrice * (1.0 - RollingAvgEmaWeight)
                                          + quote.CurrentPrice * RollingAvgEmaWeight;
                    priceAgg!.TryGetValue(itemId, out var acc);
                    priceAgg[itemId] = (acc.sum + quote.RollingAvgPrice, acc.n + 1);
                }
            }
        }

        if (annualTick)
        {
            world.MarketAvgPriceByItem.Clear();
            foreach (var (item, acc) in priceAgg!)
                if (acc.n > 0) world.MarketAvgPriceByItem[item] = acc.sum / acc.n;
            world.DecayBizDemand(0.9);   // ~10-year effective demand window
        }
    }

    /// <summary>Demand decays toward a baseline of 10 each tick. Real buys in BuyFromMarket
    /// SPIKE demand upward; this decay bleeds those spikes off over time so old surges don't
    /// permanently distort prices. Slow decay (90% retained) so demand pressure builds across
    /// months of consistent buying instead of evaporating in one tick.</summary>
    private static void DecayDemand(PriceQuote q)
    {
        const int Baseline = 10;
        // 9 parts current, 1 part baseline → ~7-month half-life. Lets demand surges from a few
        // months of buying actually push the price up before they bleed off.
        q.LocalDemand = (q.LocalDemand * 9 + Baseline) / 10;
        if (q.LocalDemand < 1) q.LocalDemand = 1;
    }

    // Stock saturates for pricing purposes — a market with 600 vs 6000 listed units is BOTH
    // "very oversupplied"; we don't need to keep pushing the price lower past the floor. By
    // capping the stock-pressure scale, demand signals (which are smaller numbers) can still
    // meaningfully shift the ratio when they spike.
    private const int StockScaleCap = 100;

    private static void RecomputePrice(PriceQuote q, ItemDef def)
    {
        // Lower stock or higher demand pushes price up. Range 0.3x (deep glut) to 4.0x (acute
        // scarcity) of BasePrice — wider than before so cheap goods like food (BasePrice=2)
        // can swing meaningfully despite integer rounding, and rare goods can spike during crisis.
        int effectiveStock = Math.Min(StockScaleCap, q.LocalStock);
        double ratio = (q.LocalDemand + 1.0) / (effectiveStock + 1.0);
        double clamped = Math.Clamp(ratio, 0.3, 4.0);
        int target = (int)Math.Round(def.BasePrice * clamped);
        // Smooth toward target rather than snapping.
        q.CurrentPrice = (q.CurrentPrice * 2 + target) / 3;
        if (q.CurrentPrice < 1) q.CurrentPrice = 1;
    }

    private static int MonthIndex(InGameDate d) => d.Year * InGameDate.MonthsPerYear + (d.Month - 1);
}
