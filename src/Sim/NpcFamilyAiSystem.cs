using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.Economy;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Phase D-lite: minimal NPC family AI that drives families to build food production when
/// they're facing starvation and can afford to. Skips the player's clan. Runs monthly.
///
/// Decision tree (simplest version):
///   - If family already has a managed Farm/HerbGarden (food-producing business): do nothing.
///   - Else compute "months of food remaining" = total food / monthly food demand.
///   - If less than the urgency threshold AND family has enough silver:
///       1. Find an eligible adult member to be the manager.
///       2. If family doesn't already own a suitable tile, try to claim one (Plains or River) in
///          the family's home region.
///       3. Build a Farm on it.
///       4. Assign the manager.
///   - Families without the silver to claim+build still starve. Markets (Phase C) will give them
///     a way to buy food once that ships.
/// </summary>
public sealed class NpcFamilyAiSystem : ISimulationSystem, ITimedSystem
{
    public string PerfPrefix => "familyAi";

    public bool RunDuringWarmup => false;

    private const int UrgencyThresholdMonths = 18;     // act when less than this much food left
    private const int ClaimCost = 500;
    private const int FarmBuildCost = 60;              // matches BusinessKinds.BuildCostSilver(Farm)
    private const int SilverBufferAfterBuild = 50;     // keep some silver in pocket after action

    // Per-family caps LIFTED — clans can build infinite farms, weavers, caravans, settlements,
    // and storefronts. The natural caps now come from:
    //   • Tile availability (only N tiles in a region)
    //   • Settlement slot count (city=8, town=4, village=2 max leased businesses total)
    //   • Silver to fund construction + maintenance
    //   • SilverMine: 1 per settlement (enforced by PlayerActions.BuildTileBusiness)

    // Settlement acquisition: settlements are EXPENSIVE strategic prizes. Buying one commits the
    // clan to ongoing payroll (governor + workers); pay-cost is now massive so only true elites
    // can afford a Town or City. Villages are still acquirable for mid-tier clans.
    private const int SettlementBuyMinSurplusSilver = 3000;

    // Leased-slot business expansion: clans build storefronts after food security.
    private const int SettlementBizMinSurplusSilver = 500;

    private int _lastTickedMonthIndex = int.MinValue;
    private int _lastRelocateYear = int.MinValue;

    /// <summary>DIAGNOSTIC: cumulative count of idle adults relocated across the whole sim.</summary>
    public static int RelocationsTotal;

    /// <summary>Accumulated wall-clock time per sub-phase across all ticks. Lets us see whether
    /// time is going to forage, biz events, build decisions, or trade.</summary>
    public Dictionary<string, double> PhaseTimingsMs { get; } = new();

    private void Record(string phase, System.Diagnostics.Stopwatch sw)
    {
        sw.Stop();
        PhaseTimingsMs[phase] = PhaseTimingsMs.GetValueOrDefault(phase) + sw.Elapsed.TotalMilliseconds;
    }

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        int month = MonthIndex(to);
        if (month == _lastTickedMonthIndex) return;
        if (_lastTickedMonthIndex == int.MinValue) { _lastTickedMonthIndex = month; return; }
        _lastTickedMonthIndex = month;

        // Annual relocation pass — clans rebalance idle adults from over-cap settlements
        // toward slack settlements (especially their owned ones) to spread housing usage.
        if (to.Year > _lastRelocateYear)
        {
            _lastRelocateYear = to.Year;
            DecideRelocations(world);
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Phase 3 — reset every clan's monthly caravan + consignment counters at tick start.
        // PostSellListing reads/writes these per-clan; without resetting they'd only ever climb.
        foreach (var clan in world.Clans.Values)
        {
            clan.MonthlyTransportUsedWeight = 0;
            clan.MonthlyConsignmentUsedWeight = 0;
        }

        // Foraging — settlement pool drains by gatherers (residents without a job) only.
        // Workers/managers eat from biz output that goes into the same clan inventory.
        SettlementForage(world, to);
        Record("Forage", sw);

        // Precompute settlement indices ONCE per tick. The per-clan Decide* methods previously
        // scanned `world.Settlements.Values` (140 entries) multiple times each — at 400 clans
        // that's millions of redundant iterations per year. settsByOwner lets the "what do I
        // own" loops skip directly to the clan's settlements (typically 0-3 entries);
        // settsByRegion lets the "find one in my region" lookups skip to a region's ~5
        // settlements instead of scanning the whole world.
        var settsByOwner = new Dictionary<int, List<Settlement>>();
        var settsByRegion = new Dictionary<int, List<Settlement>>();
        foreach (var s in world.Settlements.Values)
        {
            if (s.OwnerClanId is int oc)
            {
                if (!settsByOwner.TryGetValue(oc, out var list)) settsByOwner[oc] = list = new List<Settlement>();
                list.Add(s);
            }
            if (world.Tiles.TryGetValue(s.TileId, out var st))
            {
                if (!settsByRegion.TryGetValue(st.RegionId, out var rlist)) settsByRegion[st.RegionId] = rlist = new List<Settlement>();
                rlist.Add(s);
            }
        }

        // Businesses grouped by region — for the "buy a business anywhere in my region" acquisition
        // pass (DecideLeasedBusiness). Built once/tick like settsByRegion. Caravans excluded (mobile;
        // robbed via banditry, not bought). One cheap pass over all businesses.
        var bizByRegion = new Dictionary<int, List<Business>>();
        foreach (var b in world.Businesses.Values)
        {
            if (b.Kind == BusinessKind.Caravan) continue;
            if (!world.Tiles.TryGetValue(b.LocationTileId, out var bt)) continue;
            if (!bizByRegion.TryGetValue(bt.RegionId, out var blist)) bizByRegion[bt.RegionId] = blist = new List<Business>();
            blist.Add(b);
        }

        // Tally per-phase times across all clans in this tick. The five Decide* methods are timed
        // SEPARATELY (not lumped) so we can see which one dominates — they were profiled as the next
        // hotspots after the trade pipeline.
        double bizMs = 0, settlementEventsMs = 0;
        double dffMs = 0, spiritFarmMs = 0, leasedBizMs = 0, caravanMs = 0, decideSettMs = 0;
        var phaseSw = new System.Diagnostics.Stopwatch();
        // STRATEGIC DECISIONS GATE: build-new-biz, claim-settlement, caravan-build, etc. are
        // long-horizon choices — clans don't actually rethink them every month. Quarterize
        // them (fires months 1/4/7/10) to cut ~3x off this loop without affecting behavior in
        // any meaningful way. Manager replacement (ProcessBusinessEvents) STAYS monthly so
        // dead managers get replaced timely.
        bool runStrategicDecisions = (to.Month == 1 || to.Month == 4 || to.Month == 7 || to.Month == 10);

        // Every clan runs its OWN autonomous AI now — vassals are fully independent (tied to
        // their liege only by tribute, protection, and the war levy), and branches must run AI
        // too because they self-feed (food/cloth are NOT pooled). The only House-level economic
        // effect is the annual silver + cultivation-resource soft-split applied to branches by
        // HouseEconomySystem. (Previously vassals+branches were skipped as "managed assets".)
        var clanList = world.Clans.Values.ToList();
        foreach (var clan in clanList)
        {
            if (clan.Id == world.PlayerClanId) continue;
            // ProcessBusinessEvents (manager replacement for cultivator-required biz) was
            // monthly — but an empty biz for 3 months isn't a crisis, and the per-month
            // scan over biz of (now) 1500 clans is real cost. Tied to strategic-decisions
            // gate now (months 1/4/7/10) — same cadence as the rest of the AI.
            if (runStrategicDecisions)
            {
                phaseSw.Restart(); ProcessBusinessEvents(world, clan, to); phaseSw.Stop();
                bizMs += phaseSw.Elapsed.TotalMilliseconds;
            }

            if (!runStrategicDecisions) continue;

            // ── BizScorer (utility scoring, NOT a NN): score each strategic build category by the
            // clan's CURRENT need + market signals, then act in DESCENDING-need order so a
            // silver-constrained clan funds its biggest gap first (was a fixed call order regardless
            // of need). Each Decide* keeps its own feasibility/threshold checks — the score sets
            // PRIORITY, not whether it's possible. Tunable weights inline. ──
            long need = System.Math.Max(1, clan.MortalPop.Total + world.CharactersOf(clan.Id).Count);
            double foodMonths = clan.TotalOf(world.Core.Food) / (double)need;
            double clothMonths = clan.TotalOf(world.Core.Cloth) / (double)need;
            int caravanCap = BusinessSystem.ClanMonthlyCaravanCapacity(world, clan);
            double transportUtil = caravanCap > 0 ? clan.MonthlyTransportUsedWeight / (double)caravanCap : 1.0;
            bool hasStall = false;
            foreach (var b in world.BusinessesOf(clan.Id))
                if (b.Kind == BusinessKind.Storefront || b.Kind == BusinessKind.TradingPost) { hasStall = true; break; }
            bool hasSurplus = foodMonths > 8 || clothMonths > 4;   // something worth selling
            int region = clan.HomeRegionId;
            bool localDemand = region >= 0 && (world.UnmetDemandIn(region, world.Core.Food) > 0
                                               || world.UnmetDemandIn(region, world.Core.Cloth) > 0);
            int cultivators = world.CharactersOf(clan.Id).Count;

            // Scores (~0..2): food security is paramount; then market access; then transport; then expansion.
            double sFamily   = System.Math.Max(System.Math.Clamp((10 - foodMonths) / 10.0, 0, 1),
                                               System.Math.Clamp((6 - clothMonths) / 6.0, 0, 1)) * 1.5
                                               + (localDemand ? 0.3 : 0.0);
            double sStall    = (hasStall ? 0.2 : 1.0) + (hasSurplus ? 0.3 : 0.0);
            double sCaravan  = hasSurplus ? (caravanCap == 0 ? 1.1 : (transportUtil > 0.8 ? 0.9 : 0.1)) : 0.1;
            double sSpirit   = cultivators > 0 ? 0.4 : 0.0;
            double sSettle   = 0.25;   // expansion — modest baseline; DecideSettlement gates on wealth

            var opts = new List<(double score, int tag)> { (sFamily, 0), (sSpirit, 1), (sStall, 2), (sCaravan, 3), (sSettle, 4) };
            opts.Sort((a, b) => b.score.CompareTo(a.score));
            foreach (var (_, tag) in opts)
            {
                phaseSw.Restart();
                switch (tag)
                {
                    case 0: DecideForFamily(world, clan, to); dffMs += phaseSw.Elapsed.TotalMilliseconds; break;
                    case 1: DecideSpiritFarm(world, clan); spiritFarmMs += phaseSw.Elapsed.TotalMilliseconds; break;
                    case 2: DecideLeasedBusiness(world, clan, settsByRegion, settsByOwner, bizByRegion); leasedBizMs += phaseSw.Elapsed.TotalMilliseconds; break;
                    case 3: DecideCaravan(world, clan); caravanMs += phaseSw.Elapsed.TotalMilliseconds; break;
                    case 4: DecideSettlement(world, clan, to, settsByOwner, settsByRegion); decideSettMs += phaseSw.Elapsed.TotalMilliseconds; break;
                }
            }
        }

        // ── SETTLEMENT EVENTS: iterate owned settlements ONCE PER YEAR (not monthly) ──
        // The remaining work after worker-hiring was removed is: SilverMine build check +
        // governor replacement. Neither needs monthly granularity — annual checks are plenty
        // (a governor death + 11 months without replacement is fine; SilverMine builds are
        // strategic decisions on a multi-year timescale anyway).
        //
        // Pre-change this loop ran every monthly tick × 140 settlements × 532 clans → 120s of
        // CPU on a 500y sim. Annualizing collapses it to ~10s without changing behavior.
        if (to.Month == 1 && to.Day <= 31)   // first month of the year only
        {
            phaseSw.Restart();
            foreach (var s in world.Settlements.Values)
            {
                if (s.OwnerClanId is not int ownerId) continue;
                if (ownerId == world.PlayerClanId) continue;
                if (!world.Clans.TryGetValue(ownerId, out var owner) || owner.DissolvedDay.HasValue) continue;
                ProcessSettlementOwnedByClan(world, owner, s);
            }
            phaseSw.Stop();
            settlementEventsMs += phaseSw.Elapsed.TotalMilliseconds;
        }

        // ─── TRADE PIPELINE — intent-then-apply ──────────────────────────────────────────
        // Phase 1: gather buy/sell intents per clan (read-only on world state, safe to
        //   parallelize since no world mutations happen here). For each item, the clan reads
        //   its inventory ONCE and decides sell/buy/neither — no more double TotalOf scans.
        // Phase 2: apply all sell intents → PostSellListing. Markets get fully populated.
        // Phase 3: apply all buy intents → BuyFromMarket. Buyers see the fresh stock.
        //
        // Quarterized to fire 4×/year (months 1/4/7/10) — clans don't rebalance their
        // inventories every month in real economies. Cuts ~120s off a 500y run without
        // affecting behavior in any meaningful way; the markets just get fewer but bigger
        // listings.
        if (!runStrategicDecisions)
        {
            Record("BizEvents (mgr+worker per biz)", phaseSw);   // capture monthly biz events time
            // Skip the rest of the AI for non-strategic months — just biz manager replacement
            // already ran above. Done.
            PhaseTimingsMs["BizEvents (mgr+worker per biz)"] = PhaseTimingsMs.GetValueOrDefault("BizEvents (mgr+worker per biz)") + bizMs;
            return;
        }

        var stallSettlements = new List<Settlement>();
        foreach (var s in world.Settlements.Values)
        {
            bool hasStall = false;
            foreach (var b in world.BusinessesAtSettlement(s.Id))
            {
                if ((b.Kind == BusinessKind.Storefront || b.Kind == BusinessKind.TradingPost) && b.Active)
                { hasStall = true; break; }
            }
            if (hasStall) stallSettlements.Add(s);
        }
        // Parallel trade gather — read-only on world state. At 60-90 clans this was a net loss
        // (overhead > savings), but at 300+ clans (post-plague worldbuilding) there's enough
        // per-tick work to amortize the thread spool + ConcurrentBag costs. Each thread gets a
        // small local list to minimize bag-add contention.
        var sellsBag = new System.Collections.Concurrent.ConcurrentBag<SellIntent>();
        var buysBag = new System.Collections.Concurrent.ConcurrentBag<BuyIntent>();
        phaseSw.Restart();
        System.Threading.Tasks.Parallel.ForEach(clanList, clan =>
        {
            if (clan.Id == world.PlayerClanId) return;
            var localSells = new List<SellIntent>();
            var localBuys = new List<BuyIntent>();
            GatherTradeIntents(world, clan, stallSettlements, localSells, localBuys);
            foreach (var s in localSells) sellsBag.Add(s);
            foreach (var b in localBuys) buysBag.Add(b);
        });
        var sells = new List<SellIntent>(sellsBag);
        var buys = new List<BuyIntent>(buysBag);
        phaseSw.Stop(); _dtGatherMs += phaseSw.Elapsed.TotalMilliseconds;

        // ── SELL PIPELINE — three behavior-preserving phases ──────────────────────────────────
        // Phase 1 (parallel by SELLER CLAN): resolve every sell to a final listing — debit the
        //   seller's inventory, consume its caravan/consign budget, charge consign fees — WITHOUT
        //   touching any settlement market or any other clan. Each clan runs on one thread, so its
        //   own state needs no lock. The one cross-clan effect (a consign fee credited to a HOST
        //   clan) and the diagnostic stats are collected LOCALLY, never applied here. Resolved
        //   listings are bucketed by settlement.
        // Phase 2 (sequential merge): apply the collected consign credits (the only cross-clan
        //   write) and fold the per-thread stat dicts into SellListingStats. Tiny.
        // Phase 3 (parallel by SETTLEMENT): insert resolved listings into each market. Markets are
        //   disjoint per settlement → lockless. Stock refreshed once per touched item.
        // Safe because BuyFromMarket matches CHEAPEST-FIRST, so listing insertion order is
        // irrelevant — only the SET of listings matters, identical to the old single-pass apply.
        // Per-clan listing ORDER is preserved (own-stall first, then consign, both AskPrice-desc),
        // because that order drives the per-clan caravan/consign partial-fill amounts.

        // Phase 1 — resolve, parallel by clan.
        phaseSw.Restart();
        var sellsByClan = sells.GroupBy(s => s.ClanId).ToList();
        var clanResults = new ClanSellResult[sellsByClan.Count];
        System.Threading.Tasks.Parallel.For(0, sellsByClan.Count, ci =>
        {
            var group = sellsByClan[ci];
            var res = new ClanSellResult();
            // Split into own-stall vs consign, preserving the historical processing order: own-stall
            // (AskPrice desc, ItemId, SettlementId) FIRST, then consign (AskPrice desc). Own-stall
            // before consign matters — same-item inventory is drawn by own-stall listings before
            // consign listings, exactly as the old two-pass apply did.
            var own = new List<SellIntent>();
            var con = new List<SellIntent>();
            foreach (var s in group)
                (PlayerActions.ClanOwnsStallAt(world, s.ClanId, s.SettlementId) ? own : con).Add(s);
            // LEVER 2: ESSENTIALS (food/cloth) ship before luxuries so the scarce caravan budget isn't
            // spent entirely on high-value goods (spirit herb 275 → pill 24 → cloth → food 1), which
            // left food stranded. Order: essentials first, then value-desc within each tier.
            foreach (var s in own.OrderBy(x => EssentialRank(world, x.ItemId)).ThenByDescending(x => x.AskPrice).ThenBy(x => x.ItemId).ThenBy(x => x.SettlementId))
                ResolveSellInto(world, s, res);
            foreach (var s in con.OrderBy(x => EssentialRank(world, x.ItemId)).ThenByDescending(x => x.AskPrice))
                ResolveSellInto(world, s, res);
            clanResults[ci] = res;
        });
        phaseSw.Stop(); _dtSellResolveMs += phaseSw.Elapsed.TotalMilliseconds;

        // Phase 2 — sequential merge: consign credits + stats + bucket listings by settlement.
        phaseSw.Restart();
        var listingsBySettlement = new Dictionary<int, List<Listing>>();
        foreach (var res in clanResults)
        {
            if (res is null) continue;
            foreach (var c in res.Credits) PlayerActions.ApplyConsignCredit(world, c);
            PlayerActions.MergeSellStats(res.Stats);
            foreach (var (sid, list) in res.BySettlement)
            {
                if (!listingsBySettlement.TryGetValue(sid, out var agg))
                    listingsBySettlement[sid] = agg = new List<Listing>();
                agg.AddRange(list);
            }
        }
        phaseSw.Stop(); _dtSellMergeMs += phaseSw.Elapsed.TotalMilliseconds;

        // Phase 1.5 — HAULING (sequential): move the own-caravan OVERFLOW (shortfalls) by HIRING spare
        // caravan capacity from other clans. Cross-clan (decrements hauler capacity, moves silver), so
        // it runs here after the parallel resolve, NOT inside phase 1. Value-priority: high-AskPrice
        // shortfalls get first crack at scarce hauler capacity (mirrors own-caravan value-first ship).
        // The resulting listings join listingsBySettlement for the phase-3 insert.
        phaseSw.Restart();
        var shortfalls = new List<PlayerActions.ShipShortfall>();
        foreach (var res in clanResults)
            if (res is not null) shortfalls.AddRange(res.Shortfalls);
        if (shortfalls.Count > 0)
        {
            // Competitive parallel haul: each hauler clan allocates its scarce caravan capacity to the
            // sellers it FAVORS (relationship + proximity, random tiebreak). Parallel by hauler, then a
            // sequential apply for the cross-clan fee/goods writes. Replaces the old sequential first-come.
            var haulStats = new Dictionary<int, Dictionary<string, long>>();
            foreach (var (settId, listing) in PlayerActions.HaulShortfallsCompetitive(world, shortfalls, to.Year, haulStats))
            {
                if (!listingsBySettlement.TryGetValue(settId, out var agg))
                    listingsBySettlement[settId] = agg = new List<Listing>();
                agg.Add(listing);
            }
            PlayerActions.MergeSellStats(haulStats);
        }
        phaseSw.Stop(); _dtHaulMs += phaseSw.Elapsed.TotalMilliseconds;

        // Phase 3 — insert, parallel by settlement (disjoint markets → no lock).
        phaseSw.Restart();
        System.Threading.Tasks.Parallel.ForEach(listingsBySettlement, kv =>
        {
            if (!world.Settlements.TryGetValue(kv.Key, out var sett)) return;
            var touched = new HashSet<int>();
            foreach (var listing in kv.Value)
            {
                PlayerActions.InsertResolvedListing(sett, listing);
                touched.Add(listing.ItemDefId);
            }
            foreach (var itemId in touched) PlayerActions.RefreshStock(world, sett, itemId);
        });
        phaseSw.Stop(); _dtSellInsertMs += phaseSw.Elapsed.TotalMilliseconds;

        // BUY APPLY — parallel by settlement (disjoint markets), bid-priority auction within each, then
        // sequential accounting. Phase A resolves matches + decrements stock in parallel; phase B applies
        // all clan/counter writes sequentially (race-free + deterministic).
        phaseSw.Restart();
        var buysBySett = buys.GroupBy(b => b.SettlementId).OrderBy(g => g.Key).ToList();
        var fillsByGroup = new List<PlayerActions.BuyFill>[buysBySett.Count];
        System.Threading.Tasks.Parallel.For(0, buysBySett.Count, gi =>
        {
            var grp = buysBySett[gi];
            var local = new List<PlayerActions.BuyFill>();
            fillsByGroup[gi] = local;
            if (!world.Settlements.TryGetValue(grp.Key, out var sett)) return;
            // Auction order: highest bid first, then largest order, then clan id (deterministic tiebreak).
            foreach (var b in grp.OrderByDescending(x => x.MaxPrice).ThenByDescending(x => x.Qty).ThenBy(x => x.ClanId))
            {
                var f = PlayerActions.ResolveBuy(world, b.ClanId, sett, b.ItemId, b.Qty, b.MaxPrice);
                if (f is not null) local.Add(f);
            }
        });
        foreach (var grp in fillsByGroup)
            foreach (var f in grp)
                PlayerActions.ApplyBuyFill(world, f);
        phaseSw.Stop(); _dtBuyApplyMs += phaseSw.Elapsed.TotalMilliseconds;

        PhaseTimingsMs["BizEvents (mgr+worker per biz)"] = PhaseTimingsMs.GetValueOrDefault("BizEvents (mgr+worker per biz)") + bizMs;
        PhaseTimingsMs["SettlementEvents (gov+worker)"] = PhaseTimingsMs.GetValueOrDefault("SettlementEvents (gov+worker)") + settlementEventsMs;
        // Parent buckets kept for continuity (same keys as before) = sums of their per-method splits.
        PhaseTimingsMs["DecideForFamily (build new biz)"] = PhaseTimingsMs.GetValueOrDefault("DecideForFamily (build new biz)") + dffMs + spiritFarmMs + caravanMs;
        PhaseTimingsMs["DecideSettlement (buy new sett)"] = PhaseTimingsMs.GetValueOrDefault("DecideSettlement (buy new sett)") + leasedBizMs + decideSettMs;
        // Per-method split (the next-hotspot profile). Each is cumulative since sim start.
        PhaseTimingsMs["  decide.DecideForFamily"] = PhaseTimingsMs.GetValueOrDefault("  decide.DecideForFamily") + dffMs;
        PhaseTimingsMs["  decide.DecideSpiritFarm"] = PhaseTimingsMs.GetValueOrDefault("  decide.DecideSpiritFarm") + spiritFarmMs;
        PhaseTimingsMs["  decide.DecideCaravan"] = PhaseTimingsMs.GetValueOrDefault("  decide.DecideCaravan") + caravanMs;
        PhaseTimingsMs["  decide.DecideLeasedBusiness"] = PhaseTimingsMs.GetValueOrDefault("  decide.DecideLeasedBusiness") + leasedBizMs;
        PhaseTimingsMs["  decide.DecideSettlement"] = PhaseTimingsMs.GetValueOrDefault("  decide.DecideSettlement") + decideSettMs;
        double sellApplyMs = _dtSellResolveMs + _dtSellMergeMs + _dtHaulMs + _dtSellInsertMs;
        PhaseTimingsMs["DecideTrade (market post/buy)"] = _dtGatherMs + sellApplyMs + _dtBuyApplyMs;

        // Trade pipeline sub-phase breakdown (cumulative since sim start).
        PhaseTimingsMs["  Trade.gatherIntents"] = _dtGatherMs;
        PhaseTimingsMs["  Trade.sellApply"] = sellApplyMs;
        PhaseTimingsMs["    sell.resolve (parallel by clan)"] = _dtSellResolveMs;
        PhaseTimingsMs["    sell.merge (sequential)"] = _dtSellMergeMs;
        PhaseTimingsMs["    sell.haul (sequential)"] = _dtHaulMs;
        PhaseTimingsMs["    sell.insert (parallel by settlement)"] = _dtSellInsertMs;
        PhaseTimingsMs["  Trade.buyApply"] = _dtBuyApplyMs;
    }

    /// <summary>Per-business event chain. For each business owned by the clan:
    ///   EVENT 1: Manager check — if dead/missing, mark the loss and try to promote a fresh
    ///            manager. Prefer prime working-age adults (30-40); fall back to any adult.
    ///   EVENT 2: Worker check — for each open slot, hire candidates in this priority order:
    ///            own clan members (free labor) → same-settlement chars (paid wages).
    ///
    /// Narrowing the cross-clan hire search to "same settlement" instead of "same region" cuts
    /// the candidate pool from ~10k chars per region down to ~1.5k chars per settlement — a
    /// 6-7x reduction in the per-tick scan cost, which used to be the dominant hot path here.
    /// </summary>
    private static void ProcessBusinessEvents(GameWorld world, Clan clan, InGameDate today)
    {
        foreach (var biz in world.BusinessesOf(clan.Id).ToList())
        {
            if (!biz.Active) continue;

            // FAST PATH for basic businesses (farms, weavers, shops, mines, caravans): in the
            // abstracted-mortals model these auto-produce from local MortalPop without needing
            // named Character managers/workers. Skip the per-character hiring scan entirely —
            // BusinessSystem checks MortalPop directly when ticking production. This is the
            // 200+ second perf fix: with 7k Earth+ Characters across ~5k businesses,
            // scanning CharactersOf per-business per-month found nothing 99% of the time.
            if (!EconomySim.Economy.BusinessKinds.RequiresCultivatorWorkforce(biz.Kind)) continue;

            // ── EVENT 1: Manager check ──
            bool managerAlive = biz.ManagerCharacterId is int mid
                && world.Characters.TryGetValue(mid, out var mgr)
                && mgr.IsAlive;
            if (!managerAlive)
            {
                biz.ManagerCharacterId = null;
                biz.LastManagerLossMonth = MonthIndex(today); // BusinessSystem uses this for 50% prod

                // Promote first idle prime-age adult (30-40). Common case → fast.
                Character? successor = null;
                foreach (var m in world.CharactersOf(clan.Id))
                {
                    if (m.Job.Kind != JobKind.Idle) continue;
                    int age = m.Age;
                    if (age >= 30 && age <= 40) { successor = m; break; }
                }
                // Fallback to any idle adult if no prime-age candidate available.
                if (successor is null)
                {
                    foreach (var m in world.CharactersOf(clan.Id))
                    {
                        if (m.Job.Kind != JobKind.Idle) continue;
                        if (LifeStages.FromAge(m.Age) >= LifeStage.Adult) { successor = m; break; }
                    }
                }
                // Final fallback: promote a living worker (clean up the stale id from the
                // worker list). Keeps the biz running even when the family has no idle adults.
                if (successor is null)
                {
                    for (int wi = 0; wi < biz.WorkerCharacterIds.Count; wi++)
                    {
                        int wid = biz.WorkerCharacterIds[wi];
                        if (world.Characters.TryGetValue(wid, out var w) && w.IsAlive
                            && w.AffiliationClanId == clan.Id && LifeStages.FromAge(w.Age) >= LifeStage.Adult)
                        {
                            biz.WorkerCharacterIds.RemoveAt(wi);
                            successor = w;
                            break;
                        }
                    }
                }
                if (successor is not null)
                    PlayerActions.AssignManager(world, clan.Id, biz.Id, successor.Id);
            }

            // ── EVENT 2: Worker check ──
            // Workers were already pruned from dead state by CharacterDeath.Process, so any
            // entries in WorkerCharacterIds are alive. Count open slots and try to fill them.
            int cap = BusinessKinds.WorkerCap(biz.Kind, biz.Level);
            int openSlots = cap - biz.WorkerCharacterIds.Count;
            if (openSlots <= 0) continue;

            // Determine the relevant settlement for hiring (where the biz is or where the clan
            // mostly lives, depending on biz type).
            int? hiringSettlementId = biz.LocationSettlementId;
            if (hiringSettlementId is null)
            {
                // OwnedTile biz: use first clan member's settlement as the "home" pool.
                foreach (var m in world.CharactersOf(clan.Id))
                {
                    if (m.LocationSettlementId is int sid) { hiringSettlementId = sid; break; }
                }
            }

            // 2a. Try own clan members first — free labor, no wage check.
            foreach (var m in world.CharactersOf(clan.Id))
            {
                if (openSlots <= 0) break;
                if (m.Job.Kind != JobKind.Idle) continue;
                if (LifeStages.FromAge(m.Age) < LifeStage.Adult) continue;
                var r = PlayerActions.AssignWorker(world, clan.Id, biz.Id, m.Id);
                if (r.Success) openSlots--;
            }
            if (openSlots <= 0) continue;

            // 2b. Hire from the SAME SETTLEMENT — gated by wage runway.
            if (hiringSettlementId is not int settlementId) continue;
            int wage = BusinessKinds.WageFor(biz.Kind);
            int currentHired = biz.WorkerCharacterIds.Count(wid =>
                world.Characters.TryGetValue(wid, out var w) && w.AffiliationClanId != clan.Id);
            int silver = clan.TotalCash(world.Core.Silver, world.Core.Gold);
            int sustainableHires = Math.Max(0, (silver - currentHired * wage * 6) / Math.Max(1, wage * 6));
            int toHire = Math.Min(openSlots, sustainableHires);
            if (toHire <= 0) continue;

            // Pool is already settlement-indexed → cheap iteration over ~1.5k chars, not the
            // ~64k region-wide pool the old code scanned.
            foreach (var c in world.CharactersIn(settlementId))
            {
                if (toHire <= 0) break;
                if (c.AffiliationClanId is not int aid) continue;
                if (aid == clan.Id || aid == world.PlayerClanId) continue;
                if (c.Job.Kind != JobKind.Idle) continue;
                if (LifeStages.FromAge(c.Age) < LifeStage.Adult) continue;
                var r = PlayerActions.AssignWorker(world, clan.Id, biz.Id, c.Id);
                if (r.Success)
                {
                    toHire--;
                    world.LogEvent($"{biz.Name} hired {c.FullName} ({c.SurName} family) at {wage}s/mo.");
                }
            }
        }
    }

    /// <summary>Per-settlement subsistence foraging from a SHARED resource pool. Only NON-JOB
    /// residents (no manager/worker assignment) contribute to forage demand and receive shares.
    /// Workers and managers eat from biz output that already flows into the same clan inventory,
    /// so this avoids double-counting. Pool capped per settlement; overpopulation → fractional
    /// rations → hunger → real Malthusian cap.</summary>
    private void SettlementForage(GameWorld world, InGameDate today)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // PHASE 1 (COUNT): Read each clan's cached ForagersBySettlement (refreshed annually in
        // the NpcEventSystem aging pass). Previously this was a parallel scan of every member of
        // every clan, every month (~25s of 1000y wall time). Now it's just dictionary reads —
        // the actual counting work happens once a year inside the loop that was already iterating
        // every character for the vitality recompute. Stale by up to ~12 months, which is fine
        // for proportional food distribution.
        var bySettlement = new Dictionary<int, List<(Clan clan, int residents, int anchorTileId)>>();
        foreach (var clan in world.Clans.Values)
        {
            if (clan.Id == world.PlayerClanId) continue;
            if (clan.ForagersBySettlement.Count == 0) continue;
            foreach (var (sid, bucket) in clan.ForagersBySettlement)
            {
                if (bucket.Count == 0) continue;
                if (!bySettlement.TryGetValue(sid, out var list))
                    bySettlement[sid] = list = new List<(Clan, int, int)>();
                list.Add((clan, bucket.Count, bucket.AnchorTileId));
            }
        }
        Record("Forage.1 count (parallel)", sw);

        // PHASE 2 (DISTRIBUTE): Mystical-Herb foraging only. The old food + CommonHerb forage
        // was relevant when settlements bootstrapped a small starting pop, but at 100M-pop
        // scale, farm/weaver/herb-garden production handles all of those — foraging just added
        // a tiny supplement that did nothing meaningful. Now foraging is purely the Mystical-
        // Herb hunt for idle cultivators.
        sw.Restart();
        foreach (var (sid, list) in bySettlement)
        {
            if (!world.Settlements.TryGetValue(sid, out var s)) continue;

            // ── Mystical Herb forage — rare drop for IDLE CULTIVATORS only. Per-cultivator
            // monthly chance to find one (no settlement pool to drain — these are magical/exotic,
            // not depleted by farming). Pure income mechanism for cultivator clans, particularly
            // useful for cash-strapped ones who can sell the find.
            foreach (var (clan, _, anchorTileId) in list)
            {
                if (!clan.IdleCultivatorsBySettlement.TryGetValue(sid, out var idleCults)) continue;
                int rolls = idleCults.Count;
                if (rolls <= 0) continue;
                // 1.5% per cultivator per month → expected ~18% chance per cultivator per year
                // → a clan with 10 idle cultivators finds ~1.8 herbs/year on average.
                int foundHerbs = 0;
                var rng = new Random(HashCode.Combine(clan.Id, sid, today.Year, today.Month, 0x4D7950));
                for (int i = 0; i < rolls; i++) if (rng.NextDouble() < 0.015) foundHerbs++;
                if (foundHerbs <= 0) continue;
                HandleMysticalHerbFinds(world, clan, anchorTileId, foundHerbs);
            }
        }
        Record("Forage.2 distribute", sw);
    }

    /// <summary>Decide whether the clan keeps Mystical Herbs (for cultivation use) or sells
    /// them (for silver income). Decision: compute clan's silver-per-capita percentile in the
    /// world's distribution and apply a SMOOTH GRADIENT (not a hard cutoff):
    ///   sellChance = 1.10 − percentile, clamped to [0.05, 0.95]
    /// Crossing 50% sell at percentile 0.60 — the "inflection point" between poor and rich.
    /// Examples:
    ///   percentile 0.0 (poorest):  sellChance = 0.95   → almost certain sell
    ///   percentile 0.3:            sellChance = 0.80
    ///   percentile 0.6:            sellChance = 0.50   ← inflection
    ///   percentile 0.8:            sellChance = 0.30
    ///   percentile 1.0 (richest):  sellChance = 0.10
    /// Cleaner narrative — a mid-tier clan sells some, keeps some, rather than binary.
    ///
    /// Sell path: immediate silver materialization at 110% of base price (wandering-merchant
    /// sale, bypasses the market listing pipeline). High BasePrice (1500s) makes even one
    /// herb a meaningful income event for a poor clan.</summary>
    private static void HandleMysticalHerbFinds(GameWorld world, Clans.Clan clan, int anchorTileId, int foundCount)
    {
        if (foundCount <= 0) return;
        clan.CumulativeMysticalHerbsFound += foundCount;
        // Found herbs go into the clan's STORES — they're a premium cultivation booster. The clan
        // keeps what its own cultivators need and lists the surplus on the OPEN MARKET (DecideTrade),
        // where cultivating clans buy them with real silver. (Previously they were auto-converted to
        // silver off-market — a faucet that conjured money and bypassed trade entirely.)
        clan.GetOrCreateInventoryAt(anchorTileId).Add(world.Core.MysticalHerb, foundCount);
    }

    /// <summary>Family-side trade with FOOD-FIRST priority. Order each tick:
    ///   1. Sell food surplus (if any).
    ///   2. Sell cloth surplus (if any).
    ///   3. If food is critically low, dump cloth aggressively to raise silver.
    ///   4. Buy food (deficit-driven) — highest priority for the silver we have.
    ///   5. Buy cloth (only if there's silver left over after food is secure).
    /// This way a family with cloth surplus and food deficit will trade cloth for food in a
    /// single tick instead of starving while hoarding cloth.</summary>
    // Trade intents — built by GatherTradeIntents (Phase 1), executed by ApplySellIntents
    // (Phase 2) and ApplyBuyIntents (Phase 3). Splitting intent-from-apply makes the per-clan
    // intent gathering read-only on world state, which means we get easy parallelism later,
    // AND we avoid the redundant inventory scans the old TrySellSurplus/TryBuyDeficit pair was
    // doing (each item used to call clan.TotalOf TWICE — once for sell, once for buy).
    private readonly record struct SellIntent(int ClanId, int SettlementId, int ItemId, int Qty, int AskPrice);
    private readonly record struct BuyIntent(int ClanId, int SettlementId, int ItemId, int Qty, int MaxPrice);

    /// <summary>Per-clan output of the parallel sell-RESOLVE pass (phase 1). One instance per clan,
    /// written by a single thread, so its plain dicts/lists need no synchronization. Merged
    /// sequentially in phase 2 (credits applied, stats folded, listings bucketed per settlement).</summary>
    private sealed class ClanSellResult
    {
        public readonly Dictionary<int, List<Listing>> BySettlement = new();
        public readonly List<PlayerActions.ConsignCredit> Credits = new();
        public readonly List<PlayerActions.ShipShortfall> Shortfalls = new();
        public readonly Dictionary<int, Dictionary<string, long>> Stats = new();
    }

    /// <summary>Resolve one sell intent into a clan's result bucket (phase 1). Touches only the
    /// seller clan + the caller-owned <paramref name="res"/>; the host consign credit and the
    /// own-caravan overflow (shortfall) are RECORDED, not applied. See PlayerActions.ResolveSellListing.</summary>
    /// <summary>LEVER 2 ship-priority tier: essentials (food/cloth, survival goods) = 0 ship FIRST;
    /// everything else = 1. Used to order both own-caravan resolve and hired-haul allocation so the
    /// scarce transport budget isn't monopolized by high-value luxuries, stranding food.</summary>
    private static int EssentialRank(GameWorld world, int itemId)
        => (itemId == world.Core.Food || itemId == world.Core.Cloth) ? 0 : 1;

    private static void ResolveSellInto(GameWorld world, SellIntent s, ClanSellResult res)
    {
        var r = PlayerActions.ResolveSellListing(world, s.ClanId, s.SettlementId, s.ItemId, s.Qty, s.AskPrice, res.Stats);
        if (r.Credit is PlayerActions.ConsignCredit cc) res.Credits.Add(cc);
        if (r.Shortfall is PlayerActions.ShipShortfall sf) res.Shortfalls.Add(sf);
        if (r.Listing is Listing l)
        {
            if (!res.BySettlement.TryGetValue(s.SettlementId, out var list))
                res.BySettlement[s.SettlementId] = list = new List<Listing>();
            list.Add(l);
        }
    }

    // Sub-phase accumulators for the trade pipeline (cumulative since sim start).
    private static double _dtGatherMs;       // Gather: GatherTradeIntents (parallel, read-only)
    private static double _dtSellResolveMs;  // Sell phase 1: resolve, parallel by clan
    private static double _dtSellMergeMs;    // Sell phase 2: sequential credit + stat merge
    private static double _dtHaulMs;         // Sell phase 1.5: sequential hauler-matching for overflow
    private static double _dtSellInsertMs;   // Sell phase 3: insert, parallel by settlement
    private static double _dtBuyApplyMs;     // Buy: BuyFromMarket for all buys

    /// <summary>Phase 1 of the trade pipeline. For one clan, walk inventory ONCE per item,
    /// emit a SellIntent or BuyIntent (or neither). Read-only on world state — no listings get
    /// posted, no silver moves. The actual market mutations happen later in apply phases. This
    /// is the parallel-safe phase: clans can run in parallel because they only read.
    ///
    /// CROSS-REGION TRADE: if the clan owns a TradingPost, the AI scans ALL settlements with
    /// stalls (passed in as stallSettlements) and picks the destination with the best price for
    /// each item — highest CurrentPrice for sells, lowest for buys. Foreign trades trigger the
    /// 10% annual tax tracked via Clan.AnnualForeignTradeVolume. Without a TradingPost, the
    /// clan can only trade at its home settlement (local only).</summary>
    private static void GatherTradeIntents(GameWorld world, Clan clan,
        IReadOnlyList<Settlement> stallSettlements,
        List<SellIntent> sells, List<BuyIntent> buys)
    {
        var members = world.CharactersOf(clan.Id);
        int memCount = members.Count;
        // A clan with NO cultivators still operates as long as it has mortals to feed — it buys
        // food/cloth at market for its MortalPop (and sells surplus). Only truly empty clans bail.
        // This is the main reason cadet branches starved: they split off with few/no cultivators,
        // got skipped by the trade AI entirely, and couldn't feed their mortals from the market.
        if (memCount == 0 && clan.MortalPop.Total == 0) return;

        // Home settlement: a member's settlement if we have cultivators; otherwise (pure-mortal
        // clan) the settlement holding the most of this clan's mortals, then one it owns.
        int? homeSettlement = null;
        foreach (var m in members)
            if (m.LocationSettlementId is int sid) { homeSettlement = sid; break; }
        if (homeSettlement is null)
            homeSettlement = FindMortalHomeSettlement(world, clan.Id);
        if (homeSettlement is null || !world.Settlements.TryGetValue(homeSettlement.Value, out var settlement))
            return;
        int settlementId = settlement.Id;

        // TradingPost ownership unlocks cross-region market scanning. Without one, the clan
        // is stuck trading at its home settlement only.
        bool hasTradingPost = false;
        foreach (var b in world.BusinessesOf(clan.Id))
        {
            if (b.Kind == BusinessKind.TradingPost && b.Active) { hasTradingPost = true; break; }
        }

        // Setup (one TotalCash, threshold math). Old code called TotalCash twice or more —
        // top of DecideTrade AND inside each TryBuyDeficit.
        int silverNow = clan.TotalCash(world.Core.Silver, world.Core.Gold);
        double silverPerMember = (double)silverNow / Math.Max(1, memCount);
        bool silverPoor = silverPerMember < 20.0;     // ~1 month of subsistence-equivalent
        double sellAboveMul = silverPoor ? 0.75 : 1.0;
        // Cultivator count up here (was inside spirit-herb block) — pill threshold uses it too.
        int cultivatorCount = clan.AdultCultivatorCount;

        // Planning population — max of current pop and the clan's rolling peak (decays at
        // ~50%/year toward current). Stops oscillation when a clan briefly loses members
        // (a couple of elder deaths) and the food thresholds would otherwise crash → panic-sell
        // → can't re-buy when pop rebounds. By anchoring food math to the recent peak, the
        // clan keeps its food buffer through temporary dips and only releases reserves once
        // the smaller pop is sustained.
        int planningPop = Math.Max(memCount, clan.RecentPeakPopulationCount);
        // MORTAL-AWARE FOOD + CLOTH PLANNING. MortalPop eats food (the hunger pass feeds it and
        // starves it — see NpcEventSystem) and wears cloth, but was invisible to the thresholds
        // below, which counted only Character-objects (cultivators). A clan with 11k cultivators
        // and 4.6M mortals sized its food need to 11k mouths, saw its stock as "hundreds of
        // months," and never bought or produced for the other 99% — the dominant cause of
        // late-game famine (planning saw ~300K mouths while real consumption was 148M). Fold
        // MortalPop into the food + cloth population. Cultivation goods (pills/herbs/spirit herbs)
        // stay cultivator-scaled on purpose.
        int mortalPop = clan.MortalPop.Total;
        int foodPlanningPop = planningPop + mortalPop;
        int clothPlanningPop = memCount + mortalPop;
        // Per-cycle market listing cap scales with clan SIZE (not its absurd hoard), so large
        // producers actually circulate surplus instead of dumping a flat 30 units/cycle while
        // sitting on millions. Sized to the mortal-inclusive food population so a clan feeding
        // millions can list proportionally. Actual qty sold is still min(70% of surplus, cap),
        // so this just lifts the ceiling for big producers; small clans keep a sane floor. Drives
        // both food (below) and cloth (clothCap = listingCap).
        int listingCap = Math.Max(silverPoor ? 200 : 100, foodPlanningPop * (silverPoor ? 60 : 30));
        int foodTarget = foodPlanningPop * 10; // 10-month stockpile target — fed by 8mo trigger,
                                                // small enough to keep the market liquid (the 18mo
                                                // target was starving everyone of food listings).
        int clothTarget = clothPlanningPop * 3;

        // ── FOOD ── one TotalOf, branch sell/buy/neither. Four anti-oscillation layers:
        //   A) sellAbove = 24 months (was 12) — only sell at genuine multi-year surplus.
        //   B) Retention = 70% (was 90%) — keep 30% of the excess when selling.
        //   C) FoodCrisisCooldownMonths gate — recent famine blocks sells for 12 months.
        //   D) planningPop on all three thresholds — sized to the recent peak, not the
        //      instantaneous member count. The big fix: a clan that loses 200 members in a
        //      bad winter no longer has its sell threshold crash, so they don't dump 7k food
        //      they'll need next year when births rebound.
        int foodHave = clan.TotalOf(world.Core.Food);
        int foodSellAbove = (int)(foodPlanningPop * 24 * sellAboveMul);
        int foodBuyBelow = foodPlanningPop * 8;
        if (clan.FoodCrisisCooldownMonths == 0 && foodHave > foodSellAbove && foodHave > 4)
        {
            int qty = Math.Min((int)((foodHave - foodSellAbove) * 0.7), listingCap);
            if (qty > 0)
            {
                var dest = PickSellDest(world, hasTradingPost, settlement, stallSettlements, world.Core.Food);
                sells.Add(new SellIntent(clan.Id, dest.Id, world.Core.Food, qty,
                    AskPriceFor(world, dest, world.Core.Food)));
            }
        }
        else if (foodHave < foodBuyBelow)
        {
            var dest = PickBuyDest(world, hasTradingPost, settlement, stallSettlements, world.Core.Food);
            TryAddBuyIntent(buys, clan.Id, dest, world.Core.Food, foodTarget, foodHave, silverNow, world);
        }
        bool foodCrisis = foodHave < foodPlanningPop * 3;

        // ── CLOTH ── same 90%-of-excess rule, but with food-crisis override that drains cloth
        // down to 1/member to raise emergency food-buying silver. Buys suppressed in crisis.
        int clothHave = clan.TotalOf(world.Core.Cloth);
        int clothSellAbove = foodCrisis ? clothPlanningPop : (int)(clothPlanningPop * 6 * sellAboveMul);
        int clothCap = foodCrisis ? listingCap * 2 : listingCap;
        int clothBuyBelow = clothPlanningPop * 3;
        if (clothHave > clothSellAbove && clothHave > 4)
        {
            // Crisis: still drain aggressively (the whole point is to convert cloth to silver
            // FAST). Normal: 90% of excess above sellAbove.
            int qty = foodCrisis
                ? Math.Min(clothHave - memCount, clothCap)
                : Math.Min((int)((clothHave - clothSellAbove) * 0.9), clothCap);
            if (qty > 0)
            {
                var dest = PickSellDest(world, hasTradingPost, settlement, stallSettlements, world.Core.Cloth);
                sells.Add(new SellIntent(clan.Id, dest.Id, world.Core.Cloth, qty,
                    AskPriceFor(world, dest, world.Core.Cloth)));
            }
        }
        else if (clothHave < clothBuyBelow && !foodCrisis)
        {
            var dest = PickBuyDest(world, hasTradingPost, settlement, stallSettlements, world.Core.Cloth);
            TryAddBuyIntent(buys, clan.Id, dest, world.Core.Cloth, clothTarget, clothHave, silverNow, world);
        }

        // ── MORTAL PILL ── dynamic sell threshold reflecting the clan's actual situation:
        //   • pillTarget = baseline desire (clan health) + 2 per cultivator (each cultivator
        //     consumes ~1 pill/month so they need a buffer)
        //   • pillSellAbove = 3× target (hold 3 "months" of supply before selling excess)
        //   • silverPoor clans HALVE pillSellAbove — they need cash more than they need pills,
        //     dump aggressively to fund other priorities (food, biz upgrades, settlements)
        // Net effect: a wealthy cultivator-heavy clan rarely sells (cultivation-first); a small
        // or cash-strapped clan with few cultivators dumps eagerly (profit-first).
        int pillHave = clan.TotalOf(world.Core.MortalPill);
        int pillTarget = (int)(clan.PillDesire / 10.0) + 2 + cultivatorCount * 2;
        int pillFloor = Math.Max(0, pillTarget / 2);
        int pillSellAbove = pillTarget * 3;
        if (silverPoor) pillSellAbove = pillSellAbove / 2;
        if (pillHave > pillSellAbove)
        {
            int qty = Math.Min((int)((pillHave - pillSellAbove) * 0.9), 20);
            if (qty > 0)
            {
                var dest = PickSellDest(world, hasTradingPost, settlement, stallSettlements, world.Core.MortalPill);
                sells.Add(new SellIntent(clan.Id, dest.Id, world.Core.MortalPill, qty,
                    AskPriceFor(world, dest, world.Core.MortalPill)));
            }
        }
        else if (pillHave < pillFloor + 1)
        {
            var dest = PickBuyDest(world, hasTradingPost, settlement, stallSettlements, world.Core.MortalPill);
            TryAddBuyIntent(buys, clan.Id, dest, world.Core.MortalPill, pillTarget, pillHave, silverNow, world);
        }

        // ── SPIRIT HERB ── single TotalOf, branch on cultivator count (declared above).
        int herbHave = clan.TotalOf(world.Core.SpiritHerb);
        if (cultivatorCount > 0)
        {
            int herbTarget = cultivatorCount * 6;
            int herbFloor = cultivatorCount * 2;
            int herbSellAbove = herbTarget * 2;   // > 12 cultivator-months
            if (herbHave < herbFloor)
            {
                var dest = PickBuyDest(world, hasTradingPost, settlement, stallSettlements, world.Core.SpiritHerb);
                TryAddBuyIntent(buys, clan.Id, dest, world.Core.SpiritHerb, herbTarget, herbHave, silverNow, world);
            }
            else if (herbHave > herbSellAbove)
            {
                // 90% of excess above 12-month cultivator buffer. Keeps ~11 months of demand
                // instead of draining to 6 months (the old behavior caused herb oscillation
                // when cultivators consumed the buffer down to the buy floor).
                int qty = Math.Min((int)((herbHave - herbSellAbove) * 0.9), 20);
                if (qty > 0)
                {
                    var dest = PickSellDest(world, hasTradingPost, settlement, stallSettlements, world.Core.SpiritHerb);
                    sells.Add(new SellIntent(clan.Id, dest.Id, world.Core.SpiritHerb, qty,
                        AskPriceFor(world, dest, world.Core.SpiritHerb)));
                }
            }
        }
        else if (herbHave > 4)
        {
            // No cultivators — dump surplus aggressively (no internal demand to reserve for).
            int qty = Math.Min(herbHave, 30);
            var dest = PickSellDest(world, hasTradingPost, settlement, stallSettlements, world.Core.SpiritHerb);
            sells.Add(new SellIntent(clan.Id, dest.Id, world.Core.SpiritHerb, qty,
                AskPriceFor(world, dest, world.Core.SpiritHerb)));
        }

        // ── COMMON HERB ── feedstock for AlchemyShop's MortalPill recipe. AlchemyShop-owning
        // clans BUY to maintain feedstock; HerbGarden-owning clans without an AlchemyShop SELL
        // their entire output. Clans with both produce and consume internally, selling excess.
        bool hasAlchemy = false;
        bool hasHerbGarden = false;
        foreach (var b in world.BusinessesOf(clan.Id))
        {
            if (b.Kind == BusinessKind.AlchemyShop) hasAlchemy = true;
            else if (b.Kind == BusinessKind.HerbGarden) hasHerbGarden = true;
            if (hasAlchemy && hasHerbGarden) break;
        }
        int commonHerbHave = clan.TotalOf(world.Core.CommonHerb);
        if (hasAlchemy)
        {
            // AlchemyShop owner — target ~50 (10 pills' worth of feedstock), floor 20.
            int chTarget = 50;
            int chFloor = 20;
            int chSellAbove = chTarget * 3;
            if (commonHerbHave > chSellAbove && hasHerbGarden)
            {
                // 90% of excess above 3× target. Keeps ~165 in reserve for the alchemy shop.
                int qty = Math.Min((int)((commonHerbHave - chSellAbove) * 0.9), 30);
                if (qty > 0)
                {
                    var dest = PickSellDest(world, hasTradingPost, settlement, stallSettlements, world.Core.CommonHerb);
                    sells.Add(new SellIntent(clan.Id, dest.Id, world.Core.CommonHerb, qty,
                        AskPriceFor(world, dest, world.Core.CommonHerb)));
                }
            }
            else if (commonHerbHave < chFloor)
            {
                var dest = PickBuyDest(world, hasTradingPost, settlement, stallSettlements, world.Core.CommonHerb);
                TryAddBuyIntent(buys, clan.Id, dest, world.Core.CommonHerb, chTarget, commonHerbHave, silverNow, world);
            }
        }
        else if (commonHerbHave > 4)
        {
            // Non-AlchemyShop clan with CommonHerb (probably from HerbGarden) — sell aggressively.
            int qty = Math.Min(commonHerbHave, 30);
            var dest = PickSellDest(world, hasTradingPost, settlement, stallSettlements, world.Core.CommonHerb);
            sells.Add(new SellIntent(clan.Id, dest.Id, world.Core.CommonHerb, qty,
                AskPriceFor(world, dest, world.Core.CommonHerb)));
        }

        // ── MYSTICAL HERB ── premium cultivation booster (2× a spirit herb), found via foraging.
        // Cultivators consume them ~250× faster than they're foraged, so the old "sell only at 4×
        // target" gate never fired and they never traded. THE 30% RULE: a clan always lists 30% of
        // its holdings on the open market (keeps 70% for its own cultivation), so mystical herbs
        // CIRCULATE despite heavy internal demand. The annual cultivation pass drains clans to zero
        // (→ they buy), while ongoing forage re-accumulates (→ they list) — so both sides exist and
        // they actually change hands. High value + value-priority listing ships them on thin caravans.
        int mysticalHave = clan.TotalOf(world.Core.MysticalHerb);
        if (mysticalHave > 0)
        {
            int listQty = Math.Max(1, (int)(mysticalHave * 0.30));
            var sd = PickSellDest(world, hasTradingPost, settlement, stallSettlements, world.Core.MysticalHerb);
            sells.Add(new SellIntent(clan.Id, sd.Id, world.Core.MysticalHerb, listQty,
                AskPriceFor(world, sd, world.Core.MysticalHerb)));
        }
        else if (cultivatorCount > 0)
        {
            // Drained to zero — a cultivating clan buys to fuel breakthroughs (the demand side).
            var bd = PickBuyDest(world, hasTradingPost, settlement, stallSettlements, world.Core.MysticalHerb);
            TryAddBuyIntent(buys, clan.Id, bd, world.Core.MysticalHerb, cultivatorCount * 2, mysticalHave, silverNow, world);
        }
    }

    /// <summary>Home settlement for a clan with no Character members: the settlement holding the
    /// most of its abstract mortals, else one it owns. Lets pure-mortal clans still trade for food.</summary>
    private static int? FindMortalHomeSettlement(GameWorld world, int clanId)
    {
        int best = -1, bestPop = 0;
        foreach (var s in world.Settlements.Values)
            if (s.MortalPopByClan.TryGetValue(clanId, out var mp) && mp.Total > bestPop)
            { bestPop = mp.Total; best = s.Id; }
        if (best >= 0) return best;
        foreach (var s in world.Settlements.Values)
            if (s.OwnerClanId == clanId) return s.Id;
        return null;
    }

    /// <summary>Helper: anchor ask price to the Market's dynamic CurrentPrice (driven by
    /// stock/demand pressure in MarketPriceSystem). Low stock + high demand → CurrentPrice up
    /// → sellers post higher.</summary>
    private static int AskPriceFor(GameWorld world, Settlement settlement, int itemDefId)
    {
        if (!world.ItemDefs.TryGetValue(itemDefId, out var def)) return 1;
        var quote = settlement.Market.GetOrInit(itemDefId, def.BasePrice);
        return Math.Max(1, quote.CurrentPrice);
    }

    /// <summary>Pick the best destination settlement to SELL this item at. If the clan can't
    /// trade cross-region (no TradingPost), returns home. Otherwise scans all stall settlements
    /// and returns the one with the highest CurrentPrice — maximizing the seller's gross.</summary>
    private static Settlement PickSellDest(GameWorld world, bool canCrossRegion, Settlement home,
        IReadOnlyList<Settlement> stallSettlements, int itemDefId)
    {
        if (!canCrossRegion) return home;
        int bestPrice = AskPriceFor(world, home, itemDefId);
        Settlement best = home;
        foreach (var s in stallSettlements)
        {
            if (s.Id == home.Id) continue;
            int p = AskPriceFor(world, s, itemDefId);
            if (p > bestPrice) { bestPrice = p; best = s; }
        }
        return best;
    }

    /// <summary>Pick the best destination settlement to BUY this item from. If the clan can't
    /// trade cross-region, returns home. Otherwise scans all stall settlements with available
    /// stock and returns the cheapest. Falls back to home if no foreign settlement has stock.</summary>
    private static Settlement PickBuyDest(GameWorld world, bool canCrossRegion, Settlement home,
        IReadOnlyList<Settlement> stallSettlements, int itemDefId)
    {
        if (!canCrossRegion) return home;
        int bestPrice = AskPriceFor(world, home, itemDefId);
        Settlement best = home;
        foreach (var s in stallSettlements)
        {
            if (s.Id == home.Id) continue;
            if (s.Market.AvailableQty(itemDefId) <= 0) continue;
            int p = AskPriceFor(world, s, itemDefId);
            if (p < bestPrice) { bestPrice = p; best = s; }
        }
        return best;
    }

    /// <summary>Helper: build a BuyIntent if the clan has silver and the deficit is real. Mirror
    /// of old TryBuyDeficit but emits an intent instead of calling BuyFromMarket directly.</summary>
    private static void TryAddBuyIntent(List<BuyIntent> buys, int clanId, Settlement settlement,
        int itemDefId, int target, int current, int silver, GameWorld world)
    {
        if (!world.ItemDefs.TryGetValue(itemDefId, out var def)) return;
        if (silver <= 0) return;
        if (current >= target) return;
        double shortfall = target == 0 ? 0 : 1.0 - (double)current / target;
        double urgency = 1.0 + shortfall * 1.5;
        var quote = settlement.Market.GetOrInit(itemDefId, def.BasePrice);
        int maxPrice = (int)Math.Max(1, quote.CurrentPrice * Math.Min(3.0, urgency));
        // Historical-reference ceiling: buyers refuse to pay more than 2× the long-run rolling
        // average. Without this, persistent shortage lets prices ratchet upward indefinitely
        // because buyers have no concept of "this is way more than goods historically cost."
        // Slow EMA in MarketPriceSystem means panic spikes are dampened but real long-term
        // shifts in scarcity eventually move the ceiling too.
        int historicalCeiling = (int)Math.Max(1, quote.RollingAvgPrice * 2.0);
        if (maxPrice > historicalCeiling) maxPrice = historicalCeiling;
        int wantQty = Math.Max(1, target - current);
        int affordableQty = silver / Math.Max(1, maxPrice);
        int qty = Math.Min(wantQty, affordableQty);
        if (qty <= 0) return;
        buys.Add(new BuyIntent(clanId, settlement.Id, itemDefId, qty, maxPrice));
    }

    private void DecideForFamily(GameWorld world, Clan clan, InGameDate today)
    {
        // Cheapest checks FIRST: count businesses by kind. Most clans hit the 2-farm + 2-weaver
        // cap quickly and stay there — those calls should bail out before paying for any of the
        // per-member iteration. Single pass over the (small, ~5) biz list yields everything we
        // need: counts AND whether each kind has a live producer.
        //
        // Build gate (paired with BusinessCleanupSystem): if a clan ALREADY owns a biz of kind X
        // that's unstaffed (no manager OR no workers), don't build another — they can't handle
        // what they have. Tracked per-kind so a fully-staffed Farm fleet doesn't block a needed
        // Weaver build. unstaffedAny tracks fleet-wide labor pressure: any unstaffed biz at all
        // blocks ALL new builds, since adding more biz won't help if existing ones sit idle.
        int farmCount = 0, weaverCount = 0, herbGardenCount = 0;
        bool producesFood = false, producesCloth = false, producesHerbs = false;
        bool hasAlchemyShop = false;
        bool farmUnstaffed = false, weaverUnstaffed = false, herbUnstaffed = false;
        bool unstaffedAny = false;
        // One manager per TILE covers ALL of this clan's mortal-labor biz (farms + weavers) on that
        // tile — so a clan isn't forced to spend a separate manager on every farm. Collect the tiles
        // this clan already has a mortal-labor manager on.
        var managedLaborTiles = new HashSet<int>();
        foreach (var mb in world.BusinessesOf(clan.Id))
            if ((mb.Kind == BusinessKind.Farm || mb.Kind == BusinessKind.Weaver) && mb.ManagerCharacterId is not null)
                managedLaborTiles.Add(mb.LocationTileId);
        foreach (var b in world.BusinessesOf(clan.Id))
        {
            // "Unstaffed" = the clan can't actually run it, which blocks building another of that
            // kind. Mortal-labor producers (Farm, Weaver) run on the local MortalPop and never get
            // Character workers assigned by NPCs, so they only need a MANAGER to count as staffed.
            // The old rule (manager null || workers==0) flagged EVERY mortal-labor farm/weaver as
            // unstaffed (workers are always 0), which capped each clan at ONE farm + ONE weaver
            // forever — a core cause of the famine: food/cloth production couldn't scale with the
            // mortal population. Cultivator-workforce biz (AlchemyShop) keeps manager-AND-workers.
            bool mortalLaborProducer = b.Kind == BusinessKind.Farm || b.Kind == BusinessKind.Weaver;
            // Mortal-labor biz: "staffed" means the TILE has a manager (one covers all farms/weavers
            // on it), not this individual biz. Cultivator biz still need their own manager + workers.
            bool bizUnstaffed = mortalLaborProducer
                ? !managedLaborTiles.Contains(b.LocationTileId)
                : (b.ManagerCharacterId is null || b.WorkerCharacterIds.Count == 0);
            if (bizUnstaffed && b.Active) unstaffedAny = true;

            switch (b.Kind)
            {
                case BusinessKind.Farm:
                    farmCount++;
                    if (managedLaborTiles.Contains(b.LocationTileId)) producesFood = true;
                    if (bizUnstaffed) farmUnstaffed = true;
                    break;
                case BusinessKind.HerbGarden:
                    herbGardenCount++;
                    if (b.ManagerCharacterId is not null) { producesFood = true; producesHerbs = true; }
                    if (bizUnstaffed) herbUnstaffed = true;
                    break;
                case BusinessKind.Weaver:
                    weaverCount++;
                    if (managedLaborTiles.Contains(b.LocationTileId)) producesCloth = true;
                    if (bizUnstaffed) weaverUnstaffed = true;
                    break;
                case BusinessKind.AlchemyShop:
                    hasAlchemyShop = true;
                    break;
            }
        }

        _ = unstaffedAny;   // tracked for future fleet-pressure gate; per-kind blocks below are enough for now

        // From here on we need member info. CharactersOf returns living already — no .Where needed.
        var members = world.CharactersOf(clan.Id);
        if (members.Count == 0) return;

        // Mortal-aware food + cloth production planning (matches the trade thresholds above):
        // MortalPop eats food and wears cloth, so the "do we need a Farm/Weaver?" demand is sized
        // to the whole household, not just the Characters. Without this a clan feeding millions of
        // mortals thought one Farm's output was "hundreds of months" of food and never built more
        // — farms stayed frozen at ~1,146 worldwide while population exploded 100× → famine.
        // Cultivation-good producers (HerbGarden/SpiritFarm/Alchemy) stay cultivator-scaled below.
        int mortalPop = clan.MortalPop.Total;
        int monthlyFoodDemand = members.Count + mortalPop;
        int monthlyClothDemand = Math.Max(1, (members.Count + mortalPop) / 5);
        int monthsOfFood = clan.TotalOf(world.Core.Food) / Math.Max(1, monthlyFoodDemand);
        int monthsOfCloth = clan.TotalOf(world.Core.Cloth) / monthlyClothDemand;

        // Caps lifted — only build when actually needed (urgency-driven).
        // Per-kind build gate: if the clan already owns ANY biz of this kind that is unstaffed
        // (no manager OR no workers), don't build another of that kind. Pairs with cleanup —
        // A/B verified (seed=42, 1000y): same pop result, 64min → 23min wall-clock.
        bool wantFarm = (!producesFood || monthsOfFood < UrgencyThresholdMonths) && !farmUnstaffed;
        bool wantWeaver = (!producesCloth || monthsOfCloth < UrgencyThresholdMonths) && !weaverUnstaffed;
        // HerbGarden — any clan without one wants one. AlchemyShop owners need it for their
        // own MortalPill feedstock (build aggressively if low). Other clans build it as a
        // trade-income source (CommonHerb is tradeable, and HerbGardens are cheap — 40s, no
        // node requirement). Falls behind Farm/Weaver in priority below, so survival comes
        // first; HerbGarden only builds once a clan is food + cloth secure.
        int herbsOnHand = clan.TotalOf(world.Core.CommonHerb);
        bool wantHerb = !producesHerbs && !herbUnstaffed && (hasAlchemyShop ? herbsOnHand < 100 : true);
        if (!wantFarm && !wantWeaver && !wantHerb) return;
        _ = farmCount; _ = weaverCount; _ = herbGardenCount;

        int silver = clan.TotalCash(world.Core.Silver, world.Core.Gold);

        // Pick what to build. Priority: food security first, then cloth, then herbs (only if
        // clan needs them for their AlchemyShop). Farm > Weaver > HerbGarden as fallback.
        BusinessKind kind;
        if (wantFarm && (!wantWeaver || monthsOfFood <= monthsOfCloth))
            kind = BusinessKind.Farm;
        else if (wantWeaver)
            kind = BusinessKind.Weaver;
        else
            kind = BusinessKind.HerbGarden;

        int buildCost = BusinessKinds.BuildCostSilver(kind);
        bool buildingMortalLabor = kind == BusinessKind.Farm || kind == BusinessKind.Weaver;

        // Find a target tile. Mortal-labor biz (farms/weavers) may STACK on a tile — prefer one this
        // clan already manages (its lone tile manager covers the new build), else any valid owned tile.
        // Cultivator biz still require an empty tile.
        Tile? targetTile;
        if (buildingMortalLabor)
        {
            targetTile = clan.OwnedTileIds.Select(id => world.Tiles[id])
                .FirstOrDefault(t => BusinessKinds.ValidateTile(kind, t).ok && managedLaborTiles.Contains(t.Id));
            targetTile ??= clan.OwnedTileIds.Select(id => world.Tiles[id])
                .FirstOrDefault(t => BusinessKinds.ValidateTile(kind, t).ok);
        }
        else
        {
            targetTile = clan.OwnedTileIds.Select(id => world.Tiles[id])
                .FirstOrDefault(t => BusinessKinds.ValidateTile(kind, t).ok && !world.BusinessesOnTile(t.Id).Any());
        }

        // A manager is only needed for the FIRST mortal-labor biz on a tile (fresh/unmanaged), or for
        // any cultivator biz. Stacking onto an already-managed tile reuses that tile's lone manager.
        bool tileAlreadyManaged = buildingMortalLabor && targetTile is not null && managedLaborTiles.Contains(targetTile.Id);
        Character? manager = null;
        if (!tileAlreadyManaged)
        {
            foreach (var m in members)
            {
                if (m.Job.Kind != JobKind.Idle) continue;
                if (LifeStages.FromAge(m.Age) < LifeStage.Adult) continue;
                manager = m;
                break;
            }
            if (manager is null) return;   // no idle adult to run a fresh tile
        }

        // RiskTolerance: cautious clans need 1.5× buffer, aggressive clans need 0.5× buffer.
        int adjustedBuffer = (int)(SilverBufferAfterBuild * (2.0 - clan.RiskTolerance));
        if (targetTile is null)
        {
            if (silver < ClaimCost + buildCost + adjustedBuffer) return;
            targetTile = FindClaimableTile(world, clan, members[0], kind);
            if (targetTile is null) return;
            var claim = PlayerActions.ClaimTile(world, clan.Id, targetTile.Id, ClaimCost);
            if (!claim.Success) return;
        }
        else
        {
            if (silver < buildCost + adjustedBuffer) return;
        }

        var build = PlayerActions.BuildTileBusiness(world, clan.Id, targetTile.Id, kind);
        if (!build.Success) return;

        // Assign a manager only when the tile wasn't already covered (first mortal-labor biz on it, or
        // a cultivator biz). Attach it to a still-unmanaged biz of this kind on the tile.
        if (!tileAlreadyManaged && manager is not null)
        {
            var biz = world.BusinessesOf(clan.Id).FirstOrDefault(b =>
                b.LocationTileId == targetTile.Id && b.Kind == kind && b.ManagerCharacterId is null);
            if (biz is not null) PlayerActions.AssignManager(world, clan.Id, biz.Id, manager.Id);
        }
        world.LogEvent($"{clan.SurName} family built a {BusinessKinds.Display(kind)} on tile #{targetTile.Id}.");
    }

    /// <summary>Phase 3 — caravan supply chain. A clan with a Storefront but no Caravan can't
    /// actually move goods to market (PostSellListing fails with "no caravan"). NPCs build their
    /// first Caravan as soon as they have a Storefront. Up to 3 caravans per clan to handle
    /// scaling production. Caravans are tile-based but have NO terrain requirement, so any
    /// owned tile works. Caps lifted — clans scale caravans with production volume; the natural
    /// limit is tile availability and ongoing wage costs.</summary>
    private static void DecideCaravan(GameWorld world, Clan clan)
    {
        // A caravan now pays off WITHOUT owning a stall: the direct-sell path lets any caravan owner
        // list at ANY market (paying the settlement owner the access tax). So build when the clan has
        // sellable SURPLUS to move, not only when it owns a storefront. (Was: if (!hasStall) return;)
        int caravanCount = 0;
        foreach (var b in world.BusinessesOf(clan.Id))
            if (b.Kind == BusinessKind.Caravan) caravanCount++;
        long caravanNeed = System.Math.Max(1, clan.MortalPop.Total + world.CharactersOf(clan.Id).Count);
        bool hasSurplusToShip = clan.TotalOf(world.Core.Food) > caravanNeed * 8
                                || clan.TotalOf(world.Core.Cloth) > caravanNeed * 4;
        if (!hasSurplusToShip) return;

        // Build another caravan if clan's current capacity is near-full (heuristic: clan would
        // benefit if used > 80% of last month's capacity, OR if no caravans yet).
        int currentCapacity = BusinessSystem.ClanMonthlyCaravanCapacity(world, clan);
        if (caravanCount > 0 && clan.MonthlyTransportUsedWeight < currentCapacity * 4 / 5) return;

        int silver = clan.TotalCash(world.Core.Silver, world.Core.Gold);
        int buildCost = BusinessKinds.BuildCostSilver(BusinessKind.Caravan);
        int buffer = (int)((caravanCount == 0 ? 50 : SilverBufferAfterBuild) * (2.0 - clan.RiskTolerance));

        // BEFORE building a new caravan, try upgrading an existing one — caravan capacity
        // doubles per level, so an upgrade gives more throughput per silver than a new build
        // (build = +1 caravan; upgrade existing level 1→2 = +1 caravan equivalent, plus future
        // upgrades stack exponentially). Only upgrade if at-capacity (silver to spare) and
        // the existing caravan has room to grow.
        if (caravanCount > 0 && currentCapacity > 0 && clan.MonthlyTransportUsedWeight >= currentCapacity * 4 / 5)
        {
            foreach (var b in world.BusinessesOf(clan.Id))
            {
                if (b.Kind != BusinessKind.Caravan) continue;
                if (b.Level >= BusinessKinds.MaxLevel(b.Kind)) continue;
                int upgradeCost = BusinessKinds.UpgradeCost(b.Kind, b.Level);
                if (silver >= upgradeCost + buffer)
                {
                    var ur = PlayerActions.UpgradeBusiness(world, clan.Id, b.Id);
                    if (ur.Success) return;  // one upgrade per tick, then exit
                }
            }
        }

        if (silver < buildCost + buffer) return;

        var members = world.CharactersOf(clan.Id);
        if (members.Count == 0) return;
        Character? manager = null;
        foreach (var m in members)
        {
            if (m.Job.Kind != JobKind.Idle) continue;
            if (LifeStages.FromAge(m.Age) < LifeStage.Adult) continue;
            manager = m;
            break;
        }
        if (manager is null) return;

        // Pick the first eligible owned tile (any terrain works for caravan). If the clan owns
        // no tiles, claim one — same pattern as Farm bootstrap.
        Tile? targetTile = clan.OwnedTileIds
            .Select(id => world.Tiles[id])
            .FirstOrDefault(t => BusinessKinds.ValidateTile(BusinessKind.Caravan, t).ok);
        if (targetTile is null)
        {
            if (silver < ClaimCost + buildCost + buffer) return;
            targetTile = FindClaimableTile(world, clan, members[0], BusinessKind.Caravan);
            if (targetTile is null) return;
            var claim = PlayerActions.ClaimTile(world, clan.Id, targetTile.Id, ClaimCost);
            if (!claim.Success) return;
        }

        var build = PlayerActions.BuildTileBusiness(world, clan.Id, targetTile.Id, BusinessKind.Caravan);
        if (!build.Success) return;
        var biz = world.BusinessesOf(clan.Id).FirstOrDefault(b =>
            b.LocationTileId == targetTile.Id && b.Kind == BusinessKind.Caravan && b.ManagerCharacterId is null);
        if (biz is null) return;
        PlayerActions.AssignManager(world, clan.Id, biz.Id, manager.Id);
        world.LogEvent($"{clan.SurName} family commissioned a Caravan.");
    }

    /// <summary>Spirit-herb production. Built when a SpiritHerbField tile is accessible in the
    /// clan's region and the clan can afford it (300s + buffer). One per clan. Drives the
    /// herb economy: mountain-region clans (lots of SpiritHerbField tiles) get a viable export
    /// even when they can't grow food.</summary>
    private static void DecideSpiritFarm(GameWorld world, Clan clan)
    {
        // Per-clan cap LIFTED — a clan can run a SpiritFarm on every owned SpiritHerbField tile.
        // The world-cap is then # of SpiritHerbField nodes (~48 total). Track which tiles already
        // have one so we can find a fresh target tile.
        var tilesWithSpiritFarm = new HashSet<int>();
        foreach (var b in world.BusinessesOf(clan.Id))
            if (b.Kind == BusinessKind.SpiritFarm) tilesWithSpiritFarm.Add(b.LocationTileId);

        int silver = clan.TotalCash(world.Core.Silver, world.Core.Gold);

        // ── UPGRADE BEFORE BUILD ──
        // If the clan's cultivators are under-supplied (spirit herb stock below floor), try
        // upgrading an existing SpiritFarm first. Output scales linearly with level
        // (L5 = 5× L1 production) — cheaper than claiming + building a new node tile.
        int cultivatorCount = clan.AdultCultivatorCount;
        if (cultivatorCount > 0)
        {
            int herbHave = clan.TotalOf(world.Core.SpiritHerb);
            int herbFloor = cultivatorCount * 2;
            if (herbHave < herbFloor)
            {
                foreach (var b in world.BusinessesOf(clan.Id))
                {
                    if (b.Kind != BusinessKind.SpiritFarm) continue;
                    if (b.Level >= BusinessKinds.MaxLevel(b.Kind)) continue;
                    int upCost = BusinessKinds.UpgradeCost(b.Kind, b.Level);
                    if (silver >= upCost * 3)
                    {
                        var ur = PlayerActions.UpgradeBusiness(world, clan.Id, b.Id);
                        if (ur.Success) return;  // one upgrade per tick
                    }
                }
            }
        }

        int buildCost = BusinessKinds.BuildCostSilver(BusinessKind.SpiritFarm);
        int buffer = (int)(SilverBufferAfterBuild * (2.0 - clan.RiskTolerance));
        if (silver < buildCost + buffer) return;

        var members = world.CharactersOf(clan.Id);
        if (members.Count == 0) return;
        Character? manager = null;
        foreach (var m in members)
        {
            if (m.Job.Kind != JobKind.Idle) continue;
            if (LifeStages.FromAge(m.Age) < LifeStage.Adult) continue;
            manager = m;
            break;
        }
        if (manager is null) return;

        // Find an owned tile with SpiritHerbField that doesn't yet have a SpiritFarm.
        Tile? targetTile = null;
        foreach (var tid in clan.OwnedTileIds)
        {
            if (tilesWithSpiritFarm.Contains(tid)) continue;
            if (!world.Tiles.TryGetValue(tid, out var t)) continue;
            if (!t.Nodes.Any(n => n.Kind == Economy.ResourceNodeKind.SpiritHerbField)) continue;
            // Defense: also exclude tiles where some OTHER clan already placed a SpiritFarm.
            // Use the per-tile biz index — previously scanned all ~3400 bizes per tile per clan.
            bool alreadyHere = false;
            foreach (var b in world.BusinessesOnTile(t.Id))
                if (b.Kind == BusinessKind.SpiritFarm) { alreadyHere = true; break; }
            if (alreadyHere) continue;
            targetTile = t;
            break;
        }
        if (targetTile is null)
        {
            // Try claiming a SpiritHerbField tile in clan's region.
            if (silver < ClaimCost + buildCost + buffer) return;
            if (!world.Tiles.TryGetValue(members[0].LocationTileId, out var anchorTile)) return;
            if (!world.Regions.TryGetValue(anchorTile.RegionId, out var region)) return;
            foreach (var tid in region.TileIds)
            {
                if (!world.Tiles.TryGetValue(tid, out var t)) continue;
                if (t.OwnerClanId is not null) continue;
                if (t.SettlementIds.Count > 0) continue;
                if (!t.Nodes.Any(n => n.Kind == Economy.ResourceNodeKind.SpiritHerbField)) continue;
                targetTile = t;
                break;
            }
            if (targetTile is null) return;
            var claim = PlayerActions.ClaimTile(world, clan.Id, targetTile.Id, ClaimCost);
            if (!claim.Success) return;
        }

        var build = PlayerActions.BuildTileBusiness(world, clan.Id, targetTile.Id, BusinessKind.SpiritFarm);
        if (!build.Success) return;
        var biz = world.BusinessesOf(clan.Id).FirstOrDefault(b =>
            b.LocationTileId == targetTile.Id && b.Kind == BusinessKind.SpiritFarm);
        if (biz is null) return;
        PlayerActions.AssignManager(world, clan.Id, biz.Id, manager.Id);
        world.LogEvent($"{clan.SurName} family established a Spirit Farm.");
    }

    /// <summary>Per-settlement event chain. Called by the outer per-settlement loop (which has
    /// already verified `s` is owned by `clan` and that `clan` is alive). Runs:
    ///   EVENT 0: SilverMine build — if missing and affordable.
    ///   EVENT 1: Governor check — promote from idle clan adults if missing.
    ///   EVENT 2: Worker check — hire from same-settlement adults if open slots & affordable.
    /// Was previously called per-clan with an internal foreach-settlements (O(C×S)); inverted
    /// for the O(S) win at scale.
    /// </summary>
    private static void ProcessSettlementOwnedByClan(GameWorld world, Clan clan, Settlement s)
    {
        // ── EVENT 0: SilverMine ──
        // If this settlement has no SilverMine yet and the owner has surplus silver, build
        // one. SilverMine is the ONLY silver faucet in the new economy — owners are strongly
        // incentivized to install it ASAP. Singleton per settlement (enforced by action).
        bool hasMine = false;
        foreach (var b in world.BusinessesOf(clan.Id))
        {
            if (b.Kind == BusinessKind.SilverMine && b.LocationTileId == s.TileId)
            { hasMine = true; break; }
        }
        if (!hasMine)
        {
            int silverNow = clan.TotalCash(world.Core.Silver, world.Core.Gold);
            int mineCost = BusinessKinds.BuildCostSilver(BusinessKind.SilverMine);
            if (silverNow >= mineCost + 500)
            {
                // Need an idle adult manager on hand for the build to be useful.
                Character? mineManager = null;
                foreach (var m in world.CharactersOf(clan.Id))
                {
                    if (m.Job.Kind != JobKind.Idle) continue;
                    if (LifeStages.FromAge(m.Age) < LifeStage.Adult) continue;
                    mineManager = m;
                    break;
                }
                if (mineManager is not null)
                {
                    var build = PlayerActions.BuildTileBusiness(world, clan.Id, s.TileId, BusinessKind.SilverMine);
                    if (build.Success)
                    {
                        Business? mineBiz = null;
                        foreach (var b in world.BusinessesOf(clan.Id))
                        {
                            if (b.Kind == BusinessKind.SilverMine && b.LocationTileId == s.TileId)
                            { mineBiz = b; break; }
                        }
                        if (mineBiz is not null)
                        {
                            PlayerActions.AssignManager(world, clan.Id, mineBiz.Id, mineManager.Id);
                            world.LogEvent($"{clan.SurName} family opened a silver mine in {s.Name}.");
                        }
                    }
                }
            }
        }

        // ── EVENT 1: Governor check ──
        bool govAlive = s.GovernorCharacterId is int gid
            && world.Characters.TryGetValue(gid, out var gov)
            && gov.IsAlive;
        if (!govAlive)
        {
            s.GovernorCharacterId = null;
            Character? successor = null;
            foreach (var m in world.CharactersOf(clan.Id))
            {
                if (m.Job.Kind != JobKind.Idle) continue;
                int age = m.Age;
                if (age >= 30 && age <= 40) { successor = m; break; }
            }
            if (successor is null)
            {
                foreach (var m in world.CharactersOf(clan.Id))
                {
                    if (m.Job.Kind != JobKind.Idle) continue;
                    if (LifeStages.FromAge(m.Age) >= LifeStage.Adult) { successor = m; break; }
                }
            }
            if (successor is not null)
                PlayerActions.AssignGovernor(world, clan.Id, s.Id, successor.Id);
        }

        // ── EVENT 2: Worker check ──
        // In the abstracted-mortals model, settlement workers are presumed staffed by local
        // MortalPop without needing named Character assignments. Skip the expensive per-char
        // CharactersIn() scan that previously dominated the hot path (67s of a 500y run).
        // If we later want "named officers" as a separate concept (gov staff who appear in
        // narratives), they'd be cultivator-tier and tracked differently.
    }

    /// <summary>Phase 2 — Storefront is the GATE to participating in markets. Clans need at
    /// least one in their home settlement before they can post listings. Prioritizes the home
    /// settlement (where most clan members live) so listings happen where buyers can find them,
    /// and uses a low silver threshold for the first stall so even mid-poor clans can bootstrap.
    /// After the first stall, expansion to a 2nd settlement uses the normal surplus threshold.</summary>
    private static void DecideLeasedBusiness(GameWorld world, Clan clan, Dictionary<int, List<Settlement>> settsByRegion, Dictionary<int, List<Settlement>> settsByOwner, Dictionary<int, List<Business>> bizByRegion)
    {
        // ── PHASE 1: Inventory what the clan already owns ──
        // ONE pass through the clan's businesses tallies everything we score against AND collects the
        // two sub-lists the later passes used to RE-SCAN BusinessesOf for: the alchemy shops (upgrade
        // pass) and the rent-paying leased slots (buyout pass). Both lists are in BusinessesOf order,
        // so the "first match wins / one action per tick" behavior is byte-identical to the old re-scans.
        int leasedBizCount = 0;
        int storefronts = 0, tradingPosts = 0, alchemyShops = 0;
        int herbGardens = 0;
        List<Business>? alchemyShopList = null;    // → alchemy upgrade pass (lazily allocated)
        List<Business>? leasedRentPaying = null;   // → buyout pass
        foreach (var b in world.BusinessesOf(clan.Id))
        {
            bool leased = b.LocationKind == BusinessLocationKind.LeasedSlot;
            if (leased) leasedBizCount++;
            if (leased && b.MonthlyRent > 0) (leasedRentPaying ??= new List<Business>()).Add(b);
            switch (b.Kind)
            {
                case BusinessKind.Storefront:  storefronts++;  break;
                case BusinessKind.TradingPost: tradingPosts++; break;
                case BusinessKind.AlchemyShop: alchemyShops++; (alchemyShopList ??= new List<Business>()).Add(b); break;
                case BusinessKind.HerbGarden:  herbGardens++;  break;
            }
        }
        bool hasMarketAccess = storefronts > 0 || tradingPosts > 0;

        // ── UPGRADE BEFORE BUILD ──
        // If the clan has an AlchemyShop AND enough CommonHerb feedstock on hand to feed
        // higher consumption, try upgrading. Each level adds +3 pills/mo base (3 → 6 → 9 …)
        // and consumes proportionally more CommonHerb. This is the lever that drains the
        // self-supplied alchemists' HerbGarden output and forces market buying.
        if (alchemyShopList is not null)
        {
            int silverNow = clan.TotalCash(world.Core.Silver, world.Core.Gold);
            int commonHerbOnHand = clan.TotalOf(world.Core.CommonHerb);
            if (commonHerbOnHand > 30)
            {
                foreach (var b in alchemyShopList)
                {
                    if (b.Level >= BusinessKinds.MaxLevel(b.Kind)) continue;
                    int upCost = BusinessKinds.UpgradeCost(b.Kind, b.Level);
                    if (silverNow >= upCost * 3)
                    {
                        var ur = PlayerActions.UpgradeBusiness(world, clan.Id, b.Id);
                        if (ur.Success) return;  // one upgrade per tick
                    }
                }
            }
        }

        // ── ALCHEMY-FIRST FAST PATH ──
        // Mature clans with leased portfolios spend every tick buying out / acquiring
        // existing businesses and never reach the score-and-build phase. That's why
        // alchemy shops never appeared in long sims even though the AI's scoring code
        // would have prioritized them. Short-circuit here: if the clan has herb gardens
        // (or surplus common herb), has the silver, and is under their alchemy cap,
        // build an alchemy shop NOW and skip the buyout/acquire passes this tick. The
        // pill economy depends on this — without alchemy nobody refines herbs into pills,
        // breakthrough rates stay anemic, cultivation pyramids stay shallow.
        {
            const int LeaseCostEarly = 100;  // local const not in scope yet; same value used by main path
            int settsOwnedForAlch = settsByOwner.TryGetValue(clan.Id, out var ownedAlchSetts) ? ownedAlchSetts.Count : 0;
            int alchemyCapEarly = Math.Max(1, settsOwnedForAlch * 5);
            int alchCostEarly = LeaseCostEarly + BusinessKinds.BuildCostSilver(BusinessKind.AlchemyShop);
            int silverEarly = clan.TotalCash(world.Core.Silver, world.Core.Gold);
            int commonHerbEarly = clan.TotalOf(world.Core.CommonHerb);
            bool hasHerbAccess = herbGardens > 0 || commonHerbEarly >= 50;
            int buf = (int)(SettlementBizMinSurplusSilver * (2.0 - clan.RiskTolerance));
            if (alchemyShops < alchemyCapEarly
                && hasHerbAccess
                && silverEarly >= alchCostEarly + buf)
            {
                // ONE member pass finds BOTH the target settlement (clan member's home with a free
                // slot) and an idle adult manager — each captured on its first match, identical to
                // the old two separate first-match scans.
                Settlement? homeSet = null;
                Character? mgr = null;
                foreach (var m in world.CharactersOf(clan.Id))
                {
                    if (homeSet is null && m.LocationSettlementId is int sidEarly
                        && world.Settlements.TryGetValue(sidEarly, out var s2)
                        && s2.LeasedSlots.Count < s2.SlotCount)
                        homeSet = s2;
                    if (mgr is null && m.Job.Kind == JobKind.Idle && LifeStages.FromAge(m.Age) >= LifeStage.Adult)
                        mgr = m;
                    if (homeSet is not null && mgr is not null) break;
                }
                if (homeSet is not null && mgr is not null)
                {
                    var leaseFp = PlayerActions.LeaseSlot(world, clan.Id, homeSet.Id, LeaseCostEarly);
                    if (leaseFp.Success)
                    {
                        int? slotIdxFp = homeSet.LeasedSlots.Where(kv => kv.Value == clan.Id).Select(kv => (int?)kv.Key).LastOrDefault();
                        if (slotIdxFp is not null)
                        {
                            var buildFp = PlayerActions.BuildSettlementBusiness(world, clan.Id, homeSet.Id, slotIdxFp.Value, BusinessKind.AlchemyShop);
                            if (buildFp.Success)
                            {
                                var bizFp = world.BusinessesOf(clan.Id).FirstOrDefault(b =>
                                    b.LocationSettlementId == homeSet.Id && b.LocationSlotIndex == slotIdxFp);
                                if (bizFp is not null) PlayerActions.AssignManager(world, clan.Id, bizFp.Id, mgr.Id);
                                world.LogEvent($"{clan.SurName} family opened an Alchemy Shop in {homeSet.Name}.");
                                return;
                            }
                            else
                            {
                                PlayerActions.ReleaseSlot(world, clan.Id, homeSet.Id, slotIdxFp.Value);
                            }
                        }
                    }
                }
            }
        }

        // ── BUYOUT PASS ──
        // Before building anything new, look for paying-rent businesses we could convert to
        // perpetual rent-free occupancy. Cost is 100 months of rent; only fire if the clan
        // can comfortably cover that plus a 3× cushion. Solidifies long-running operations
        // before expanding — and stops the slow leak to neighbor clans on owner-occupied
        // settlements where the owner pays rent to themselves but loses half to the fan-out.
        if (leasedRentPaying is not null)
        {
            int silverNow = clan.TotalCash(world.Core.Silver, world.Core.Gold);
            foreach (var b in leasedRentPaying)
            {
                int buyoutCost = PlayerActions.LeasedSlotBuyoutCost(b);
                if (silverNow >= buyoutCost * 3)
                {
                    var br = PlayerActions.BuyOutLeasedSlot(world, clan.Id, b.Id);
                    if (br.Success) return;  // one buyout per tick — re-check cash next time
                }
            }
        }

        // ── ACQUIRE EXISTING BUSINESSES IN OWN SETTLEMENTS ──
        // Empire-consolidation pass: scan businesses run by OTHER clans inside settlements we
        // own. Buying them out captures their tax/rent flow AND eliminates the rent we owe back
        // to them (after transfer it's our own settlement → rent-free). Costs 120% of market
        // value (5× build cost × level × 1.2); seller takes 90%, neighbors 10%. Requires a 3×
        // cushion so we don't strand ourselves cash-poor.
        if (settsByOwner.TryGetValue(clan.Id, out var ownedSetts))
        {
            int silverNow = clan.TotalCash(world.Core.Silver, world.Core.Gold);
            foreach (var sett in ownedSetts)
            {
                foreach (var b in world.BusinessesAtSettlement(sett.Id))
                {
                    if (b.OwnerClanId == clan.Id) continue;
                    if (b.LocationKind != BusinessLocationKind.LeasedSlot) continue;
                    long bizCost = PlayerActions.BusinessMarketValue(world, b) * 12 / 10;
                    if (silverNow < bizCost * 3) continue;
                    var bres = PlayerActions.OfferToBuyBusiness(world, clan.Id, b.Id);
                    if (bres.Success) return;  // one acquisition per tick
                }
            }
        }

        // ── ACQUIRE A BUSINESS IN REACH (home region always; OTHER regions need a Trading Post) ──
        // Re-enabled now that values are EARNINGS-based (expensive → few flips, so little churn). A clan
        // buys the cheapest business it can comfortably afford and the owner is willing to sell. Reach
        // mirrors trade: home region by default, the whole map if the clan owns a Trading Post.
        if (clan.HomeRegionId >= 0)
        {
            int silverNow = clan.TotalCash(world.Core.Silver, world.Core.Gold);
            if (silverNow >= 5_000)
            {
                bool hasTradingPost = false;
                foreach (var ob in world.BusinessesOf(clan.Id))
                    if (ob.Kind == BusinessKind.TradingPost && ob.Active) { hasTradingPost = true; break; }

                Business? bestBuy = null; long bestCost = long.MaxValue;
                void ConsiderRegion(List<Business> regionBiz)
                {
                    foreach (var b in regionBiz)
                    {
                        if (b.OwnerClanId == clan.Id) continue;
                        long cost = PlayerActions.BusinessMarketValue(world, b) * 12 / 10;
                        if (silverNow < cost * 3) continue;             // 3× cash cushion
                        if (cost < bestCost) { bestCost = cost; bestBuy = b; }
                    }
                }
                if (bizByRegion.TryGetValue(clan.HomeRegionId, out var homeBiz)) ConsiderRegion(homeBiz);
                if (hasTradingPost)
                    foreach (var kv in bizByRegion)
                        if (kv.Key != clan.HomeRegionId) ConsiderRegion(kv.Value);

                if (bestBuy is not null && PlayerActions.OfferToBuyBusiness(world, clan.Id, bestBuy.Id).Success)
                    return;  // one acquisition per tick
            }
        }

        // ── PHASE 2: ONE member pass → anchor (home settlement) + manager + founder count ──
        // Collapses what were THREE separate member scans (home here, the founders count inside the
        // alchemy score, and the manager scan in phase 4) into a single pass. Each value is the same
        // first-match / count as before; member state doesn't change between here and phase 4 (scoring
        // + target selection are read-only), so the manager captured here equals the old phase-4 scan.
        var members = world.CharactersOf(clan.Id);
        if (members.Count == 0) return;
        int? homeSettlementId = null;
        Character? manager = null;
        int founders = 0;
        foreach (var m in members)
        {
            if (homeSettlementId is null && m.LocationSettlementId is int sid) homeSettlementId = sid;
            if (manager is null && m.Job.Kind == JobKind.Idle && LifeStages.FromAge(m.Age) >= LifeStage.Adult) manager = m;
            if (m.Realm >= CultivationRealm.FoundationEstablishment) founders++;
        }
        if (homeSettlementId is null) return;
        if (!world.Settlements.TryGetValue(homeSettlementId.Value, out var homeSettlement)) return;
        if (!world.Tiles.TryGetValue(homeSettlement.TileId, out var anchorTile)) return;

        int silver = clan.TotalCash(world.Core.Silver, world.Core.Gold);
        const int LeaseCost = 100;
        // First Storefront uses a much lower buffer so survival-tier clans can still bootstrap.
        // RiskTolerance multiplies: cautious clans demand more cushion, aggressive ones less.
        int baseBuffer = leasedBizCount == 0 ? 100 : SettlementBizMinSurplusSilver;
        int requiredBuffer = (int)(baseBuffer * (2.0 - clan.RiskTolerance));
        int commonHerb = clan.TotalOf(world.Core.CommonHerb);

        // ── PHASE 3: SCORE each leased-slot kind, pick the highest ──
        // Utility-AI pattern — no hardcoded priority order. Each option scores against the
        // clan's actual situation; the highest-scoring affordable option wins. Result: a clan
        // missing market access ALWAYS builds Storefront first (huge score); a Storefront-having
        // clan with herbs prioritizes AlchemyShop; one with neither herbs nor TradingPost
        // prioritizes TradingPost for cross-region trade access. Inn excluded — currently has
        // no implemented behavior (it'd just be a silver sink).
        var scored = new List<(BusinessKind kind, int totalCost, int score)>(3);

        // Storefront — critical for new clans, low value once you have one
        int storefrontCost = LeaseCost + BusinessKinds.BuildCostSilver(BusinessKind.Storefront);
        if (silver >= storefrontCost + requiredBuffer)
        {
            int score;
            if (!hasMarketAccess) score = 100;   // can't sell anything without market access
            else if (clan.MonthlyConsignmentUsedWeight > MonthlyConsignmentCapWeightFloor) score = 30;   // hitting consign cap
            else if (storefronts == 0) score = 20;   // has TradingPost but no Storefront — cheaper supplement
            else score = 5;                          // pure capacity, diminishing returns
            scored.Add((BusinessKind.Storefront, storefrontCost, score));
        }

        // TradingPost — high value once basic market access exists. Unlocks cross-region trade
        // (PickSellDest / PickBuyDest scan ALL stall settlements for best price) AND triggers the
        // 10% annual foreign-trade fee path. Without anyone building these, cross-region trade
        // is dead silent — was the symptom that drove the rewrite.
        int tpCost = LeaseCost + BusinessKinds.BuildCostSilver(BusinessKind.TradingPost);
        if (silver >= tpCost + requiredBuffer)
        {
            int score;
            if (hasMarketAccess && tradingPosts == 0) score = 50;   // unlock cross-region trade
            else if (!hasMarketAccess) score = 40;                   // doubles as market access + cross-region
            else score = 5;                                          // extra capacity
            scored.Add((BusinessKind.TradingPost, tpCost, score));
        }

        // AlchemyShop — produces MortalPill, the pill economy faucet. Cap raised from
        // "1 per clan" to "5 × settlements owned" so big empires can scale alchemy with
        // their cultivator base. Old chicken-and-egg bug: alchemy needed 20+ CommonHerb on
        // hand to score, but non-alchemy clans aggressively sell all their herbs above 4
        // (see SELL HERBS pass) → never accumulated 20 → never built alchemy. Fixed by
        // letting any clan with a HerbGarden trigger the high score — herbs will
        // accumulate once they have the consumer, since the SELL pass changes behavior
        // when alchemy exists.
        int settsOwned = settsByOwner.TryGetValue(clan.Id, out var ownedSettsForCap) ? ownedSettsForCap.Count : 0;
        int alchemyCap = Math.Max(1, settsOwned * 5);
        int alchCost = LeaseCost + BusinessKinds.BuildCostSilver(BusinessKind.AlchemyShop);
        if (silver >= alchCost + requiredBuffer && alchemyShops < alchemyCap)
        {
            int score = 0;
            if (herbGardens > 0) score = 60;          // herbs incoming — alchemy unlocks the loop
            else if (commonHerb >= 50) score = 35;    // can run on bought feedstock
            // Cultivation-heavy clans get a big boost: alchemy directly fuels their power.
            // 30+ Foundation cultivators ⇒ strong incentive to add alchemy capacity, even
            // beyond their first one. (founders counted once in the phase-2 member pass.)
            if (founders >= 5)  score += 20;
            if (founders >= 30) score += 30;
            if (score > 0) scored.Add((BusinessKind.AlchemyShop, alchCost, score));
        }

        if (scored.Count == 0) return;
        scored.Sort((a, b) => b.score.CompareTo(a.score));
        var best = scored[0];
        if (best.score <= 0) return;
        BusinessKind chosenKind = best.kind;
        int chosenCost = best.totalCost;

        // ── PHASE 4: Target settlement + manager + lease + build ──
        Settlement? target = null;
        if (leasedBizCount == 0 && homeSettlement.FreeSlotCount() > 0)
            target = homeSettlement;
        if (target is null && settsByRegion.TryGetValue(anchorTile.RegionId, out var regionSetts))
        {
            // Was: scan all settlements (O(S) per clan). Now: only this region's ~5 settlements.
            foreach (var s in regionSetts)
            {
                if (s.FreeSlotCount() <= 0) continue;
                target = s;
                break;
            }
        }
        if (target is null) return;

        // manager was found in the phase-2 member pass (first idle adult; member state is unchanged
        // since then — scoring + target selection are read-only).
        if (manager is null) return;

        var lease = PlayerActions.LeaseSlot(world, clan.Id, target.Id, LeaseCost);
        if (!lease.Success) return;
        int? slotIdx = target.LeasedSlots.Where(kv => kv.Value == clan.Id).Select(kv => (int?)kv.Key).LastOrDefault();
        if (slotIdx is null) return;

        var build = PlayerActions.BuildSettlementBusiness(world, clan.Id, target.Id, slotIdx.Value, chosenKind);
        if (!build.Success)
        {
            PlayerActions.ReleaseSlot(world, clan.Id, target.Id, slotIdx.Value);
            return;
        }
        var biz = world.BusinessesOf(clan.Id).FirstOrDefault(b =>
            b.LocationSettlementId == target.Id && b.LocationSlotIndex == slotIdx);
        if (biz is null) return;
        PlayerActions.AssignManager(world, clan.Id, biz.Id, manager.Id);
        world.LogEvent($"{clan.SurName} family opened a {BusinessKinds.Display(chosenKind)} in {target.Name}.");
    }

    /// <summary>Threshold above which a clan is treated as "hitting the consignment cap" in
    /// utility scoring — paying 5% fees instead of using their own stall. 80% of the per-month
    /// weight cap. Used by DecideLeasedBusiness to boost Storefront priority for high-volume
    /// clans who'd save by owning a stall outright.</summary>
    private const int MonthlyConsignmentCapWeightFloor = PlayerActions.MonthlyConsignmentCapWeight * 4 / 5;

    /// <summary>Wealthy clans expand by buying an unowned settlement in their home region, then
    /// assigning a governor from family. Once owned, they collect the 7% market tax (main
    /// income), plus rent share and flat tenant tax. Locked until SettlementOwnershipUnlockYear
    /// (Y100) so worldgen has time to build LastYearMarketSilverFlow into a meaningful price.</summary>
    private static void DecideSettlement(GameWorld world, Clan clan, InGameDate today,
        Dictionary<int, List<Settlement>> settsByOwner,
        Dictionary<int, List<Settlement>> settsByRegion)
    {
        int silver = clan.TotalCash(world.Core.Silver, world.Core.Gold);
        int adjustedSettBuffer = (int)(SettlementBuyMinSurplusSilver * (2.0 - clan.RiskTolerance));

        // BEFORE buying a new settlement, try to upgrade defense on any owned one that isn't
        // at max. Defense > expansion — protect what you have first. One upgrade per tick max.
        // Was: foreach world.Settlements.Values (O(S) per clan). Now: only this clan's owned
        // settlements (typically 0-3).
        if (settsByOwner.TryGetValue(clan.Id, out var ownedSetts))
        {
            foreach (var s in ownedSetts)
            {
                if (s.DefenseLevel >= Settlement.MaxDefenseLevel) continue;
                int upgradeCost = PlayerActions.SettlementDefenseUpgradeCost(s.Kind, s.DefenseLevel);
                if (silver < upgradeCost + adjustedSettBuffer) continue;
                var upRes = PlayerActions.UpgradeSettlementDefense(world, clan.Id, s.Id);
                if (upRes.Success) return;  // one upgrade per tick; come back next month
            }

            // Housing upgrade — astronomically expensive but real soft cap on world pop. NPC AI
            // only attempts when silver is at least 2× the upgrade cost (clan must remain
            // solvent after splurging). Same one-upgrade-per-tick guard.
            foreach (var s in ownedSetts)
            {
                if (s.HousingUpgradeLevel >= Settlement.MaxHousingUpgradeLevel) continue;
                int upgradeCost = PlayerActions.SettlementHousingUpgradeCost(s.Kind, s.HousingUpgradeLevel);
                if (upgradeCost < 0) continue;
                if (silver < upgradeCost * 2) continue;   // need 2× cost in reserves before splurging
                var upRes = PlayerActions.UpgradeSettlementHousing(world, clan.Id, s.Id);
                if (upRes.Success) return;
            }
        }

        // Hard freeze: nobody buys settlements before year 100 (gives market activity time
        // to accumulate so prices reflect reality, not random worldgen state).
        if (today.Year < PlayerActions.SettlementOwnershipUnlockYear) return;

        // Find an anchor member to establish home region.
        var members = world.CharactersOf(clan.Id);
        if (members.Count == 0) return;
        var anchor = members[0];
        if (!world.Tiles.TryGetValue(anchor.LocationTileId, out var anchorTile)) return;

        // Pick the cheapest unowned settlement in the anchor's region the clan can afford.
        // Cost now depends on the settlement's trailing-year market flow (not a flat tier),
        // so a busy village can outprice a dead city. Was: scan all settlements (O(S) per clan).
        // Now: scan only this region's ~5 settlements.
        if (!settsByRegion.TryGetValue(anchorTile.RegionId, out var regionSetts)) return;
        Settlement? target = null;
        long targetCost = 0;
        foreach (var s in regionSetts)
        {
            if (s.OwnerClanId is not null) continue;
            long cost = PlayerActions.SettlementBuyCost(s);
            if (silver < cost + adjustedSettBuffer) continue;
            if (target is null || cost < targetCost)
            {
                target = s;
                targetCost = cost;
            }
        }
        if (target is null) return;

        var buy = PlayerActions.BuySettlement(world, clan.Id, target.Id, today);
        if (!buy.Success) return;
        world.LogEvent($"{clan.SurName} family bought {target.Name} ({target.Kind}) for {targetCost} silver.");

        // Assign first idle adult as governor (similar pattern to manager assignment).
        foreach (var m in members)
        {
            if (m.Job.Kind != JobKind.Idle) continue;
            if (LifeStages.FromAge(m.Age) < LifeStage.Adult) continue;
            PlayerActions.AssignGovernor(world, clan.Id, target.Id, m.Id);
            world.LogEvent($"{m.FullName} appointed governor of {target.Name}.");
            break;
        }
    }

    /// <summary>Annual relocation: for each clan, move up to 5 idle adults from over-cap
    /// settlements (residents ≥ 90% of clan's housing share) to slack settlements (residents
    /// < 50% of share). Owned settlements get priority as destinations (50% reserved housing) —
    /// this includes OWNED settlements where the clan has zero current residents, which is the
    /// main mechanism for big clans to spread their population across their full estate
    /// instead of hogging housing in their ancestral home settlement.
    /// Skips player clan. Idle-adult-only — workers/managers/governors stay put.</summary>
    private static void DecideRelocations(GameWorld world)
    {
        // Step 1: build {clanId → {settlementId → residentCount}} for all in-settlement chars.
        var clanSettResidents = new Dictionary<int, Dictionary<int, int>>();
        foreach (var c in world.LivingCharacters)
        {
            if (c.AffiliationClanId is not int cid) continue;
            if (c.LocationSettlementId is not int sid) continue;
            if (!clanSettResidents.TryGetValue(cid, out var d))
                clanSettResidents[cid] = d = new Dictionary<int, int>();
            d[sid] = d.GetValueOrDefault(sid) + 1;
        }

        // Owned settlements by clan, precomputed ONCE so the per-clan loop below doesn't scan all
        // settlements (was O(clans × settlements)). Behavior-IDENTICAL: relocation moves characters,
        // never settlement ownership, so each clan's owned set is the same it would scan live.
        var ownedByClan = new Dictionary<int, List<Settlement>>();
        foreach (var s in world.Settlements.Values)
            if (s.OwnerClanId is int oc)
            {
                if (!ownedByClan.TryGetValue(oc, out var l)) ownedByClan[oc] = l = new List<Settlement>();
                l.Add(s);
            }

        foreach (var clan in world.Clans.Values)
        {
            if (clan.Id == world.PlayerClanId) continue;
            if (!clanSettResidents.TryGetValue(clan.Id, out var perSett)) continue;
            if (perSett.Count == 0) continue; // no presence anywhere — skip

            // Move cap scales with clan size — a 25k-member clan flat-capped at 5 moves/year
            // produces the classic "dynasty hogs housing in 3 settlements while owning 170 of
            // them" pattern we saw with Qian. Scale to 1% of members so big clans can actually
            // spread out within ~100 years, with sane min/max bounds.
            int memberCount = world.CharactersOf(clan.Id).Count;
            int maxMoves = Math.Clamp(memberCount / 100, 5, 200);

            // Step 2: compute (settId, residents, housingShare, loadRatio) for each settlement
            // where the clan has presence OR ownership. The ownership branch is the key fix —
            // before, a clan could only relocate AMONG its currently-inhabited settlements, so
            // owned-but-empty territories were never considered as destinations.
            var slackness = new List<(int settId, int residents, int share, double ratio, bool isOwned)>();
            foreach (var (sid, residents) in perSett)
            {
                if (!world.Settlements.TryGetValue(sid, out var sett)) continue;
                int share = ComputeHousingShare(world, sett, clan.Id, clanSettResidents);
                if (share <= 0) continue;
                double ratio = (double)residents / share;
                slackness.Add((sid, residents, share, ratio, sett.OwnerClanId == clan.Id));
            }
            // Pull in owned-but-empty settlements as fully-slack destinations. Each contributes
            // share = totalHousing/2 (the owner's reserved half). For a city (15k housing) the
            // clan can comfortably absorb ~7,500 of their own members. (Owned list precomputed above.)
            if (ownedByClan.TryGetValue(clan.Id, out var ownedSetts))
                foreach (var sett in ownedSetts)
                {
                    if (perSett.ContainsKey(sett.Id)) continue;   // already counted above
                    int share = sett.HousingCapacity / 2;
                    if (share <= 0) continue;
                    slackness.Add((sett.Id, 0, share, 0.0, true));
                }
            if (slackness.Count <= 1) continue;

            var overcrowded = slackness.Where(x => x.ratio > 0.9)
                .OrderByDescending(x => x.ratio).ToList();
            // Prefer owned settlements as destination (they have larger reserved shares).
            var slack = slackness.Where(x => x.ratio < 0.5)
                .OrderBy(x => x.isOwned ? 0 : 1).ThenBy(x => x.ratio).ToList();
            if (overcrowded.Count == 0 || slack.Count == 0) continue;

            int totalMoved = 0;
            foreach (var src in overcrowded)
            {
                if (totalMoved >= maxMoves) break;
                foreach (var dst in slack)
                {
                    if (totalMoved >= maxMoves) break;
                    if (dst.settId == src.settId) continue;
                    if (!world.Settlements.TryGetValue(dst.settId, out var dstSett)) continue;
                    // Snapshot the list so we can mutate locations without iterator invalidation.
                    foreach (var c in world.CharactersIn(src.settId).ToList())
                    {
                        if (totalMoved >= maxMoves) break;
                        if (c.AffiliationClanId != clan.Id) continue;
                        if (c.Job.Kind != JobKind.Idle) continue;
                        if (LifeStages.FromAge(c.Age) < LifeStage.Adult) continue;
                        int oldTile = c.LocationTileId;
                        int? oldSett = c.LocationSettlementId;
                        c.LocationTileId = dstSett.TileId;
                        c.LocationSettlementId = dstSett.Id;
                        world.UpdateLocation(c, oldSett, c.LocationSettlementId, oldTile, c.LocationTileId);
                        totalMoved++;
                        RelocationsTotal++;
                    }
                }
            }
        }
    }

    /// <summary>Same formula as the NpcEventSystem birth housing check — owner reserves 50%,
    /// non-owners split the other 50% by how many distinct non-owner clans have presence here.</summary>
    private static int ComputeHousingShare(GameWorld world, Settlement sett, int clanId,
        Dictionary<int, Dictionary<int, int>> clanSettResidents)
    {
        int totalHousing = sett.HousingCapacity;
        int ownerHalf = totalHousing / 2;
        int sharedHalf = totalHousing - ownerHalf;
        if (sett.OwnerClanId == clanId) return ownerHalf;
        int nonOwnerClanCount = 0;
        foreach (var (cid, sub) in clanSettResidents)
        {
            if (cid == sett.OwnerClanId) continue;
            if (sub.ContainsKey(sett.Id)) nonOwnerClanCount++;
        }
        return sharedHalf / Math.Max(1, nonOwnerClanCount);
    }

    private static Tile? FindClaimableTile(GameWorld world, Clan clan, Character anchor, BusinessKind kind)
    {
        if (!world.Tiles.TryGetValue(anchor.LocationTileId, out var anchorTile)) return null;
        if (!world.Regions.TryGetValue(anchorTile.RegionId, out var region)) return null;

        foreach (var tid in region.TileIds)
        {
            if (!world.Tiles.TryGetValue(tid, out var t)) continue;
            if (t.OwnerClanId is not null) continue;
            if (t.SettlementIds.Count > 0) continue;
            if (!BusinessKinds.ValidateTile(kind, t).ok) continue;
            return t;
        }
        return null;
    }

    private static int MonthIndex(InGameDate d) => d.Year * InGameDate.MonthsPerYear + (d.Month - 1);
}
