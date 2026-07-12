using System.Linq;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Economy;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Annual House-level economy, in two parts:
///
///   1. TRIBUTE. Each sworn VASSAL pays its ruling Clan once a year. The terms are sin-driven
///      and recomputed every year, so they shift as the ruler's Greed drifts:
///        • GREEDY ruler (Greed ≥ <see cref="GreedyThreshold"/>) skims a % of the vassal's GROSS
///          REVENUE — taxes even an unprofitable vassal.
///        • FAIR ruler takes a smaller % of PROFIT only — nothing at all in a loss year.
///      Branches do NOT pay tribute (they pool instead — see below).
///
///   2. BRANCH POOLING. A bloodline (ruling Clan + its branch Clans) pools its SILVER and
///      CULTIVATION RESOURCES (pills + all herb tiers) and soft-splits them by
///      ruler-boost × combat power — wealth and advancement flow to the strongest, ruler first.
///      Food and cloth are deliberately NOT pooled: each Clan feeds/clothes itself via its own AI.
///
/// Runs right after NpcEventSystem (early in the year) so tribute is levied on the prior year's
/// completed cashflow and the resource split happens BEFORE CultivationSystem consumes herbs.
/// </summary>
public sealed class HouseEconomySystem : ISimulationSystem
{
    public bool RunDuringWarmup => false;
    private int _lastYearProcessed = int.MinValue;
    private bool _initialized;

    // ── Tribute knobs (tunable; "the values and dynamics can change"). ──
    /// <summary>Greed at/above which a ruler taxes gross revenue instead of profit.</summary>
    private const int GreedyThreshold = 60;
    private const double GreedyRateMin = 0.05, GreedyRateMax = 0.20;  // % of gross revenue (Greed 60→100)
    private const double FairRateMin = 0.03, FairRateMax = 0.10;      // % of profit (Greed 0→60)
    /// <summary>Tribute erodes the vassal's opinion of its ruler in proportion to THIS YEAR'S burden
    /// (tribute ÷ revenue), scaled by this and capped at <see cref="TributeOpinionDingMax"/>. A greedy
    /// gross-skimmer (high burden) bleeds opinion fast and can lose emotional vassals over the decades;
    /// a fair ruler barely registers. Feeds the emotional track HousePoliticsSystem blends into loyalty.</summary>
    private const double TributeOpinionErosionScale = 40.0;
    private const int TributeOpinionDingMax = 8;
    // ── Branch-split knob. ──
    /// <summary>Ruler's weight multiplier in the soft split (on top of its combat power).</summary>
    private const double RulerBoost = 1.5;
    /// <summary>A house-mate (branch or vassal) is LIVING while it has a cultivator/talent Character
    /// object OR a pending-talent pipeline (a cultivator on the way — talent drops are eliminated, so a
    /// pending talent always materializes). If it has NEITHER but still holds commoner mortal pop, it
    /// gets this many years to roll a fresh talent from that pop before the ruler absorbs it. A line
    /// with no objects, no pipeline, AND no mortal pop is truly extinct and absorbed at once.</summary>
    private const int MemberlessGraceYears = 10;

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        if (to.Year == _lastYearProcessed) return;
        _lastYearProcessed = to.Year;

        // First run only seeds the tribute snapshots (so we never tax the entire warmup history
        // as if it were one year). Real collection begins next year on a clean one-year delta.
        if (!_initialized)
        {
            foreach (var clan in world.Clans.Values) SnapshotTribute(clan);
            _initialized = true;
            return;
        }

        foreach (var house in world.Houses.Values.ToList())
        {
            if (!world.Clans.TryGetValue(house.RulingClanId, out var ruler) || ruler.DissolvedDay.HasValue)
                continue;
            CollectTribute(world, house, ruler);
            AbsorbMemberlessKin(world, house, ruler, to.Year);
            SplitBranchResources(world, house, ruler);
        }

        // Refresh snapshots for ALL clans so next year's revenue/profit delta is exactly one year,
        // even for clans that only become vassals later.
        foreach (var clan in world.Clans.Values) SnapshotTribute(clan);
    }

    // ── Tribute ──────────────────────────────────────────────────────────────

    private static void CollectTribute(GameWorld world, House house, Clan ruler)
    {
        if (house.VassalClanIds.Count == 0) return;
        bool greedy = ruler.Greed >= GreedyThreshold;
        int silver = world.Core.Silver;

        foreach (var vid in house.VassalClanIds)
        {
            if (!world.Clans.TryGetValue(vid, out var vassal) || vassal.DissolvedDay.HasValue) continue;

            long annualRevenue = TotalIncome(vassal) - vassal.LastTributeIncomeSnapshot;
            if (annualRevenue < 0) annualRevenue = 0;

            long owed;
            if (greedy)
            {
                double rate = Lerp(GreedyRateMin, GreedyRateMax,
                    (ruler.Greed - GreedyThreshold) / (double)(100 - GreedyThreshold));
                owed = (long)System.Math.Round(annualRevenue * rate);
            }
            else
            {
                long annualExpense = TotalExpense(vassal) - vassal.LastTributeExpenseSnapshot;
                long profit = annualRevenue - annualExpense;
                if (profit <= 0) continue;                       // fair ruler takes nothing in a loss year
                double rate = Lerp(FairRateMin, FairRateMax, ruler.Greed / (double)GreedyThreshold);
                owed = (long)System.Math.Round(profit * rate);
            }
            if (owed <= 0) continue;

            int pay = (int)System.Math.Min(owed, vassal.TotalOf(silver));
            if (pay <= 0) continue;

            vassal.TryConsumeAggregate(silver, pay);
            CreditItem(ruler, silver, pay);
            vassal.CumulativeTributePaid += pay;
            ruler.CumulativeTributeReceived += pay;
            // Being milked erodes the emotional track in proportion to how hard they were squeezed
            // this year (tribute as a share of revenue). Greedy gross-skim → big burden → fast bleed.
            if (annualRevenue > 0)
            {
                int ding = (int)System.Math.Round((double)pay / annualRevenue * TributeOpinionErosionScale);
                if (ding > 0) vassal.AdjustOpinionOf(ruler.Id, -System.Math.Min(ding, TributeOpinionDingMax));
            }
        }
    }

    // ── Branch resource pooling (silver + cultivation resources) ─────────────

    /// <summary>Fold any MEMBERLESS branch OR vassal (no living characters) back into the ruling
    /// clan with ALL its assets — silver, settlements, businesses, tiles, and MortalPop (via
    /// ClanMergeSystem.Merge). A house-mate whose last character has died is a ghost clan; absorbing
    /// it keeps wealth + people with the living house instead of stranding them on a dead clan, and
    /// clears the ghost from the house's rosters. Walk backwards so RemoveAt is safe.</summary>
    private static void AbsorbMemberlessKin(GameWorld world, House house, Clan ruler, int year)
    {
        for (int i = house.BranchClanIds.Count - 1; i >= 0; i--)
        {
            int bid = house.BranchClanIds[i];
            if (!world.Clans.TryGetValue(bid, out var b) || b.DissolvedDay.HasValue)
            { house.BranchClanIds.RemoveAt(i); continue; }            // stale/dead id — clean up
            if (world.CharactersOf(bid).Any(m => m.IsAlive)) { b.MemberlessSinceYear = null; continue; }  // has cultivator/talent object
            if (b.PendingTalents.Count > 0) { b.MemberlessSinceYear = null; continue; }                   // pending cultivator on the way (B)
            // No objects and no pipeline. If it still holds commoner pop it may roll a fresh talent —
            // give it MemberlessGraceYears before absorbing. A line with no pop either is extinct now.
            if (b.MortalPop.Total > 0)
            {
                if (b.MemberlessSinceYear is null) { b.MemberlessSinceYear = year; continue; }   // start the clock
                if (year - b.MemberlessSinceYear.Value < MemberlessGraceYears) continue;         // still in grace
            }
            house.LogEvent(year, $"Absorbed memberless branch {b.SurName} clan #{bid} (no cultivators or talent pipeline; assets folded into the ruler).");
            ClanMergeSystem.Merge(world, absorbed: b, host: ruler, year, reason: "absorbed (memberless branch)");
            house.BranchClanIds.RemoveAt(i);
        }
        for (int i = house.VassalClanIds.Count - 1; i >= 0; i--)
        {
            int vid = house.VassalClanIds[i];
            if (!world.Clans.TryGetValue(vid, out var v) || v.DissolvedDay.HasValue)
            { house.VassalClanIds.RemoveAt(i); house.VassalLoyalty.Remove(vid); house.VassalOrigins.Remove(vid); continue; }
            if (world.CharactersOf(vid).Any(m => m.IsAlive)) { v.MemberlessSinceYear = null; continue; }  // has cultivator/talent object
            if (v.PendingTalents.Count > 0) { v.MemberlessSinceYear = null; continue; }                   // pending cultivator on the way (B)
            // No objects and no pipeline. Commoner pop may still roll a fresh talent — give it
            // MemberlessGraceYears before absorbing; a vassal with no pop either is extinct now.
            if (v.MortalPop.Total > 0)
            {
                if (v.MemberlessSinceYear is null) { v.MemberlessSinceYear = year; continue; }   // start the clock
                if (year - v.MemberlessSinceYear.Value < MemberlessGraceYears) continue;         // still in grace
            }
            house.LogEvent(year, $"Absorbed memberless vassal {v.SurName} clan #{vid} (no cultivators or talent pipeline; assets folded into the ruler).");
            ClanMergeSystem.Merge(world, absorbed: v, host: ruler, year, reason: "absorbed (memberless vassal)");
            house.VassalClanIds.RemoveAt(i);
            house.VassalLoyalty.Remove(vid);
            house.VassalOrigins.Remove(vid);
        }
    }

    private static void SplitBranchResources(GameWorld world, House house, Clan ruler)
    {
        if (house.BranchClanIds.Count == 0) return;

        // Household = ruling clan + remaining living branches.
        var members = new List<Clan> { ruler };
        foreach (var bid in house.BranchClanIds)
            if (world.Clans.TryGetValue(bid, out var b) && !b.DissolvedDay.HasValue) members.Add(b);
        if (members.Count < 2) return;

        // Soft weights: combat power (floored at 1 so a zero-combat branch still gets a sliver),
        // with the ruler boosted so wealth/advancement favors the head of the bloodline.
        double[] w = new double[members.Count];
        double sumW = 0;
        for (int i = 0; i < members.Count; i++)
        {
            double combat = System.Math.Max(1, members[i].CombatStrength);
            w[i] = combat * (ReferenceEquals(members[i], ruler) ? RulerBoost : 1.0);
            sumW += w[i];
        }
        if (sumW <= 0) return;

        int[] resources =
        {
            world.Core.Silver, world.Core.MortalPill,
            world.Core.SpiritHerb, world.Core.CommonHerb, world.Core.MysticalHerb,
        };

        foreach (int item in resources)
        {
            long total = 0;
            foreach (var m in members) total += m.TotalOf(item);
            if (total <= 0) continue;

            // For SILVER, remember each member's holding before the pool so we can log the net
            // redistribution into the cashflow counters (otherwise pooling silently moves silver
            // between bloodline clans and the budget chart's Net stops matching silver-on-hand).
            bool isSilver = item == world.Core.Silver;
            int[]? hadBefore = isSilver ? new int[members.Count] : null;

            // Pull everything into a virtual pool, then hand out target shares.
            for (int i = 0; i < members.Count; i++)
            {
                int have = members[i].TotalOf(item);
                if (isSilver) hadBefore![i] = have;
                if (have > 0) members[i].TryConsumeAggregate(item, have);
            }

            long handed = 0;
            for (int i = 0; i < members.Count; i++)
            {
                long share = (i == members.Count - 1)
                    ? total - handed                                  // last takes the remainder (no rounding loss)
                    : (long)System.Math.Floor(total * (w[i] / sumW));
                if (i != members.Count - 1) handed += share;
                if (share > 0) CreditItem(members[i], item, (int)share);
                if (isSilver)
                {
                    long net = share - hadBefore![i];          // + = gained from pool, − = gave to pool
                    if (net > 0) members[i].CumulativeSilverInherited += net;
                    else if (net < 0) members[i].CumulativeSilverGiftedToKin += -net;
                }
            }
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>Deposit qty of an item into a clan's stock (at its first owned tile, else any
    /// tile it already holds stock at). No-op if the clan has no tile to receive it.</summary>
    private static void CreditItem(Clan clan, int itemDefId, int qty)
    {
        if (qty <= 0) return;
        int tileId = clan.OwnedTileIds.Count > 0 ? clan.OwnedTileIds.First()
                   : clan.InventoriesByTile.Count > 0 ? clan.InventoriesByTile.Keys.First()
                   : -1;
        if (tileId < 0) return;
        clan.GetOrCreateInventoryAt(tileId).Add(itemDefId, qty);
    }

    private static void SnapshotTribute(Clan c)
    {
        c.LastTributeIncomeSnapshot = TotalIncome(c);
        c.LastTributeExpenseSnapshot = TotalExpense(c);
    }

    /// <summary>Lifetime gross silver inflow across every income stream.</summary>
    private static long TotalIncome(Clan c) =>
        c.CumulativeTaxRevenueSilver + c.CumulativeWageIncomeSilver + c.CumulativeSilverEarnedSelling
      + c.CumulativeRentReceived + c.CumulativeSilverFromMarketTax + c.CumulativeSilverFromFeeShare
      + c.CumulativeSilverMinedSilver + c.CumulativeSilverFromConsignFee + c.CumulativeSilverFromHaulerFee
      + c.CumulativeSilverFromBanditry + c.CumulativeSilverInherited + c.CumulativeTributeReceived;

    /// <summary>Lifetime gross silver outflow across every expense stream.</summary>
    private static long TotalExpense(Clan c) =>
        c.CumulativeTaxPaidSilver + c.CumulativeWagesPaidSilver + c.CumulativeBusinessWagesPaidSilver
      + c.CumulativeSilverSpentBuying + c.CumulativeRentPaid + c.CumulativeSilverPaidAsFee
      + c.CumulativeSilverPaidAsMarketTax + c.CumulativeSilverPaidAsConsignFee + c.CumulativeSilverPaidAsHaulerFee
      + c.CumulativeSilverPaidAsForeignTradeFee + c.CumulativeSilverLostToBanditry + c.CumulativeTributePaid;

    private static double Lerp(double a, double b, double t) => a + (b - a) * System.Math.Clamp(t, 0, 1);
}
