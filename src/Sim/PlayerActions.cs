using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Economy;
using EconomySim.World;

namespace EconomySim.Sim;

public readonly record struct ActionResult(bool Success, string Message)
{
    public static ActionResult Ok(string msg) => new(true, msg);
    public static ActionResult Fail(string msg) => new(false, msg);
}

/// <summary>
/// Player-initiated, immediate actions on the world. Each method validates pre-conditions and
/// either commits the change or returns a failure message with no partial effect.
/// </summary>
public static class PlayerActions
{
    /// <summary>DIAGNOSTIC: per-item sell-listing outcome counters, in UNITS (not attempts).
    /// Bucketed by item def id. Use SellListingStats to compare apples-to-apples with the
    /// buyer-side AnnualXxxTraded counters — both measure unit quantities.</summary>
    public static readonly Dictionary<int, Dictionary<string, long>> SellListingStats = new();
    // Sell resolution now runs parallel-by-clan (NpcFamilyAiSystem phase 1). Rather than lock the
    // shared diagnostic dict on every stat bump, each clan-thread accumulates into its OWN local
    // dict (BumpStatInto, lock-free) and the totals are folded into SellListingStats during the
    // sequential phase-2 merge (MergeSellStats). _statLock only guards the single-call path
    // (SellToMarket / player UI), which is rare.
    private static readonly object _statLock = new();

    /// <summary>Lock-free stat bump into a thread-LOCAL dict (one per clan in the parallel
    /// resolve pass). Folded into SellListingStats later via MergeSellStats.</summary>
    private static void BumpStatInto(Dictionary<int, Dictionary<string, long>> local, int itemId, string reason, int units)
    {
        if (!local.TryGetValue(itemId, out var d))
            local[itemId] = d = new Dictionary<string, long>();
        d[reason] = d.GetValueOrDefault(reason) + units;
    }

    /// <summary>Merge a thread-local stat dict into the shared SellListingStats. Called from the
    /// sequential phase-2 merge (uncontended), and from the single-call path under _statLock.</summary>
    public static void MergeSellStats(Dictionary<int, Dictionary<string, long>> local)
    {
        if (local.Count == 0) return;
        lock (_statLock)
        {
            foreach (var (itemId, byReason) in local)
            {
                if (!SellListingStats.TryGetValue(itemId, out var d))
                    SellListingStats[itemId] = d = new Dictionary<string, long>();
                foreach (var (reason, units) in byReason)
                    d[reason] = d.GetValueOrDefault(reason) + units;
            }
        }
    }

    /// <summary>True if the clan owns a Storefront/TradingPost in this settlement (its OWN sell
    /// path — no cross-clan state). False ⇒ it must consign through another clan's stall. Single
    /// source of truth for the own-stall-vs-consign split — used by PostSellListing AND by the
    /// parallel sell-apply partition so the two never disagree about which path a sell takes.</summary>
    public static bool ClanOwnsStallAt(GameWorld world, int clanId, int settlementId)
    {
        foreach (var b in world.BusinessesAtSettlement(settlementId))
            if (b.OwnerClanId == clanId && (b.Kind == BusinessKind.Storefront || b.Kind == BusinessKind.TradingPost))
                return true;
        return false;
    }

    /// <summary>Per-clan monthly consignment cap (weight units). Beyond this, clans must list
    /// through their own Storefront + Caravan. Sized so small-time sellers can move surplus but
    /// large producers are forced to invest in real infrastructure.</summary>
    public const int MonthlyConsignmentCapWeight = 50;

    /// <summary>Percentage fee taken on consigned listings (paid to host Storefront's owner clan
    /// at listing time, regardless of whether the goods eventually sell).</summary>
    public const int ConsignmentFeePct = 5;

    // ── Market access (MARKET_RESTRUCTURE: kill the "no host stall" + flat-50 consign bottleneck) ──
    /// <summary>DIRECT (non-consignment) sell: a clan WITH its own caravan can list at ANY settlement
    /// market without needing a host storefront, paying this % of listing value to the SETTLEMENT OWNER
    /// (on top of the 7% market tax at sale). The premium for uncapped, stall-free bulk selling — and a
    /// silver sink that makes owning settlements lucrative.</summary>
    public const int DirectSellTaxPct = 8;
    /// <summary>CONSIGN dynamic cap: a consign listing's VALUE must stay under this % of the settlement's
    /// recent market throughput (LastYearMarketSilverFlow) — "don't flood a market you don't own."
    /// Replaces the old flat 50-unit cap.</summary>
    public const int ConsignMarketSharePct = 5;
    /// <summary>Floor on the "market size" used for the consign cap, so tiny/new markets still allow a
    /// trickle of consignment (caravan-direct sellers bootstrap a market; consigners scale up behind).</summary>
    public const long ConsignMarketFloorSilver = 20_000;

    /// <summary>Hauler-hire fee = flat StandardFee + Pct% of the shipment's market value.
    /// Scales naturally — bulk cheap goods (cloth/food) pay close to the standard fee, premium
    /// goods (spirit herbs, pills) pay much more. Silver is REAL revenue for caravan-owning
    /// clans (and a real cost for sellers that lack their own caravan capacity).</summary>
    public const int CaravanHireStandardFee = 5;
    public const int CaravanHireFeePct = 5;

    private static int FindClanHomeRegion(GameWorld world, Clan clan)
    {
        foreach (var m in world.CharactersOf(clan.Id))
        {
            if (world.Tiles.TryGetValue(m.LocationTileId, out var t)) return t.RegionId;
        }
        return -1;
    }

    /// <summary>Resolve a clan's "home region" for trade-flow attribution: prefer HomeRegionId
    /// if set, otherwise fall back to the first living member's tile region. Returns -1 only
    /// if the clan has no living members anchored anywhere.</summary>
    private static int ResolveClanRegion(GameWorld world, Clan clan)
    {
        if (clan.HomeRegionId >= 0) return clan.HomeRegionId;
        return FindClanHomeRegion(world, clan);
    }

    /// <summary>Percentage tax taken off every market sale (eBay-style seller commission). Goes
    /// to the SETTLEMENT OWNER's clan. This is what makes owning a busy city actually pay — flat
    /// tenant tax + rent share alone produced ~6k silver/yr on a fully developed City, a
    /// 1,500-year ROI on the buy cost. The market tax scales with actual transaction volume.</summary>
    public const int MarketTaxPercent = 7;

    /// <summary>Year before which settlements cannot be purchased. Gives worldgen time to bake
    /// real market activity into each settlement's LastYearMarketSilverFlow, so when the buy
    /// window opens at year 100 every settlement has a meaningful price tag instead of being
    /// near-free to claim.</summary>
    public const int SettlementOwnershipUnlockYear = 100;

    // ---------- Listing-based market ----------
    //
    // Markets are now order books of sell listings. Sellers post listings (items go into escrow);
    // buyers walk the listings sorted cheapest-first and fill their requested quantity across one
    // or more listings. Silver flows directly seller<->buyer. There's no central market pool.

    /// <summary>Buy up to `qty` units of an item from the cheapest available listings at this
    /// settlement. Fills across multiple listings if needed. Stops if maxPricePerUnit is exceeded.</summary>
    public static ActionResult BuyFromMarket(GameWorld world, int clanId, int settlementId, int itemDefId, int qty,
        int maxPricePerUnit = int.MaxValue)
    {
        if (qty <= 0) return ActionResult.Fail("Quantity must be positive.");
        if (!world.Clans.TryGetValue(clanId, out var clan)) return ActionResult.Fail("Clan not found.");
        if (!world.Settlements.TryGetValue(settlementId, out var settlement)) return ActionResult.Fail("Settlement not found.");
        if (!world.ItemDefs.TryGetValue(itemDefId, out var item)) return ActionResult.Fail("Item not found.");

        // Pick listings cheapest-first, skipping self-owned ones (you can't buy from yourself).
        // Uses the per-item bucket so we only scan listings of this item, not every listing in
        // the settlement (was the hot path that scaled with total market size).
        int requestedQty = qty;
        var bucket = settlement.Market.ListingsFor(itemDefId);
        var candidates = bucket
            .Where(l => l.Qty > 0 && l.SellerClanId != clanId && l.AskPrice <= maxPricePerUnit)
            .OrderBy(l => l.AskPrice)
            .ToList();
        if (candidates.Count == 0)
        {
            // Real shortage (no other-clan stock at all) vs merely priced-out: only the former is
            // unmet DEMAND worth signalling — record it so pricing + the trade brain see the gap.
            if (!bucket.Any(l => l.Qty > 0 && l.SellerClanId != clanId))
                world.RecordUnmetDemand(settlement, itemDefId, requestedQty);
            return ActionResult.Fail($"No listings of {item.Name} at {settlement.Name} within price limit.");
        }

        int totalAvailable = candidates.Sum(l => l.Qty);
        // PARTIAL FILL (mirrors PostSellListing's sell-side fix): if the market doesn't hold the
        // full requested quantity, buy what IS available instead of failing the whole order. This
        // atomic fail was exactly why food never traded — buyers want a mortal-scale target
        // (millions of units) while the market holds thousands, so every food purchase failed to 0.
        if (totalAvailable < qty)
        {
            world.RecordUnmetDemand(settlement, itemDefId, qty - totalAvailable);   // supply shortfall
            qty = totalAvailable;
        }

        // Compute total cost first to verify silver.
        int needed = qty;
        int totalCost = 0;
        foreach (var l in candidates)
        {
            if (needed <= 0) break;
            int take = Math.Min(l.Qty, needed);
            totalCost += take * l.AskPrice;
            needed -= take;
        }
        if (!TryDebitSilver(world, clan, totalCost, out string err))
            return ActionResult.Fail(err);

        // Track cumulative silver flow through this settlement's market — used for rankings.
        // Per-item breakdown too: reports can show food-trade-volume vs herb-trade-volume etc.
        settlement.CumulativeMarketSilverFlow += totalCost;
        settlement.CumulativeMarketSilverByItem.TryGetValue(itemDefId, out long prev);
        settlement.CumulativeMarketSilverByItem[itemDefId] = prev + totalCost;
        // Track UNITS traded (qty) too — the user-meaningful "how active is this market for food
        // / herbs / cloth" stat. Listings snapshot under-counts active markets where stock turns
        // over fast (cultivators eat herbs immediately, etc.). This counter captures real volume.
        settlement.CumulativeMarketQtyByItem.TryGetValue(itemDefId, out long prevQty);
        settlement.CumulativeMarketQtyByItem[itemDefId] = prevQty + qty;

        // Settle each fill: silver from buyer to seller, item from listing escrow to buyer inv.
        // Market tax (7%) is taken OFF THE TOP of each payment and routed to the settlement
        // owner's clan — eBay-style seller commission. Untaxed if the settlement has no owner
        // (pre-year-100 worldgen state, or owner dissolved) — full payment passes to seller.
        // Skip the silver move if seller == settlement owner (silver to self).
        needed = qty;
        var buyerInv = clan.GetOrCreateInventoryAt(settlement.TileId);
        int lastPrice = 0;
        Clan? settlementOwner = null;
        if (settlement.OwnerClanId is int soid)
            world.Clans.TryGetValue(soid, out settlementOwner);
        foreach (var l in candidates)
        {
            if (needed <= 0) break;
            int take = Math.Min(l.Qty, needed);
            int payment = take * l.AskPrice;
            l.Qty -= take;
            buyerInv.Add(itemDefId, take);

            // Market tax — 7% of payment to settlement owner (if any). Floor at 1 silver when
            // payment > 0 so the smallest sale still produces a token tax record. The owner is
            // NOT taxed on its OWN sales in its own market — that was a self-tax wash that just
            // inflated both the paid and received counters. Tax applies only to OTHER clans
            // selling through the owner's market (the real "goods flowing through" income).
            int tax = 0;
            if (settlementOwner is not null && !settlementOwner.DissolvedDay.HasValue && payment > 0
                && l.SellerClanId != settlementOwner.Id)
                tax = Math.Max(1, payment * MarketTaxPercent / 100);
            int sellerNet = payment - tax;

            // Pay seller (post-tax) — into their inventory at the settlement's tile.
            // Tag both sides as "foreign trade" if their home region != this settlement's region.
            // Drives the 10% annual foreign-trade tax (collected in NpcEventSystem aging pass).
            int settlementRegion = world.Tiles.TryGetValue(settlement.TileId, out var stile) ? stile.RegionId : -1;
            if (world.Clans.TryGetValue(l.SellerClanId, out var seller))
            {
                if (sellerNet > 0)
                    seller.GetOrCreateInventoryAt(settlement.TileId).Add(world.Core.Silver, sellerNet);
                seller.CumulativeSilverEarnedSelling += sellerNet;
                seller.CumulativeSilverEarnedByItem.TryGetValue(itemDefId, out long sPrev);
                seller.CumulativeSilverEarnedByItem[itemDefId] = sPrev + sellerNet;
                if (tax > 0) seller.CumulativeSilverPaidAsMarketTax += tax;
                if (settlementRegion >= 0 && seller.HomeRegionId >= 0 && seller.HomeRegionId != settlementRegion)
                    seller.AnnualForeignTradeVolume += payment;
                // Cross-region trade tracking — "where producers send goods to consumers." Tracks
                // (sellerHomeRegion → buyerHomeRegion) for `take` units. This catches TP-driven
                // buyer-side cross-region trade that the listing-location view would miss
                // (Wu posts food locally; Jade River buyer with TP pulls it → still a Wu→JR flow).
                int sellerRegion = ResolveClanRegion(world, seller);
                int buyerRegion = ResolveClanRegion(world, clan);
                if (sellerRegion >= 0 && buyerRegion >= 0)
                    EconomySim.Test.ChartReport.OnTradeBuyHook?.Invoke(item.Name, sellerRegion, buyerRegion, take);
            }

            // Credit settlement owner the tax (only fires for cross-clan sellers now — an owner
            // selling in its own market has tax == 0 and keeps the full payment via sellerNet).
            if (tax > 0 && settlementOwner is not null)
            {
                settlementOwner.GetOrCreateInventoryAt(settlement.TileId).Add(world.Core.Silver, tax);
                settlementOwner.CumulativeSilverFromMarketTax += tax;
            }

            clan.CumulativeSilverSpentBuying += payment;
            clan.CumulativeSilverSpentByItem.TryGetValue(itemDefId, out long bPrev);
            clan.CumulativeSilverSpentByItem[itemDefId] = bPrev + payment;
            if (settlementRegion >= 0 && clan.HomeRegionId >= 0 && clan.HomeRegionId != settlementRegion)
                clan.AnnualForeignTradeVolume += payment;
            needed -= take;
            lastPrice = l.AskPrice;
        }

        // Remove emptied listings (only from THIS item's bucket — no scan of unrelated items),
        // update stock, and BUMP DEMAND by the quantity bought. This is the demand signal that
        // drives MarketPriceSystem to raise prices when an item is being heavily bought.
        // CurrentPrice is owned by MarketPriceSystem now (it smooths toward BasePrice ×
        // clamp(demand/stock)) — don't overwrite it from here.
        settlement.Market.RemoveEmpty(itemDefId);
        var q = settlement.Market.GetOrInit(itemDefId, item.BasePrice);
        q.LocalStock = settlement.Market.AvailableQty(itemDefId);
        // Demand spikes 3× the qty bought to give buying real pricing power against the
        // larger stock pool. Capped so a single huge transaction can't permanently distort.
        q.LocalDemand = Math.Min(500, q.LocalDemand + qty * 3);

        return ActionResult.Ok($"Bought {qty} {item.Name} for {totalCost} silver.");
    }

    // ── Parallel buy pipeline ────────────────────────────────────────────────────────────────────
    // buyApply used to be a serial foreach over every buy order, each scanning a settlement's listings
    // cheapest-first — the dominant DecideTrade cost. Split into:
    //   Phase A (ResolveBuy, PARALLEL by settlement): match a buy against THIS settlement's listings
    //     (disjoint markets → lockless) and decrement stock. Buys are processed highest-bid-first within
    //     the settlement (an auction — the top bidder gets the cheapest scarce stock). Records a BuyFill;
    //     touches NO clan inventory/silver/counters.
    //   Phase B (ApplyBuyFill, SEQUENTIAL): replay the accounting (debit buyer, pay sellers + market tax,
    //     bump counters/hooks/demand). Sequential → no cross-clan write races AND fully deterministic.
    // Refund restores held stock if the buyer turns out broke (all-or-nothing by silver, as before).

    /// <summary>A resolved buy awaiting sequential accounting. <see cref="Matches"/> are the listings
    /// (already decremented) this buy pulled from.</summary>
    public sealed class BuyFill
    {
        public int BuyerClanId, SettlementId, ItemDefId, QtyBought, TotalCost, RequestedQty, UnmetToRecord;
        public readonly List<(Listing listing, int take, int askPrice, int sellerId)> Matches = new();
    }

    /// <summary>Phase A — match a buy against ONE settlement's listings cheapest-first, decrementing
    /// stock. Settlement-disjoint, so safe to run in parallel across settlements. Returns null if it
    /// neither bought anything nor needs to record unmet demand.</summary>
    public static BuyFill? ResolveBuy(GameWorld world, int clanId, Settlement settlement, int itemDefId,
        int qty, int maxPricePerUnit)
    {
        if (qty <= 0 || !world.ItemDefs.ContainsKey(itemDefId)) return null;
        var fill = new BuyFill { BuyerClanId = clanId, SettlementId = settlement.Id, ItemDefId = itemDefId, RequestedQty = qty };
        var bucket = settlement.Market.ListingsFor(itemDefId);
        var candidates = bucket
            .Where(l => l.Qty > 0 && l.SellerClanId != clanId && l.AskPrice <= maxPricePerUnit)
            .OrderBy(l => l.AskPrice).ToList();
        if (candidates.Count == 0)
        {
            // Genuine shortage (no other-clan stock at all) is unmet demand; merely priced-out is not.
            if (!bucket.Any(l => l.Qty > 0 && l.SellerClanId != clanId)) fill.UnmetToRecord = qty;
            return fill.UnmetToRecord > 0 ? fill : null;
        }
        int totalAvailable = candidates.Sum(l => l.Qty);
        if (totalAvailable < qty) { fill.UnmetToRecord += qty - totalAvailable; qty = totalAvailable; }
        int needed = qty;
        foreach (var l in candidates)
        {
            if (needed <= 0) break;
            int take = Math.Min(l.Qty, needed);
            l.Qty -= take;
            fill.Matches.Add((l, take, l.AskPrice, l.SellerClanId));
            fill.TotalCost += take * l.AskPrice;
            fill.QtyBought += take;
            needed -= take;
        }
        return (fill.QtyBought > 0 || fill.UnmetToRecord > 0) ? fill : null;
    }

    private static void RefundBuyFill(BuyFill fill)
    {
        foreach (var m in fill.Matches) m.listing.Qty += m.take;
    }

    /// <summary>Phase B — apply a resolved buy's accounting (debit buyer, pay sellers + market tax,
    /// counters, hooks, demand). Sequential. Refunds the held stock if the buyer can't afford it
    /// (all-or-nothing by silver — same semantics as the old BuyFromMarket).</summary>
    public static void ApplyBuyFill(GameWorld world, BuyFill fill)
    {
        if (!world.Clans.TryGetValue(fill.BuyerClanId, out var clan)
            || !world.Settlements.TryGetValue(fill.SettlementId, out var settlement)
            || !world.ItemDefs.TryGetValue(fill.ItemDefId, out var item))
        { RefundBuyFill(fill); return; }

        if (fill.UnmetToRecord > 0) world.RecordUnmetDemand(settlement, fill.ItemDefId, fill.UnmetToRecord);
        if (fill.QtyBought <= 0 || fill.Matches.Count == 0) return;

        if (!TryDebitSilver(world, clan, fill.TotalCost, out _)) { RefundBuyFill(fill); return; }

        int itemDefId = fill.ItemDefId;
        settlement.CumulativeMarketSilverFlow += fill.TotalCost;
        settlement.CumulativeMarketSilverByItem.TryGetValue(itemDefId, out long prev);
        settlement.CumulativeMarketSilverByItem[itemDefId] = prev + fill.TotalCost;
        settlement.CumulativeMarketQtyByItem.TryGetValue(itemDefId, out long prevQty);
        settlement.CumulativeMarketQtyByItem[itemDefId] = prevQty + fill.QtyBought;

        var buyerInv = clan.GetOrCreateInventoryAt(settlement.TileId);
        Clan? settlementOwner = null;
        if (settlement.OwnerClanId is int soid) world.Clans.TryGetValue(soid, out settlementOwner);
        int settlementRegion = world.Tiles.TryGetValue(settlement.TileId, out var stile) ? stile.RegionId : -1;
        int buyerRegion = ResolveClanRegion(world, clan);

        foreach (var (l, take, askPrice, sellerId) in fill.Matches)
        {
            int payment = take * askPrice;
            buyerInv.Add(itemDefId, take);

            int tax = 0;
            if (settlementOwner is not null && !settlementOwner.DissolvedDay.HasValue && payment > 0
                && sellerId != settlementOwner.Id)
                tax = Math.Max(1, payment * MarketTaxPercent / 100);
            int sellerNet = payment - tax;

            if (world.Clans.TryGetValue(sellerId, out var seller))
            {
                if (sellerNet > 0) seller.GetOrCreateInventoryAt(settlement.TileId).Add(world.Core.Silver, sellerNet);
                seller.CumulativeSilverEarnedSelling += sellerNet;
                seller.CumulativeSilverEarnedByItem.TryGetValue(itemDefId, out long sPrev);
                seller.CumulativeSilverEarnedByItem[itemDefId] = sPrev + sellerNet;
                if (tax > 0) seller.CumulativeSilverPaidAsMarketTax += tax;
                if (settlementRegion >= 0 && seller.HomeRegionId >= 0 && seller.HomeRegionId != settlementRegion)
                    seller.AnnualForeignTradeVolume += payment;
                int sellerRegion = ResolveClanRegion(world, seller);
                if (sellerRegion >= 0 && buyerRegion >= 0)
                    EconomySim.Test.ChartReport.OnTradeBuyHook?.Invoke(item.Name, sellerRegion, buyerRegion, take);
            }

            if (tax > 0 && settlementOwner is not null)
            {
                settlementOwner.GetOrCreateInventoryAt(settlement.TileId).Add(world.Core.Silver, tax);
                settlementOwner.CumulativeSilverFromMarketTax += tax;
            }

            clan.CumulativeSilverSpentBuying += payment;
            clan.CumulativeSilverSpentByItem.TryGetValue(itemDefId, out long bPrev);
            clan.CumulativeSilverSpentByItem[itemDefId] = bPrev + payment;
            if (settlementRegion >= 0 && clan.HomeRegionId >= 0 && clan.HomeRegionId != settlementRegion)
                clan.AnnualForeignTradeVolume += payment;
        }

        settlement.Market.RemoveEmpty(itemDefId);
        var q = settlement.Market.GetOrInit(itemDefId, item.BasePrice);
        q.LocalStock = settlement.Market.AvailableQty(itemDefId);
        q.LocalDemand = Math.Min(500, q.LocalDemand + fill.QtyBought * 3);
    }

    /// <summary>Convenience helper: posts a sell listing at the cheapest existing ask (-1 silver
    /// to undercut) or at the base price if the market is empty. Items come from the player's
    /// inventory on the settlement's tile.</summary>
    public static ActionResult SellToMarket(GameWorld world, int clanId, int settlementId, int itemDefId, int qty)
    {
        if (!world.Settlements.TryGetValue(settlementId, out var s)) return ActionResult.Fail("Settlement not found.");
        if (!world.ItemDefs.TryGetValue(itemDefId, out var def)) return ActionResult.Fail("Item not found.");
        int ask = s.Market.BestAsk(itemDefId) is int best ? Math.Max(1, best - 1) : Math.Max(1, def.BasePrice);
        return PostSellListing(world, clanId, settlementId, itemDefId, qty, ask);
    }

    /// <summary>A consignment fee owed to a host stall's owner clan. Crediting another clan is a
    /// CROSS-CLAN write, so the parallel sell-resolve pass (NpcFamilyAiSystem phase 1) merely
    /// RECORDS the credit; the sequential phase-2 merge APPLIES it via ApplyConsignCredit. This is
    /// what keeps phase 1 free of cross-clan mutation and therefore safe to run parallel-by-clan.</summary>
    public readonly record struct ConsignCredit(int HostClanId, int HostTileId, int Fee);

    public enum SellFail { None, NoHostStall, ConsignCap, ConsignFeeUnaffordable, CaravanBudget, InventoryShort }

    /// <summary>The portion of an OWN-stall sell that the clan's OWN caravan capacity couldn't carry.
    /// Phase 1.5 (HaulShortfall) tries to move it by HIRING spare caravan capacity from other clans
    /// (RegionalHaulers / CrossRegionHaulers), paying a per-shipment fee. Cross-clan (debits a hauler's
    /// capacity, credits its silver), so it runs SEQUENTIALLY after the parallel resolve pass — never
    /// inside phase 1. Goods aren't drawn from inventory until phase 1.5 actually finds capacity.</summary>
    public readonly record struct ShipShortfall(int ClanId, int SettlementId, int ItemDefId, int Qty, int AskPrice);

    /// <summary>Outcome of resolving one sell intent (phase 1). <see cref="Listing"/> is the
    /// ready-to-insert listing, null on failure. <see cref="Credit"/> may be set EVEN WHEN Listing
    /// is null — a consign can fail on inventory-short AFTER the fee was already charged, exactly as
    /// the original single-pass PostSellListing did (fee paid, listing not posted). <see cref="Shortfall"/>
    /// is the own-caravan overflow to offer to haulers in phase 1.5 (null if fully shipped / consign).</summary>
    public readonly record struct SellResolution(Listing? Listing, ConsignCredit? Credit, ShipShortfall? Shortfall, SellFail Fail);

    /// <summary>Posts a sell listing — the SINGLE-CALL path (player UI / SellToMarket). Internally
    /// it runs the same three steps the parallel NPC pipeline runs across many clans: resolve →
    /// apply any consign credit → insert + refresh stock. The NPC trade pipeline instead calls
    /// ResolveSellListing directly under Parallel.ForEach (phase 1, parallel-by-clan), defers the
    /// consign credits to a sequential merge (phase 2), and inserts listings parallel-by-settlement
    /// (phase 3) — see NpcFamilyAiSystem. Items come out of any of the seller's tile inventories;
    /// they go into the listing's escrow until bought or cancelled.</summary>
    public static ActionResult PostSellListing(GameWorld world, int clanId, int settlementId, int itemDefId, int qty, int askPrice)
    {
        if (qty <= 0) return ActionResult.Fail("Quantity must be positive.");
        if (askPrice <= 0) return ActionResult.Fail("Ask price must be positive.");
        if (!world.Settlements.TryGetValue(settlementId, out var s)) return ActionResult.Fail("Settlement not found.");
        if (!world.ItemDefs.TryGetValue(itemDefId, out var def)) return ActionResult.Fail("Item not found.");

        var localStats = new Dictionary<int, Dictionary<string, long>>();
        var res = ResolveSellListing(world, clanId, settlementId, itemDefId, qty, askPrice, localStats);
        if (res.Credit is ConsignCredit cc) ApplyConsignCredit(world, cc);
        if (res.Listing is Listing listing)
        {
            InsertResolvedListing(s, listing);
            RefreshStock(world, s, itemDefId);
        }
        // Own-caravan overflow → try hiring haulers for it too (same as the NPC pipeline's phase 1.5).
        if (res.Shortfall is ShipShortfall sf)
        {
            var hauled = HaulShortfall(world, sf, new Dictionary<int, int>(), localStats);
            if (hauled is not null)
            {
                InsertResolvedListing(s, hauled);
                RefreshStock(world, s, itemDefId);
            }
        }
        MergeSellStats(localStats);

        return res.Fail switch
        {
            SellFail.NoHostStall => ActionResult.Fail($"No Storefront in {s.Name} to consign through."),
            SellFail.ConsignCap => ActionResult.Fail("Consignment cap used up this month — build your own Storefront for unlimited listing."),
            SellFail.ConsignFeeUnaffordable => ActionResult.Fail("Not enough silver to pay the consignment fee."),
            SellFail.CaravanBudget => ActionResult.Fail("Caravan capacity for this item is used up this month."),
            SellFail.InventoryShort => ActionResult.Fail($"You don't have enough {def.Name} across all your tiles."),
            _ => ActionResult.Ok($"Listed {res.Listing!.Qty} {def.Name} at {askPrice}s each in {s.Name}."),
        };
    }

    /// <summary>PHASE-1 PRIMITIVE — resolve one sell intent WITHOUT touching the settlement market
    /// or any other clan's state, so it is safe to call concurrently for DIFFERENT seller clans
    /// (each clan processed on one thread). It mutates ONLY the seller clan (inventory debit,
    /// caravan/consign weight counters, own silver + consign-paid counter) and writes diagnostics
    /// into the caller-owned <paramref name="localStats"/> (lock-free). The one cross-clan effect —
    /// crediting a host stall's owner for a consignment fee — is RETURNED as a ConsignCredit for
    /// the caller to apply sequentially, never written here. Mirrors the original PostSellListing
    /// logic line-for-line; only the market insert and host credit are lifted out.</summary>
    public static SellResolution ResolveSellListing(GameWorld world, int clanId, int settlementId,
        int itemDefId, int qty, int askPrice, Dictionary<int, Dictionary<string, long>> localStats)
    {
        if (qty <= 0 || askPrice <= 0) return new SellResolution(null, null, null, SellFail.None);
        if (!world.Clans.TryGetValue(clanId, out var clan)) return new SellResolution(null, null, null, SellFail.None);
        if (!world.ItemDefs.TryGetValue(itemDefId, out var def)) return new SellResolution(null, null, null, SellFail.None);

        // THREE sell paths (MARKET_RESTRUCTURE — kill the "no host stall" + flat-50 consign bottleneck):
        //   A. OWN STALL here              → list, own-caravan gated, no extra fee.
        //   B. DIRECT (no stall, a caravan) → list at this foreign market WITHOUT a host storefront,
        //                                     own-caravan gated, + DirectSellTaxPct% of value → settlement owner.
        //   C. CONSIGN (no stall, no caravan) → through another clan's storefront, 5% fee, listing value
        //                                     capped at ConsignMarketSharePct% of the settlement's throughput.
        int weight = ItemWeights.Of(world, itemDefId);
        int weightNeeded = qty * weight;
        ConsignCredit? credit = null;
        ShipShortfall? shortfall = null;   // own/hired-caravan overflow handed to haulers in phase 1.5
        string okStat;

        // Ship what the clan's OWN caravan can carry (≤60% of remaining monthly capacity for this item);
        // the OVERFLOW becomes a ShipShortfall that phase 1.5 tries to move by HIRING others' caravans.
        int ShipViaCaravan()
        {
            if (weightNeeded <= 0) return qty;
            int capacity = BusinessSystem.ClanMonthlyCaravanCapacity(world, clan);
            int remaining = Math.Max(0, capacity - clan.MonthlyTransportUsedWeight);
            int shipBudget = (int)(remaining * 0.60);
            int ownQty = shipBudget >= weight ? Math.Min(qty, shipBudget / weight) : 0;
            if (ownQty < qty) shortfall = new ShipShortfall(clanId, settlementId, itemDefId, qty - ownQty, askPrice);
            clan.MonthlyTransportUsedWeight += ownQty * weight;
            return ownQty;
        }

        bool ownsStall = ClanOwnsStallAt(world, clanId, settlementId);
        if (ownsStall)
        {
            okStat = "ok_own_stall";
            qty = ShipViaCaravan();
            weightNeeded = qty * weight;
            if (qty == 0) return new SellResolution(null, credit, shortfall, SellFail.None);
        }
        else
        {
            int capacity = BusinessSystem.ClanMonthlyCaravanCapacity(world, clan);
            bool hasCaravan = Math.Max(0, capacity - clan.MonthlyTransportUsedWeight) >= weight;
            if (hasCaravan)
            {
                // B. DIRECT — caravan-gated; + DirectSellTaxPct% to the settlement owner (no host stall).
                okStat = "ok_direct";
                qty = ShipViaCaravan();
                weightNeeded = qty * weight;
                if (qty == 0) return new SellResolution(null, credit, shortfall, SellFail.None);
                if (world.Settlements.TryGetValue(settlementId, out var sDir) && sDir.OwnerClanId is int oid
                    && oid != clanId && world.Clans.TryGetValue(oid, out var owner) && !owner.DissolvedDay.HasValue)
                {
                    int accessTax = Math.Max(1, qty * askPrice * DirectSellTaxPct / 100);
                    if (TryDebitSilver(world, clan, accessTax, out _))   // if broke, skip the TAX, not the sale
                    {
                        clan.CumulativeSilverPaidAsMarketTax += accessTax;
                        credit = new ConsignCredit(oid, sDir.TileId, accessTax);   // → owner, via deferred credit
                    }
                }
            }
            else
            {
                // C. CONSIGN through a host stall; listing value capped at a share of market throughput.
                okStat = "ok_consigned";
                Business? hostStall = null;
                foreach (var b in world.BusinessesAtSettlement(settlementId))
                    if ((b.Kind == BusinessKind.Storefront || b.Kind == BusinessKind.TradingPost) && b.Active) { hostStall = b; break; }
                if (hostStall is null)
                {
                    BumpStatInto(localStats, itemDefId, "fail_no_host_stall", qty);
                    return new SellResolution(null, null, null, SellFail.NoHostStall);
                }
                if (world.Settlements.TryGetValue(settlementId, out var sCon))
                {
                    long marketSize = Math.Max(ConsignMarketFloorSilver, sCon.LastYearMarketSilverFlow);
                    long valueCap = marketSize * ConsignMarketSharePct / 100;
                    int qtyCap = (int)Math.Max(1, valueCap / Math.Max(1, askPrice));
                    if (qty > qtyCap) { qty = qtyCap; weightNeeded = qty * weight; }
                }
                int totalValue = qty * askPrice;
                int consignFee = Math.Max(1, totalValue * ConsignmentFeePct / 100);
                if (!TryDebitSilver(world, clan, consignFee, out _))
                {
                    BumpStatInto(localStats, itemDefId, "fail_consign_fee_unaffordable", qty);
                    return new SellResolution(null, null, null, SellFail.ConsignFeeUnaffordable);
                }
                clan.CumulativeSilverPaidAsConsignFee += consignFee;
                credit = new ConsignCredit(hostStall.OwnerClanId, hostStall.LocationTileId, consignFee);
            }
        }

        // Find inventories to draw from. Greedy: take from any tile with stock until we have qty.
        int need = qty;
        var drawFrom = new List<(Inventory inv, int take)>();
        foreach (var inv in clan.InventoriesByTile.Values)
        {
            if (need <= 0) break;
            int have = inv.Of(itemDefId);
            int take = Math.Min(have, need);
            if (take > 0) { drawFrom.Add((inv, take)); need -= take; }
        }
        if (need > 0)
        {
            BumpStatInto(localStats, itemDefId, "fail_inventory_short", qty - need);
            // Inventory-short on the CONSIGN path returns the already-charged fee credit so the host
            // is still paid — byte-for-byte the original behavior (fee charged, listing not posted).
            // Shortfall is dropped here: if the clan can't even back its own-caravan portion, the
            // overflow isn't backed by goods either, so there's nothing for a hauler to carry.
            return new SellResolution(null, credit, null, SellFail.InventoryShort);
        }

        foreach (var (inv, take) in drawFrom) inv.TryRemove(itemDefId, take);
        BumpStatInto(localStats, itemDefId, okStat, qty);

        var listing = new Listing(world.NewListingId())
        {
            SellerClanId = clanId,
            SettlementId = settlementId,
            ItemDefId = itemDefId,
            Qty = qty,
            AskPrice = askPrice,
        };
        return new SellResolution(listing, credit, shortfall, SellFail.None);
    }

    /// <summary>PHASE-2 PRIMITIVE — apply a recorded consignment fee credit to the host clan. This
    /// is the deferred cross-clan write; run it SEQUENTIALLY after the parallel resolve pass.</summary>
    public static void ApplyConsignCredit(GameWorld world, ConsignCredit c)
    {
        if (world.Clans.TryGetValue(c.HostClanId, out var hostClan))
        {
            hostClan.GetOrCreateInventoryAt(c.HostTileId).Add(world.Core.Silver, c.Fee);
            hostClan.CumulativeSilverFromConsignFee += c.Fee;
        }
    }

    /// <summary>PHASE-1.5 PRIMITIVE — try to move an own-caravan OVERFLOW (ShipShortfall) by HIRING
    /// spare caravan capacity from other clans, paying a per-shipment fee (flat + % of value) to each
    /// hauler. Cross-clan (debits hauler capacity via <paramref name="haulerSpare"/>, credits hauler
    /// silver, debits seller silver + goods), so it MUST run SEQUENTIALLY after the parallel resolve
    /// pass. Returns ONE consolidated listing for everything hauled (null if none moved). Eligible
    /// haulers for a destination in region R: RegionalHaulers[R] (serve that region) + CrossRegionHaulers
    /// (TradingPost owners, serve anywhere), minus the seller. haulerSpare is the running per-clan spare
    /// capacity (weight units), shared/decremented across all shortfalls this tick. v1 reach/fee model.</summary>
    public static Listing? HaulShortfall(GameWorld world, ShipShortfall sf,
        Dictionary<int, int> haulerSpare, Dictionary<int, Dictionary<string, long>> localStats)
    {
        if (!world.Clans.TryGetValue(sf.ClanId, out var seller) || seller.DissolvedDay.HasValue) return null;
        if (!world.Settlements.TryGetValue(sf.SettlementId, out var s)) return null;
        int weight = Math.Max(1, ItemWeights.Of(world, sf.ItemDefId));

        // Cap by what the seller STILL holds (phase 1 already drew its own-shipped portion + any
        // earlier same-item listings). Nothing to haul if the goods aren't there.
        int held = 0;
        foreach (var inv in seller.InventoriesByTile.Values) held += inv.Of(sf.ItemDefId);
        int wantQty = Math.Min(sf.Qty, held);
        if (wantQty <= 0) return null;

        int destRegion = world.Tiles.TryGetValue(s.TileId, out var t) ? t.RegionId : -1;
        int remaining = wantQty;
        int hauled = 0;
        // Regional haulers first (local capacity for this region), then cross-region (trading posts).
        if (destRegion >= 0 && world.RegionalHaulers.TryGetValue(destRegion, out var regional))
            remaining = HireFrom(world, seller, sf, regional, weight, remaining, haulerSpare, ref hauled);
        if (remaining > 0)
            remaining = HireFrom(world, seller, sf, world.CrossRegionHaulers, weight, remaining, haulerSpare, ref hauled);

        if (hauled <= 0)
        {
            BumpStatInto(localStats, sf.ItemDefId, "fail_no_hauler_capacity", sf.Qty);
            return null;
        }

        // Draw the hauled goods from the seller's inventories (greedy across tiles). Capped at held,
        // so this removes exactly `hauled`.
        int need = hauled;
        foreach (var inv in seller.InventoriesByTile.Values)
        {
            if (need <= 0) break;
            int take = Math.Min(inv.Of(sf.ItemDefId), need);
            if (take > 0) { inv.TryRemove(sf.ItemDefId, take); need -= take; }
        }
        hauled -= need;   // defensive; need is 0 in practice
        if (hauled <= 0) return null;

        BumpStatInto(localStats, sf.ItemDefId, "ok_hauled", hauled);
        if (sf.Qty > hauled) BumpStatInto(localStats, sf.ItemDefId, "fail_no_hauler_capacity", sf.Qty - hauled);

        return new Listing(world.NewListingId())
        {
            SellerClanId = sf.ClanId,
            SettlementId = sf.SettlementId,
            ItemDefId = sf.ItemDefId,
            Qty = hauled,
            AskPrice = sf.AskPrice,
        };
    }

    /// <summary>Hire capacity from candidate hauler clans for one shortfall: decrement haulerSpare,
    /// move silver (seller → hauler) per chunk, accumulate <paramref name="hauled"/>; return the
    /// still-unhauled qty. Stops early if the seller can't afford the next chunk's fee.</summary>
    private static int HireFrom(GameWorld world, Clan seller, ShipShortfall sf, List<int> candidates,
        int weight, int remaining, Dictionary<int, int> haulerSpare, ref int hauled)
    {
        foreach (var hid in candidates)
        {
            if (remaining <= 0) break;
            if (hid == sf.ClanId) continue;
            if (!world.Clans.TryGetValue(hid, out var hauler) || hauler.DissolvedDay.HasValue) continue;

            if (!haulerSpare.TryGetValue(hid, out var spare))
            {
                spare = Math.Max(0, BusinessSystem.ClanMonthlyCaravanCapacity(world, hauler) - hauler.MonthlyTransportUsedWeight);
                haulerSpare[hid] = spare;
            }
            if (spare < weight) continue;

            int chunk = Math.Min(remaining, spare / weight);
            if (chunk <= 0) continue;

            // Fee = flat standard fee + % of the shipment's market value, charged to the seller.
            int fee = CaravanHireStandardFee + chunk * sf.AskPrice * CaravanHireFeePct / 100;
            if (!TryDebitSilver(world, seller, fee, out _)) break;   // can't afford → stop hauling
            seller.CumulativeSilverPaidAsHaulerFee += fee;

            // Credit the hauler at the destination settlement's tile (where it delivers).
            int creditTile = world.Settlements.TryGetValue(sf.SettlementId, out var s) ? s.TileId : 0;
            hauler.GetOrCreateInventoryAt(creditTile).Add(world.Core.Silver, fee);
            hauler.CumulativeSilverFromHaulerFee += fee;

            haulerSpare[hid] = spare - chunk * weight;
            hauled += chunk;
            remaining -= chunk;
        }
        return remaining;
    }

    /// <summary>COMPETITIVE PARALLEL HAULING. Shortfalls compete for scarce caravan capacity; each
    /// hauler clan allocates its spare capacity to the sellers it FAVORS — by relationship (its opinion
    /// of the seller) and proximity (regional haulers prefer local dest), random tiebreak. Runs:
    ///   Phase A (PARALLEL by hauler): each hauler is disjoint in its own capacity, so it allocates
    ///     in parallel; a per-shortfall atomic claim stops two haulers over-serving the same shortfall.
    ///   Phase B (SEQUENTIAL): apply the cross-clan money + goods writes (seller fee → hauler, draw
    ///     goods, build listing) — race-free. Returns (settlementId, listing) pairs for market insert.</summary>
    public static List<(int settlementId, Listing listing)> HaulShortfallsCompetitive(
        GameWorld world, List<ShipShortfall> shortfalls, int year,
        Dictionary<int, Dictionary<string, long>> stats)
    {
        int n = shortfalls.Count;
        var seller = new Clan[n];
        var weight = new int[n];
        var destRegion = new int[n];
        var remainingQty = new int[n];   // shared; haulers claim from it atomically in phase A
        for (int i = 0; i < n; i++)
        {
            var sf = shortfalls[i];
            if (!world.Clans.TryGetValue(sf.ClanId, out var s) || s.DissolvedDay.HasValue) continue;
            seller[i] = s;
            weight[i] = Math.Max(1, ItemWeights.Of(world, sf.ItemDefId));
            int held = 0; foreach (var inv in s.InventoriesByTile.Values) held += inv.Of(sf.ItemDefId);
            remainingQty[i] = Math.Min(sf.Qty, held);
            destRegion[i] = world.Settlements.TryGetValue(sf.SettlementId, out var st)
                && world.Tiles.TryGetValue(st.TileId, out var t) ? t.RegionId : -1;
        }

        // Invert: hauler → shortfalls competing for it (regional haulers of the dest + cross-region).
        var byHauler = new Dictionary<int, List<int>>();
        void AddCand(int hid, int sfIdx)
        {
            if (hid == shortfalls[sfIdx].ClanId) return;
            if (!byHauler.TryGetValue(hid, out var l)) byHauler[hid] = l = new List<int>();
            l.Add(sfIdx);
        }
        for (int i = 0; i < n; i++)
        {
            if (remainingQty[i] <= 0) continue;
            if (destRegion[i] >= 0 && world.RegionalHaulers.TryGetValue(destRegion[i], out var reg))
                foreach (var hid in reg) AddCand(hid, i);
            foreach (var hid in world.CrossRegionHaulers) AddCand(hid, i);
        }

        // Phase A — parallel by hauler.
        var grantBag = new System.Collections.Concurrent.ConcurrentBag<(int sfIdx, int haulerId, int qty)>();
        System.Threading.Tasks.Parallel.ForEach(byHauler.Keys, hid =>
        {
            if (!world.Clans.TryGetValue(hid, out var hauler) || hauler.DissolvedDay.HasValue) return;
            int spareWeight = Math.Max(0, BusinessSystem.ClanMonthlyCaravanCapacity(world, hauler) - hauler.MonthlyTransportUsedWeight);
            if (spareWeight <= 0) return;
            var comps = byHauler[hid];
            // Score each competitor ONCE: relationship + proximity, with a pseudo-random tiebreak.
            var scored = new List<(int sfIdx, double score, int tie)>(comps.Count);
            foreach (int sfIdx in comps)
            {
                bool regional = destRegion[sfIdx] >= 0 && world.RegionalHaulers.TryGetValue(destRegion[sfIdx], out var r) && r.Contains(hid);
                double score = hauler.OpinionFor(shortfalls[sfIdx].ClanId) + (regional ? 50 : 0);
                int tie = HashCode.Combine(hid, shortfalls[sfIdx].ClanId, year) & 0x7fffffff;
                scored.Add((sfIdx, score, tie));
            }
            scored.Sort((a, b) => a.score != b.score ? b.score.CompareTo(a.score) : a.tie.CompareTo(b.tie));
            foreach (var (sfIdx, _, _) in scored)
            {
                if (spareWeight < weight[sfIdx]) continue;
                int claim = AtomicClaim(ref remainingQty[sfIdx], spareWeight / weight[sfIdx]);
                if (claim <= 0) continue;
                grantBag.Add((sfIdx, hid, claim));
                spareWeight -= claim * weight[sfIdx];
                if (spareWeight <= 0) break;
            }
        });

        // Phase B — sequential apply (deterministic order).
        var grants = grantBag.ToList();
        grants.Sort((a, b) => { int c = a.sfIdx.CompareTo(b.sfIdx); return c != 0 ? c : a.haulerId.CompareTo(b.haulerId); });
        var result = new List<(int, Listing)>();
        foreach (var (sfIdx, haulerId, grantQty) in grants)
        {
            var sf = shortfalls[sfIdx];
            var s = seller[sfIdx];
            if (s is null || s.DissolvedDay.HasValue) continue;
            if (!world.Clans.TryGetValue(haulerId, out var hauler) || hauler.DissolvedDay.HasValue) continue;
            int held = 0; foreach (var inv in s.InventoriesByTile.Values) held += inv.Of(sf.ItemDefId);
            int qty = Math.Min(grantQty, held);
            if (qty <= 0) continue;
            int fee = CaravanHireStandardFee + qty * sf.AskPrice * CaravanHireFeePct / 100;
            if (!TryDebitSilver(world, s, fee, out _)) continue;   // seller can't afford → skip
            s.CumulativeSilverPaidAsHaulerFee += fee;
            int creditTile = world.Settlements.TryGetValue(sf.SettlementId, out var st) ? st.TileId : 0;
            hauler.GetOrCreateInventoryAt(creditTile).Add(world.Core.Silver, fee);
            hauler.CumulativeSilverFromHaulerFee += fee;
            hauler.MonthlyTransportUsedWeight += qty * weight[sfIdx];
            int need = qty;
            foreach (var inv in s.InventoriesByTile.Values)
            {
                if (need <= 0) break;
                int take = Math.Min(inv.Of(sf.ItemDefId), need);
                if (take > 0) { inv.TryRemove(sf.ItemDefId, take); need -= take; }
            }
            qty -= need;
            if (qty <= 0) continue;
            BumpStatInto(stats, sf.ItemDefId, "ok_hauled", qty);
            result.Add((sf.SettlementId, new Listing(world.NewListingId())
            {
                SellerClanId = sf.ClanId,
                SettlementId = sf.SettlementId,
                ItemDefId = sf.ItemDefId,
                Qty = qty,
                AskPrice = sf.AskPrice,
            }));
        }
        for (int i = 0; i < n; i++)
            if (remainingQty[i] > 0) BumpStatInto(stats, shortfalls[i].ItemDefId, "fail_no_hauler_capacity", remainingQty[i]);
        return result;
    }

    /// <summary>Atomically claim up to <paramref name="desired"/> from a shared counter slot; returns
    /// the amount claimed (0 if the slot is already exhausted). Lets parallel haulers draw from a
    /// shortfall's shared remaining-want without over-allocating it.</summary>
    private static int AtomicClaim(ref int slot, int desired)
    {
        while (true)
        {
            int cur = System.Threading.Volatile.Read(ref slot);
            if (cur <= 0) return 0;
            int claim = Math.Min(desired, cur);
            if (System.Threading.Interlocked.CompareExchange(ref slot, cur - claim, cur) == cur) return claim;
        }
    }

    /// <summary>PHASE-3 PRIMITIVE — append a resolved listing to its settlement's market. Markets
    /// are disjoint per settlement, so this needs NO lock as long as each settlement's listings are
    /// inserted by a single thread (parallel-by-settlement). Refresh stock once per item afterward
    /// via RefreshStock.</summary>
    public static void InsertResolvedListing(Settlement s, Listing listing) => s.Market.AddListing(listing);

    /// <summary>Recompute a market quote's LocalStock = AvailableQty for one item. Called once per
    /// touched item after a settlement's listings are inserted — the final value is identical to
    /// refreshing after every single insert (nothing reads LocalStock mid-phase).</summary>
    public static void RefreshStock(GameWorld world, Settlement s, int itemDefId)
    {
        if (!world.ItemDefs.TryGetValue(itemDefId, out var def)) return;
        var q = s.Market.GetOrInit(itemDefId, def.BasePrice);
        q.LocalStock = s.Market.AvailableQty(itemDefId);
    }

    /// <summary>Cancels one of your own listings; the escrowed items go back to your inventory
    /// on the settlement's tile.</summary>
    public static ActionResult CancelListing(GameWorld world, int clanId, int listingId)
    {
        if (!world.Clans.TryGetValue(clanId, out var clan)) return ActionResult.Fail("Clan not found.");
        // Cold path — listing cancel is rare (player UI only). Walk all settlements and use
        // AllListings to find by id. We don't have an id→listing index, so accept O(N) here.
        Listing? listing = null;
        Settlement? settlement = null;
        foreach (var s in world.Settlements.Values)
        {
            listing = s.Market.AllListings.FirstOrDefault(l => l.Id == listingId);
            if (listing is not null) { settlement = s; break; }
        }
        if (listing is null || settlement is null) return ActionResult.Fail("Listing not found.");
        if (listing.SellerClanId != clanId) return ActionResult.Fail("Not your listing.");

        clan.GetOrCreateInventoryAt(settlement.TileId).Add(listing.ItemDefId, listing.Qty);
        settlement.Market.RemoveListing(listing);
        if (world.ItemDefs.TryGetValue(listing.ItemDefId, out var def))
        {
            var q = settlement.Market.GetOrInit(listing.ItemDefId, def.BasePrice);
            q.LocalStock = settlement.Market.AvailableQty(listing.ItemDefId);
        }
        return ActionResult.Ok("Listing cancelled, items returned.");
    }

    public static ActionResult LeaseSlot(GameWorld world, int clanId, int settlementId, int upfrontCost = 100)
    {
        if (!world.Clans.TryGetValue(clanId, out var clan)) return ActionResult.Fail("Clan not found.");
        if (!world.Settlements.TryGetValue(settlementId, out var s)) return ActionResult.Fail("Settlement not found.");
        var slot = s.FirstFreeSlotIndex();
        if (slot is null) return ActionResult.Fail($"No free slots in {s.Name}.");
        // Building on your own land — no lease fee. Otherwise you'd be paying yourself and
        // leaking 100% of the lease cost to neighbor clans via fan-out.
        bool ownsSettlement = s.OwnerClanId == clanId;
        int effectiveCost = ownsSettlement ? 0 : upfrontCost;
        if (effectiveCost > 0 && !TryChargeFee(world, clan, effectiveCost, out string err, settlementContext: settlementId)) return ActionResult.Fail(err);
        s.LeasedSlots[slot.Value] = clanId;
        return ActionResult.Ok($"Leased slot #{slot.Value} in {s.Name} for {effectiveCost} silver (upfront).");
    }

    public static ActionResult ReleaseSlot(GameWorld world, int clanId, int settlementId, int slotIndex)
    {
        if (!world.Settlements.TryGetValue(settlementId, out var s)) return ActionResult.Fail("Settlement not found.");
        if (!s.LeasedSlots.TryGetValue(slotIndex, out var owner) || owner != clanId)
            return ActionResult.Fail("You don't lease that slot.");
        // Demolish any business sitting in this slot
        Business? biz = null;
        foreach (var b in world.BusinessesAtSettlement(settlementId))
        {
            if (b.LocationSlotIndex == slotIndex) { biz = b; break; }
        }
        if (biz is not null) world.UnregisterBusiness(biz);
        s.LeasedSlots.Remove(slotIndex);
        return ActionResult.Ok($"Released slot #{slotIndex} in {s.Name}.");
    }

    public static ActionResult BuildTileBusiness(GameWorld world, int clanId, int tileId, BusinessKind kind)
    {
        if (BusinessKinds.LocationOf(kind) != BusinessLocationKind.OwnedTile)
            return ActionResult.Fail("That business needs a leased settlement slot.");
        if (!world.Clans.TryGetValue(clanId, out var clan)) return ActionResult.Fail("Clan not found.");
        if (!world.Tiles.TryGetValue(tileId, out var tile)) return ActionResult.Fail("Tile not found.");

        // Standard rule: must own the tile. EXCEPTION: SilverMine can be built by the settlement
        // owner on the settlement's own tile, even if the underlying land is owned by another
        // clan (or unowned). This is settlement-infrastructure rights — the urban authority can
        // sink a mine inside its own town.
        if (tile.OwnerClanId != clanId)
        {
            bool grantedAsSettlementOwner = kind == BusinessKind.SilverMine
                && tile.SettlementIds.Any(sid => world.Settlements.TryGetValue(sid, out var s)
                    && s.OwnerClanId == clanId);
            if (!grantedAsSettlementOwner)
                return ActionResult.Fail("You don't own this tile.");
        }

        // Max 1 SilverMine per settlement — strategic singleton.
        if (kind == BusinessKind.SilverMine)
        {
            bool alreadyHere = world.Businesses.Values.Any(b =>
                b.Kind == BusinessKind.SilverMine && b.LocationTileId == tileId);
            if (alreadyHere) return ActionResult.Fail("This settlement already has a silver mine.");
        }

        var (ok, why) = BusinessKinds.ValidateTile(kind, tile);
        if (!ok) return ActionResult.Fail(why);

        int cost = BusinessKinds.BuildCostSilver(kind);
        if (!TryChargeFee(world, clan, cost, out string err)) return ActionResult.Fail(err);

        var b = new Business(world.NewBusinessId())
        {
            OwnerClanId = clanId,
            Kind = kind,
            LocationKind = BusinessLocationKind.OwnedTile,
            LocationTileId = tileId,
            Name = $"{clan.SurName} {BusinessKinds.Display(kind)}",
            MonthlyRent = 0,
        };
        world.RegisterBusiness(b);
        return ActionResult.Ok($"Built {BusinessKinds.Display(kind)} on tile #{tileId} for {cost} silver.");
    }

    public static ActionResult BuildSettlementBusiness(GameWorld world, int clanId, int settlementId, int slotIndex, BusinessKind kind)
    {
        if (BusinessKinds.LocationOf(kind) != BusinessLocationKind.LeasedSlot)
            return ActionResult.Fail("That business is built on owned tiles, not leased slots.");
        if (!world.Clans.TryGetValue(clanId, out var clan)) return ActionResult.Fail("Clan not found.");
        if (!world.Settlements.TryGetValue(settlementId, out var s)) return ActionResult.Fail("Settlement not found.");
        if (!s.LeasedSlots.TryGetValue(slotIndex, out var owner) || owner != clanId)
            return ActionResult.Fail("You don't lease that slot.");
        foreach (var existing in world.BusinessesAtSettlement(settlementId))
        {
            if (existing.LocationSlotIndex == slotIndex)
                return ActionResult.Fail("That slot already has a business.");
        }

        var (ok, why) = BusinessKinds.ValidateSettlement(kind, s);
        if (!ok) return ActionResult.Fail(why);

        int cost = BusinessKinds.BuildCostSilver(kind);
        if (!TryChargeFee(world, clan, cost, out string err, settlementContext: settlementId)) return ActionResult.Fail(err);

        // Operating on your own land: no rent. Otherwise rent flows half-back-half-to-neighbors,
        // which on a fully-owned settlement was just leaking 50% of your own revenue to outsiders.
        bool ownsSettlement = s.OwnerClanId == clanId;
        var b = new Business(world.NewBusinessId())
        {
            OwnerClanId = clanId,
            Kind = kind,
            LocationKind = BusinessLocationKind.LeasedSlot,
            LocationTileId = s.TileId,
            LocationSettlementId = settlementId,
            LocationSlotIndex = slotIndex,
            Name = $"{clan.SurName} {BusinessKinds.Display(kind)} ({s.Name})",
            MonthlyRent = ownsSettlement ? 0 : BusinessKinds.MonthlyRent(kind, s.Kind),
        };
        world.RegisterBusiness(b);
        return ActionResult.Ok($"Built {BusinessKinds.Display(kind)} in {s.Name} for {cost} silver.");
    }

    public static ActionResult UpgradeBusiness(GameWorld world, int clanId, int businessId)
    {
        if (!world.Businesses.TryGetValue(businessId, out var b)) return ActionResult.Fail("Business not found.");
        if (b.OwnerClanId != clanId) return ActionResult.Fail("Not your business.");
        if (b.Level >= BusinessKinds.MaxLevel(b.Kind)) return ActionResult.Fail($"Already at max level ({b.Level}).");

        int cost = BusinessKinds.UpgradeCost(b.Kind, b.Level);
        if (!world.Clans.TryGetValue(clanId, out var clan)) return ActionResult.Fail("Clan not found.");
        if (!TryChargeFee(world, clan, cost, out string err, settlementContext: b.LocationSettlementId)) return ActionResult.Fail(err);

        b.Level += 1;
        return ActionResult.Ok($"Upgraded {b.Name} to level {b.Level}. (worker cap now {BusinessKinds.WorkerCap(b.Kind, b.Level)})");
    }

    /// <summary>Lump-sum cost to convert a leased-slot business into perpetual rent-free
    /// occupancy. Priced at 12 months of rent — ~1 year payback. Building a fresh business
    /// from scratch costs less in silver (e.g. 200 for lease+storefront vs 720 buyout for
    /// a city storefront) but loses the existing slot, manager, level, and worker assignments.
    /// Buyout breaks even against rent in year 1, so it's a no-brainer for any clan with
    /// the cash on hand and a settled long-term operation.</summary>
    public static int LeasedSlotBuyoutCost(Business b) => b.MonthlyRent * 12;

    /// <summary>Converts a leased-slot business to perpetual rent-free occupancy. The lump
    /// goes straight to the settlement owner clan as a capitalized rent prepayment. After
    /// this, the slot is still tracked as leased to the tenant but MonthlyRent = 0 — the
    /// tenant keeps the slot indefinitely without further rent payments.</summary>
    public static ActionResult BuyOutLeasedSlot(GameWorld world, int clanId, int businessId)
    {
        if (!world.Businesses.TryGetValue(businessId, out var b)) return ActionResult.Fail("Business not found.");
        if (b.OwnerClanId != clanId) return ActionResult.Fail("Not your business.");
        if (b.LocationKind != BusinessLocationKind.LeasedSlot) return ActionResult.Fail("Only leased-slot businesses can be bought out.");
        if (b.MonthlyRent <= 0) return ActionResult.Fail("This slot is already rent-free.");
        if (!world.Clans.TryGetValue(clanId, out var clan)) return ActionResult.Fail("Clan not found.");

        int cost = LeasedSlotBuyoutCost(b);
        if (!TryDebitSilver(world, clan, cost, out string err)) return ActionResult.Fail(err);
        clan.CumulativeRentPaid += cost;

        // Lump sum to the settlement owner clan (capitalized rent). No fan-out — this is a
        // direct sale of the freehold rights, not ongoing rent.
        if (b.LocationSettlementId is int sidR
            && world.Settlements.TryGetValue(sidR, out var sett)
            && sett.OwnerClanId is int ownerIdR
            && world.Clans.TryGetValue(ownerIdR, out var seller)
            && !seller.DissolvedDay.HasValue)
        {
            seller.GetOrCreateInventoryAt(sett.TileId).Add(world.Core.Silver, cost);
            seller.CumulativeRentReceived += cost;
        }
        else
        {
            // Orphaned slot — fall back to neighbor redistribution so silver stays in circulation.
            DistributeFeeToNeighbors(world, clan, cost, settlementContext: b.LocationSettlementId);
        }

        b.MonthlyRent = 0;
        return ActionResult.Ok($"Bought out {b.Name} for {cost} silver — no more rent.");
    }

    // Peak labor multiplier mirrors BusinessSystem's MaxLaborScaling (30×) for mortal-labor producers.
    private const double PeakLaborScaling = 30.0;
    private const double DemandFactorCap = 2.0;     // demand can add up to +200% (×3 total)
    private const double DemandFactorNorm = 100.0;  // ~100 recent buy-attempts → +100%

    /// <summary>Market value of a business = what it can EARN, not what it cost to build.
    ///   • Producers: one year of PEAK-labor output valued at the good's LIVE market price,
    ///     times a recent-demand multiplier for the kind.
    ///   • Storefront: its equal share of the SETTLEMENT's annual market silver flow.
    ///   • Trading Post: its equal share of the whole REGION's annual market silver flow.
    ///   • Service/crafting biz with no tradeable output: fall back to replacement cost.</summary>
    public static long BusinessMarketValue(GameWorld world, Business b)
    {
        if (b.Kind == BusinessKind.Storefront) return MarketShareValue(world, b, regionScale: false);
        if (b.Kind == BusinessKind.TradingPost) return MarketShareValue(world, b, regionScale: true);

        var (good, monthlyBase, cultivatorGated) = OutputProfile(world, b.Kind);
        if (good < 0 || monthlyBase <= 0)
            return (long)BusinessKinds.BuildCostSilver(b.Kind) * Math.Max(1, b.Level) * 5;  // no tradeable output

        int level = Math.Max(1, b.Level);
        int workerCap = BusinessKinds.WorkerCap(b.Kind, level);
        double peakMul = cultivatorGated
            ? (1.0 + Math.Sqrt(workerCap) * 0.5)               // cultivator-gated (alchemy): no mortal-labor scaling
            : (1.0 + workerCap * 0.5) * PeakLaborScaling;       // mortal labor: up to 30× local labor
        double annualOutput = monthlyBase * peakMul * level * 12.0;

        double price = good == world.Core.Silver ? 1.0
            : world.MarketAvgPriceByItem.TryGetValue(good, out var p) && p > 0 ? p
            : world.ItemDefs.TryGetValue(good, out var d) ? d.BasePrice : 1.0;
        double demand = 1.0 + Math.Min(DemandFactorCap, world.BizDemand(b.Kind) / DemandFactorNorm);
        return (long)(annualOutput * price * demand);   // one year's earnings (no 2-year multiple)
    }

    /// <summary>Output good + monthly base amount (at mul=1, level=1) per producer kind, and whether
    /// it's cultivator-gated (no 30× mortal-labor scaling). KEEP IN SYNC with BusinessSystem production.</summary>
    private static (int good, int monthlyBase, bool cultivatorGated) OutputProfile(GameWorld world, BusinessKind k) => k switch
    {
        BusinessKind.Farm        => (world.Core.Food, 240, false),
        BusinessKind.Weaver      => (world.Core.Cloth, 4, false),
        BusinessKind.HerbGarden  => (world.Core.CommonHerb, 24, false),
        BusinessKind.LumberCamp  => (world.Core.Timber, 28, false),
        BusinessKind.Quarry      => (world.Core.Timber, 12, false),
        BusinessKind.Mine        => (world.Core.IronOre, 10, false),
        BusinessKind.SpiritFarm  => (world.Core.SpiritHerb, 6, false),
        BusinessKind.SilverMine  => (world.Core.Silver, 30, false),
        BusinessKind.AlchemyShop => (world.Core.MortalPill, 10, true),
        _ => (-1, 0, false),
    };

    /// <summary>Storefront/Trading Post value = its equal share of the market silver flow it taps —
    /// the home settlement's annual flow for a storefront, the whole region's for a trading post.</summary>
    private static long MarketShareValue(GameWorld world, Business b, bool regionScale)
    {
        if (b.LocationSettlementId is not int sid || !world.Settlements.TryGetValue(sid, out var home))
            return (long)BusinessKinds.BuildCostSilver(b.Kind) * Math.Max(1, b.Level) * 5;

        if (!regionScale)
        {
            int count = 0;
            foreach (var x in world.BusinessesAtSettlement(sid)) if (x.Kind == b.Kind) count++;
            return home.LastYearMarketSilverFlow / Math.Max(1, count);
        }
        int regionId = world.Tiles.TryGetValue(home.TileId, out var ht) ? ht.RegionId : -1;
        long regionFlow = 0; int rcount = 0;
        foreach (var s in world.Settlements.Values)
        {
            if (!world.Tiles.TryGetValue(s.TileId, out var st) || st.RegionId != regionId) continue;
            regionFlow += s.LastYearMarketSilverFlow;
            foreach (var x in world.BusinessesAtSettlement(s.Id)) if (x.Kind == b.Kind) rcount++;
        }
        return regionFlow / Math.Max(1, rcount);
    }

    /// <summary>Voluntary business resale — buyer offers to acquire an existing business from
    /// its current owner. Mirrors OfferToBuySettlement at smaller stakes:
    ///   • Buyer pays 120% of market value (20% premium over replacement value). For tile-
    ///     based biz the underlying tile transfers too, adding a 150s land transfer fee.
    ///   • Seller takes 90% of that, the remaining 10% fans out to neighbor clans.
    ///   • Seller disposition checked via Clan.IsWillingToSellBusiness (distress or premium).
    ///   • Workers stay; manager unassigned (new owner reassigns). Inventory transfers.
    ///   • Leased-slot biz: slot ownership transfers; rent recalculated based on whether the
    ///     BUYER owns the host settlement (own-settlement → 0 rent).
    ///   • Tile-based biz: tile.OwnerClanId moves from seller → buyer (along with any
    ///     resource nodes on it). Tile-based biz with no resource node (e.g. plain Farm tiles)
    ///     transfer just the land slice.</summary>
    public static ActionResult OfferToBuyBusiness(GameWorld world, int buyerClanId, int businessId)
    {
        if (!world.Clans.TryGetValue(buyerClanId, out var buyer)) return ActionResult.Fail("Buyer clan not found.");
        if (!world.Businesses.TryGetValue(businessId, out var b)) return ActionResult.Fail("Business not found.");
        if (b.OwnerClanId == buyerClanId) return ActionResult.Fail("You already own this business.");

        int sellerId = b.OwnerClanId;
        if (!world.Clans.TryGetValue(sellerId, out var seller)) return ActionResult.Fail("Seller clan vanished.");
        if (seller.DissolvedDay.HasValue) return ActionResult.Fail("Seller clan dissolved.");

        world.RecordBizBuyInterest(b.Kind);   // demand signal: someone tried to buy this kind
        long marketValue = BusinessMarketValue(world, b);
        long buyerPrice = marketValue * 12 / 10;       // 120%
        // For tile-based biz the buyer also acquires the underlying tile — add a land
        // transfer fee equal to the standard tile claim cost. Total = biz price + land fee.
        const long TileTransferFee = 150;
        bool transfersTile = b.LocationKind == BusinessLocationKind.OwnedTile;
        if (transfersTile) buyerPrice += TileTransferFee;
        long sellerTake = buyerPrice * 9 / 10;          // 90% to seller
        long neighborFee = buyerPrice - sellerTake;     // 10% fans to neighbors

        if (!seller.IsWillingToSellBusiness(world, b, buyerPrice))
            return ActionResult.Fail($"{seller.SurName} clan refuses to sell {b.Name}.");

        int buyerPriceInt = (int)Math.Min(buyerPrice, int.MaxValue);
        if (buyer.TotalCash(world.Core.Silver, world.Core.Gold) < buyerPriceInt)
            return ActionResult.Fail($"Need {buyerPriceInt} silver to buy {b.Name}.");

        if (!TryDebitSilver(world, buyer, buyerPriceInt, out string err)) return ActionResult.Fail(err);
        buyer.CumulativeSilverSpentOnAssetBuy += buyerPriceInt;

        // Seller gets their cut directly into their treasury at the business's tile.
        int sellerTakeInt = (int)Math.Min(sellerTake, int.MaxValue);
        seller.GetOrCreateInventoryAt(b.LocationTileId).Add(world.Core.Silver, sellerTakeInt);
        seller.CumulativeSilverFromAssetSale += sellerTakeInt;

        // Neighbor fan-out of the small fee — keeps silver in regional circulation. (Goes to
        // recipients' CumulativeSilverFromFeeShare; the buyer's full spend is already counted above.)
        int neighborFeeInt = buyerPriceInt - sellerTakeInt;
        if (neighborFeeInt > 0) DistributeFeeToNeighbors(world, buyer, neighborFeeInt, settlementContext: b.LocationSettlementId);

        // Ownership + slot lease transfer. Manager cleared — new owner reassigns from family.
        // UpdateBusinessOwner BEFORE mutating OwnerClanId so the index move uses the old id.
        world.UpdateBusinessOwner(b, sellerId, buyerClanId);
        b.OwnerClanId = buyerClanId;
        b.ManagerCharacterId = null;
        if (b.LocationSettlementId is int sid && world.Settlements.TryGetValue(sid, out var sett))
        {
            if (b.LocationSlotIndex is int slot && sett.LeasedSlots.ContainsKey(slot))
                sett.LeasedSlots[slot] = buyerClanId;

            // Rent recalc: if buyer now owns the settlement, business runs rent-free; otherwise
            // standard rent for the kind/size applies (resets the rate even if seller had bought
            // out the lease — new tenant, new terms).
            b.MonthlyRent = sett.OwnerClanId == buyerClanId
                ? 0
                : BusinessKinds.MonthlyRent(b.Kind, sett.Kind);
        }

        // Tile-based biz: the land (including any resource nodes on it) transfers too.
        // Without this the buyer would own a biz on the seller's tile and break the
        // ownership invariants. Move the tile from seller.OwnedTileIds → buyer.OwnedTileIds
        // and re-tag tile.OwnerClanId.
        if (transfersTile && world.Tiles.TryGetValue(b.LocationTileId, out var bizTile)
            && bizTile.OwnerClanId == sellerId)
        {
            seller.OwnedTileIds.Remove(b.LocationTileId);
            buyer.OwnedTileIds.Add(b.LocationTileId);
            bizTile.OwnerClanId = buyerClanId;
        }

        // Refresh display name with the new owner's surname; settlement portion unchanged.
        if (b.LocationSettlementId is int sidName && world.Settlements.TryGetValue(sidName, out var settName))
            b.Name = $"{buyer.SurName} {BusinessKinds.Display(b.Kind)} ({settName.Name})";

        world.CumulativeBusinessAcquisitions++;
        world.RecordBusinessTransfer(b.Id, sellerId, buyerClanId, seized: false);
        world.LogEvent($"{buyer.SurName} clan bought {BusinessKinds.Display(b.Kind)} from {seller.SurName} for {buyerPriceInt} silver{(transfersTile ? " (with land)" : "")}.");
        return ActionResult.Ok($"Bought {b.Name} from {seller.SurName} for {buyerPriceInt} silver (90% to seller, 10% to neighbors).");
    }

    public static ActionResult DemolishBusiness(GameWorld world, int clanId, int businessId)
    {
        if (!world.Businesses.TryGetValue(businessId, out var b)) return ActionResult.Fail("Business not found.");
        if (b.OwnerClanId != clanId) return ActionResult.Fail("Not your business.");
        EvictStaffOnBusinessRemoved(world, b);
        world.UnregisterBusiness(b);
        return ActionResult.Ok($"Demolished {b.Name}.");
    }

    // ---------- Settlement ownership ----------

    /// <summary>Base market valuation of a settlement: 100% of trailing-year market silver
    /// volume. Use this as the "price floor" for downstream calculations (110% first-claim,
    /// 110% seller cut on resale, 25%-per-ally upfront fee).</summary>
    public static long SettlementMarketValue(Settlement s) => s.LastYearMarketSilverFlow;

    /// <summary>Cost to FIRST-CLAIM an unowned settlement: 110% of the settlement's trailing-year
    /// market silver volume. Goes straight to the 4 nearest neighbors as a "hire/recognition"
    /// payment that also makes them the settlement's defenders. Pre-Y100 the action rejects
    /// outright — see SettlementOwnershipUnlockYear.</summary>
    public static long SettlementFirstClaimCost(Settlement s) => SettlementMarketValue(s) * 11 / 10;

    /// <summary>Total cost a BUYER pays in a voluntary resale: 110% to current owner + 25% to
    /// each of up to 4 new allies (max 100% extra) = up to 210% of market value. If there are
    /// fewer than 4 neighbors available, the buyer pays a proportionally smaller alliance fee
    /// — we don't fabricate phantom allies just to charge more.</summary>
    public static long SettlementResaleCost(Settlement s, int newAllyCount) =>
        SettlementMarketValue(s) * 11 / 10 + SettlementMarketValue(s) * 25 / 100 * newAllyCount;

    /// <summary>Legacy entry point — keeps the old name working for NPC AI code that just wants
    /// "how much would it cost me right now." For unowned settlements this is first-claim cost
    /// (110%); for owned ones it assumes a 4-ally resale (210%).</summary>
    public static long SettlementBuyCost(Settlement s) =>
        s.OwnerClanId is null ? SettlementFirstClaimCost(s) : SettlementResaleCost(s, 4);

    /// <summary>First-claim an unowned settlement (Y100+ only). The 110% cost is distributed to
    /// up to 4 nearest neighbors, who become the settlement's DefenderAllyClanIds. They will
    /// contribute strength when the settlement is raided (10%) or besieged (40%) until they die
    /// out or the settlement is resold/conquered. Sale records logged on both sides.</summary>
    public static ActionResult BuySettlement(GameWorld world, int clanId, int settlementId, InGameDate today)
    {
        if (!world.Clans.TryGetValue(clanId, out var clan)) return ActionResult.Fail("Clan not found.");
        if (!world.Settlements.TryGetValue(settlementId, out var s)) return ActionResult.Fail("Settlement not found.");
        if (s.OwnerClanId is not null) return ActionResult.Fail($"{s.Name} is already owned. Use OfferToBuySettlement for a voluntary resale.");
        if (today.Year < SettlementOwnershipUnlockYear)
            return ActionResult.Fail($"Settlements cannot be purchased until year {SettlementOwnershipUnlockYear} (currently year {today.Year}).");

        long cost = SettlementFirstClaimCost(s);
        int costInt = cost > int.MaxValue ? int.MaxValue : (int)cost;
        if (!TryChargeFee(world, clan, costInt, out string err, settlementContext: settlementId)) return ActionResult.Fail(err);

        s.OwnerClanId = clanId;
        // First-claim neighbors: the 4 nearest become formal allies immediately (no decision-tick
        // wait) AND get +50 opinion on both sides. The opinion will decay normally — if the
        // relationship sours over decades, decision ticks will eventually demote them. The
        // formal-ally insertion mirrors what the old DefenderAllyClanIds list captured but now
        // sits on clan-level state instead of per-settlement.
        var firstClaimAllies = PickNeighborClans(world, clan, settlementId, max: 4);
        s.DefenderAllyClanIds = firstClaimAllies;  // kept for back-compat; defense code now reads owner.AlliedClans
        foreach (var allyId in firstClaimAllies)
        {
            if (!world.Clans.TryGetValue(allyId, out var ally) || ally.DissolvedDay.HasValue) continue;
            clan.AlliedClans.Add(allyId);
            ally.AlliedClans.Add(clanId);
            clan.AdjustOpinionOf(allyId, +50);
            ally.AdjustOpinionOf(clanId, +50);
        }

        clan.LogSettlementEvent(new SettlementEvent(today.Year, settlementId,
            SettlementEventKind.FirstClaim, CounterpartyClanId: null, Amount: costInt, CultivatorsLost: 0));
        world.RecordSettlementEvent(today.Year, SettlementEventKind.FirstClaim);

        return ActionResult.Ok($"Bought {s.Name} ({s.Kind}) for {costInt} silver.");
    }

    /// <summary>Voluntary resale — buyer offers to acquire an OWNED settlement from its current
    /// clan. AI seller decides via Clan.IsWillingToSellSettlement. On accept:
    ///   • Buyer pays seller 110% of market value (direct silver transfer, not fee redistribution).
    ///   • Buyer pays each new ally 25% of market value (alliance upfront dues).
    ///   • Seller distributes 27.5% (1/4 of 110%) of their take to OLD allies as severance.
    ///   • Ownership transfers; old allies cleared; new allies = 4 fresh neighbors.
    /// Total buyer outflow: up to 210% of market value (110% + 4×25%).</summary>
    public static ActionResult OfferToBuySettlement(GameWorld world, int buyerClanId, int settlementId, InGameDate today)
    {
        if (!world.Clans.TryGetValue(buyerClanId, out var buyer)) return ActionResult.Fail("Buyer clan not found.");
        if (!world.Settlements.TryGetValue(settlementId, out var s)) return ActionResult.Fail("Settlement not found.");
        if (s.OwnerClanId is null) return ActionResult.Fail($"{s.Name} is unowned — use BuySettlement.");
        if (s.OwnerClanId == buyerClanId) return ActionResult.Fail($"You already own {s.Name}.");
        if (today.Year < SettlementOwnershipUnlockYear)
            return ActionResult.Fail($"Settlements cannot be traded until year {SettlementOwnershipUnlockYear} (currently year {today.Year}).");

        int sellerId = s.OwnerClanId.Value;
        if (!world.Clans.TryGetValue(sellerId, out var seller)) return ActionResult.Fail("Seller clan vanished.");

        // Tainted-by-conquest check: if the settlement is still in its rehabilitation period
        // (RehabilitationYear > current year, set on the last conquest), no new alliance forms
        // and no ally fee is paid. Buyer pays only the seller cut for a vulnerable city —
        // matches the "took it by force, nobody trusts the throne" design.
        bool tainted = today.Year < s.RehabilitationYear;

        // Resolve new ally candidates BEFORE any silver moves, so the buyer knows their total cost.
        // Excludes the buyer and the seller (you can't be an ally of a settlement you just bought
        // or just sold). Includes existing-ally fallback if fresh neighbors run out.
        var newAllies = tainted
            ? new List<int>()
            : PickNeighborClans(world, buyer, settlementId, max: 4, exclude: new[] { buyerClanId, sellerId });
        long marketValue = SettlementMarketValue(s);
        long sellerPrice = marketValue * 11 / 10;
        long allyFeeEach = tainted ? 0 : marketValue * 25 / 100;
        long totalCost = sellerPrice + allyFeeEach * newAllies.Count;

        // Disposition check.
        if (!seller.IsWillingToSellSettlement(world, s, sellerPrice))
            return ActionResult.Fail($"{seller.SurName} clan refuses to part with {s.Name}.");

        // Affordability check (don't half-pay).
        int totalCostInt = totalCost > int.MaxValue ? int.MaxValue : (int)totalCost;
        if (buyer.TotalCash(world.Core.Silver, world.Core.Gold) < totalCostInt)
            return ActionResult.Fail($"Need {totalCostInt} silver for full resale (110% to seller + {newAllies.Count}×25% to allies).");

        // 1. Debit buyer for the full amount (110% to seller + ally upfronts). One outflow counter
        //    captures the whole spend so the cashflow report reconciles.
        if (!TryDebitSilver(world, buyer, totalCostInt, out string err)) return ActionResult.Fail(err);
        buyer.CumulativeSilverSpentOnAssetBuy += totalCostInt;

        // 2. Credit seller 110% of market value (cash transfer, not fee redistribution).
        int sellerPriceInt = (int)Math.Min(sellerPrice, int.MaxValue);
        seller.GetOrCreateInventoryAt(s.TileId).Add(world.Core.Silver, sellerPriceInt);
        seller.CumulativeSilverFromAssetSale += sellerPriceInt;

        // 3. Seller distributes 1/4 of their take (27.5% of market value) to OLD allies as severance.
        int sellerSeveranceTotal = sellerPriceInt / 4;
        int severancePaid = DistributeAmongClans(world, sellerSeveranceTotal, s.DefenderAllyClanIds, s.TileId, debitFrom: seller);
        if (severancePaid > 0) seller.CumulativeSilverPaidAsFee += severancePaid;

        // 4. Buyer pays each new ally 25% upfront.
        int allyFeeEachInt = (int)Math.Min(allyFeeEach, int.MaxValue);
        foreach (var allyId in newAllies)
        {
            if (!world.Clans.TryGetValue(allyId, out var ally)) continue;
            ally.GetOrCreateInventoryAt(s.TileId).Add(world.Core.Silver, allyFeeEachInt);
            ally.CumulativeSilverFromFeeShare += allyFeeEachInt;
        }

        // 5. Ownership + allies update. New neighbors become formal allies of the buyer and
        // get a mutual +50 opinion boost (same treatment as first-claim). The seller's old
        // settlement-allies are NOT auto-demoted from the seller's clan-level ally list —
        // those relationships persist until the decision tick re-evaluates them.
        s.OwnerClanId = buyerClanId;
        s.DefenderAllyClanIds = newAllies;
        foreach (var allyId in newAllies)
        {
            if (!world.Clans.TryGetValue(allyId, out var ally) || ally.DissolvedDay.HasValue) continue;
            buyer.AlliedClans.Add(allyId);
            ally.AlliedClans.Add(buyerClanId);
            buyer.AdjustOpinionOf(allyId, +50);
            ally.AdjustOpinionOf(buyerClanId, +50);
        }
        // Buyer's view of the seller: small positive bump (peaceful transaction).
        buyer.AdjustOpinionOf(sellerId, +15);
        seller.AdjustOpinionOf(buyerClanId, +15);
        // Sin drift: voluntary sale = seller letting go of asset (-Greed, -Pride).
        SinDrift.OnSettlementSold(seller);
        buyer.BumpInteractionsWith(sellerId);
        seller.BumpInteractionsWith(buyerClanId);

        // 6. Logging — both sides.
        buyer.LogSettlementEvent(new SettlementEvent(today.Year, settlementId,
            SettlementEventKind.Bought, CounterpartyClanId: sellerId, Amount: totalCostInt, CultivatorsLost: 0));
        seller.LogSettlementEvent(new SettlementEvent(today.Year, settlementId,
            SettlementEventKind.Sold, CounterpartyClanId: buyerClanId, Amount: sellerPriceInt, CultivatorsLost: 0));
        world.RecordSettlementEvent(today.Year, SettlementEventKind.Bought);
        string taintNote = tainted ? $" (tainted by conquest — no allies formed; rehabilitates Y{s.RehabilitationYear})" : "";
        world.LogEvent($"{buyer.SurName} clan bought {s.Name} ({s.Kind}) from {seller.SurName} clan for {totalCostInt} silver{taintNote}.");

        return ActionResult.Ok($"Bought {s.Name} from {seller.SurName} for {totalCostInt} silver (110% seller + {newAllies.Count}×25% allies){taintNote}.");
    }

    /// <summary>Pick up to `max` clan IDs to act as neighbors / new allies. Same-region clans
    /// first, then any living NPC clan as fallback. Excludes the buyer, dissolved clans, and
    /// anyone in the optional exclude list. If even old allies + region runs dry, returns
    /// whatever subset is available — the caller adjusts costs proportionally.</summary>
    private static List<int> PickNeighborClans(GameWorld world, Clan buyer, int settlementId, int max, int[]? exclude = null)
    {
        var result = new List<int>(max);
        var excludeSet = new HashSet<int>(exclude ?? Array.Empty<int>()) { buyer.Id };

        int regionId = -1;
        if (world.Settlements.TryGetValue(settlementId, out var s)
            && world.Tiles.TryGetValue(s.TileId, out var tile))
            regionId = tile.RegionId;

        // Same-region clans first.
        if (regionId >= 0)
        {
            foreach (var c in world.Clans.Values)
            {
                if (result.Count >= max) break;
                if (excludeSet.Contains(c.Id)) continue;
                if (c.DissolvedDay.HasValue) continue;
                var anchor = world.CharactersOf(c.Id).FirstOrDefault(m => m.IsAlive);
                if (anchor is null) continue;
                if (!world.Tiles.TryGetValue(anchor.LocationTileId, out var ct)) continue;
                if (ct.RegionId == regionId) { result.Add(c.Id); excludeSet.Add(c.Id); }
            }
        }
        // Fallback: any living clan.
        if (result.Count < max)
        {
            foreach (var c in world.Clans.Values)
            {
                if (result.Count >= max) break;
                if (excludeSet.Contains(c.Id)) continue;
                if (c.DissolvedDay.HasValue) continue;
                if (!world.CharactersOf(c.Id).Any(m => m.IsAlive)) continue;
                result.Add(c.Id);
                excludeSet.Add(c.Id);
            }
        }
        return result;
    }

    /// <summary>Distribute `total` silver evenly among the given clan IDs (skipping dissolved
    /// clans). Debits silver from `debitFrom` first; whatever can't be distributed (no living
    /// recipients) refunds to the debitFrom clan. Used for seller severance to old allies.</summary>
    /// <summary>Returns the silver actually debited from `debitFrom` and distributed (0 if no
    /// living recipients — payer keeps it). Callers use the return value to record the payer's
    /// outflow counter so the cashflow report reconciles.</summary>
    private static int DistributeAmongClans(GameWorld world, int total, List<int> clanIds, int tileId, Clan debitFrom)
    {
        if (total <= 0 || clanIds.Count == 0) return 0;
        var living = new List<Clan>();
        foreach (var id in clanIds)
            if (world.Clans.TryGetValue(id, out var c) && !c.DissolvedDay.HasValue) living.Add(c);
        if (living.Count == 0) return 0;   // no severance to pay; payer keeps the silver

        // Debit the payer first.
        int debited = debitFrom.TryConsumeAggregate(world.Core.Silver, total);
        if (debited <= 0) return 0;

        int share = debited / living.Count;
        int remainder = debited - share * living.Count;
        for (int i = 0; i < living.Count; i++)
        {
            int give = share + (i < remainder ? 1 : 0);
            if (give > 0)
            {
                living[i].GetOrCreateInventoryAt(tileId).Add(world.Core.Silver, give);
                living[i].CumulativeSilverFromFeeShare += give;
            }
        }
        return debited;
    }

    /// <summary>Cost to upgrade a settlement's DefenseLevel by 1. Scales with settlement size
    /// AND with current level (higher levels cost more — exponential progression).</summary>
    public static int SettlementDefenseUpgradeCost(SettlementKind kind, int currentLevel)
    {
        int basis = kind switch
        {
            SettlementKind.City => 50_000,
            SettlementKind.Town => 15_000,
            _ => 3_000,
        };
        return basis * currentLevel;   // L1→L2 = basis × 1; L2→L3 = basis × 2.
    }

    /// <summary>Cost to upgrade a settlement's HousingUpgradeLevel by 1. Intentionally astronomical
    /// — these are aspirational soft caps, not regular progression. Each level adds +50% of base
    /// housing capacity. Cost triples per level. A fully-upgraded city costs 156M silver — basically
    /// impossible without multi-generational hoarding. Villages start at 2M minimum so even those
    /// are out of reach for small clans.
    ///
    /// Cost table:
    ///   • Village: L0→L1 = 2M, L1→L2 = 6M, L2→L3 = 18M    (total 26M)
    ///   • Town:    L0→L1 = 5M, L1→L2 = 15M, L2→L3 = 45M   (total 65M)
    ///   • City:    L0→L1 = 12M, L1→L2 = 36M, L2→L3 = 108M (total 156M)</summary>
    public static int SettlementHousingUpgradeCost(SettlementKind kind, int currentLevel)
    {
        if (currentLevel >= Settlement.MaxHousingUpgradeLevel) return -1;
        int basis = kind switch
        {
            SettlementKind.City => 12_000_000,
            SettlementKind.Town => 5_000_000,
            _ => 2_000_000,
        };
        // L0→L1 = basis × 1; L1→L2 = basis × 3; L2→L3 = basis × 9.
        int multiplier = (int)Math.Pow(3, currentLevel);
        return basis * multiplier;
    }

    /// <summary>Spend silver to increase a settlement's HousingUpgradeLevel (max 3). Each level
    /// adds 50% of base housing capacity, expanding the pop the settlement can support before
    /// fertility caps to zero. Only the settlement owner may upgrade.</summary>
    public static ActionResult UpgradeSettlementHousing(GameWorld world, int clanId, int settlementId)
    {
        if (!world.Clans.TryGetValue(clanId, out var clan)) return ActionResult.Fail("Clan not found.");
        if (!world.Settlements.TryGetValue(settlementId, out var s)) return ActionResult.Fail("Settlement not found.");
        if (s.OwnerClanId != clanId) return ActionResult.Fail($"You don't own {s.Name}.");
        if (s.HousingUpgradeLevel >= Settlement.MaxHousingUpgradeLevel)
            return ActionResult.Fail($"{s.Name} is already at max housing level ({Settlement.MaxHousingUpgradeLevel}).");

        int cost = SettlementHousingUpgradeCost(s.Kind, s.HousingUpgradeLevel);
        if (!TryChargeFee(world, clan, cost, out string err, settlementContext: settlementId)) return ActionResult.Fail(err);
        s.HousingUpgradeLevel++;
        int newCap = s.HousingCapacity;
        return ActionResult.Ok($"Upgraded {s.Name} housing to L{s.HousingUpgradeLevel} (cap {newCap}) for {cost} silver.");
    }

    /// <summary>Spend silver to increase a settlement's DefenseLevel (max 3). Boosts intrinsic
    /// defense vs banditry raids. Only the settlement owner may upgrade.</summary>
    public static ActionResult UpgradeSettlementDefense(GameWorld world, int clanId, int settlementId)
    {
        if (!world.Clans.TryGetValue(clanId, out var clan)) return ActionResult.Fail("Clan not found.");
        if (!world.Settlements.TryGetValue(settlementId, out var s)) return ActionResult.Fail("Settlement not found.");
        if (s.OwnerClanId != clanId) return ActionResult.Fail($"You don't own {s.Name}.");
        if (s.DefenseLevel >= Settlement.MaxDefenseLevel)
            return ActionResult.Fail($"{s.Name} is already at max defense level ({Settlement.MaxDefenseLevel}).");

        int cost = SettlementDefenseUpgradeCost(s.Kind, s.DefenseLevel);
        if (!TryChargeFee(world, clan, cost, out string err, settlementContext: settlementId)) return ActionResult.Fail(err);
        s.DefenseLevel++;
        return ActionResult.Ok($"Upgraded {s.Name} defense to level {s.DefenseLevel} for {cost} silver.");
    }

    public static ActionResult AssignGovernor(GameWorld world, int clanId, int settlementId, int characterId)
    {
        if (!world.Settlements.TryGetValue(settlementId, out var s)) return ActionResult.Fail("Settlement not found.");
        if (s.OwnerClanId != clanId) return ActionResult.Fail("You don't own this settlement.");
        if (!world.Characters.TryGetValue(characterId, out var c)) return ActionResult.Fail("Character not found.");
        if (c.AffiliationClanId != clanId) return ActionResult.Fail("Not a clan member.");
        if (!c.IsAlive) return ActionResult.Fail("That person is dead.");
        if (c.Realm >= EconomySim.Cultivation.CultivationRealm.NascentSoul)
            return ActionResult.Fail($"Nascent Soul+ cultivators do not stoop to mortal duties.");

        ClearJobAssignment(world, c);
        if (s.GovernorCharacterId is int oldId && world.Characters.TryGetValue(oldId, out var old))
            old.Job = Job.Idle;

        s.GovernorCharacterId = c.Id;
        c.Job = Job.Governor(s.Id);
        // Relocate governor to the settlement's tile so they consume food locally.
        int oldTile = c.LocationTileId;
        int? oldSet = c.LocationSettlementId;
        c.LocationTileId = s.TileId;
        c.LocationSettlementId = s.Id;
        world.UpdateLocation(c, oldSet, c.LocationSettlementId, oldTile, c.LocationTileId);
        return ActionResult.Ok($"{c.FullName} now governs {s.Name}.");
    }

    /// <summary>Hire any living adult (own clan or other clan) onto a settlement worker slot.
    /// Settlement workers are paid silver monthly out of the owner clan's treasury.</summary>
    public static ActionResult HireSettlementWorker(GameWorld world, int clanId, int settlementId, int characterId)
    {
        if (!world.Settlements.TryGetValue(settlementId, out var s)) return ActionResult.Fail("Settlement not found.");
        if (s.OwnerClanId != clanId) return ActionResult.Fail("You don't own this settlement.");
        if (!world.Characters.TryGetValue(characterId, out var c)) return ActionResult.Fail("Character not found.");
        if (!c.IsAlive) return ActionResult.Fail("That person is dead.");
        if (c.Realm >= EconomySim.Cultivation.CultivationRealm.NascentSoul)
            return ActionResult.Fail($"Nascent Soul+ cultivators do not work mortal jobs.");
        if (s.WorkerCharacterIds.Count >= s.WorkerCapacity)
            return ActionResult.Fail($"All {s.WorkerCapacity} worker slots are full.");

        ClearJobAssignment(world, c);
        s.WorkerCharacterIds.Add(c.Id);
        c.Job = Job.SettlementHire(s.Id);
        return ActionResult.Ok($"{c.FullName} hired as settlement worker in {s.Name}.");
    }

    /// <summary>Collect a fee from a payer clan with fallback chain: silver → food → cloth →
    /// any other item by base price. Returns the silver-equivalent VALUE actually collected
    /// (may be less than amount if payer is utterly broke). The recipient receives whatever
    /// items/silver were actually taken — resources are conserved (not converted into silver).
    /// destTileId is where the recipient deposits the collected goods.</summary>
    public static int CollectFee(GameWorld world, Clan payer, Clan recipient, int amount, int destTileId)
    {
        if (amount <= 0) return 0;
        int valueRemaining = amount;
        int totalValueCollected = 0;
        var destInv = recipient.GetOrCreateInventoryAt(destTileId);

        // Step 1: silver, 1:1 value.
        foreach (var (tileId, inv) in payer.InventoriesByTile)
        {
            if (valueRemaining <= 0) break;
            int have = inv.Of(world.Core.Silver);
            int take = Math.Min(have, valueRemaining);
            if (take > 0)
            {
                inv.TryRemove(world.Core.Silver, take);
                destInv.Add(world.Core.Silver, take);
                valueRemaining -= take;
                totalValueCollected += take;
            }
        }

        if (valueRemaining <= 0) return totalValueCollected;

        // Step 2: fallback to food then cloth at base price.
        int[] fallbackItems = { world.Core.Food, world.Core.Cloth };
        foreach (var itemId in fallbackItems)
        {
            if (valueRemaining <= 0) break;
            if (!world.ItemDefs.TryGetValue(itemId, out var def)) continue;
            int unitPrice = Math.Max(1, def.BasePrice);
            int needItems = (valueRemaining + unitPrice - 1) / unitPrice; // ceiling
            foreach (var (tileId, inv) in payer.InventoriesByTile)
            {
                if (needItems <= 0) break;
                int have = inv.Of(itemId);
                int take = Math.Min(have, needItems);
                if (take > 0)
                {
                    inv.TryRemove(itemId, take);
                    destInv.Add(itemId, take);
                    int valueTaken = take * unitPrice;
                    valueRemaining -= valueTaken;
                    totalValueCollected += valueTaken;
                    needItems -= take;
                }
            }
        }

        if (valueRemaining <= 0) return totalValueCollected;

        // Step 3: any other items the payer has, by base price. We snapshot the item ids first
        // because we'll be mutating inventories while iterating.
        var otherItems = new HashSet<int>();
        foreach (var inv in payer.InventoriesByTile.Values)
        {
            foreach (var kv in inv.Counts)
            {
                if (kv.Value <= 0) continue;
                if (kv.Key == world.Core.Silver || kv.Key == world.Core.Food || kv.Key == world.Core.Cloth) continue;
                otherItems.Add(kv.Key);
            }
        }
        foreach (var itemId in otherItems)
        {
            if (valueRemaining <= 0) break;
            if (!world.ItemDefs.TryGetValue(itemId, out var def)) continue;
            int unitPrice = Math.Max(1, def.BasePrice);
            int needItems = (valueRemaining + unitPrice - 1) / unitPrice;
            foreach (var (tileId, inv) in payer.InventoriesByTile)
            {
                if (needItems <= 0) break;
                int have = inv.Of(itemId);
                int take = Math.Min(have, needItems);
                if (take > 0)
                {
                    inv.TryRemove(itemId, take);
                    destInv.Add(itemId, take);
                    int valueTaken = take * unitPrice;
                    valueRemaining -= valueTaken;
                    totalValueCollected += valueTaken;
                    needItems -= take;
                }
            }
        }

        return totalValueCollected;
    }

    // ---------- Job assignments ----------

    public static ActionResult AssignManager(GameWorld world, int clanId, int businessId, int characterId)
    {
        if (!world.Businesses.TryGetValue(businessId, out var b)) return ActionResult.Fail("Business not found.");
        if (b.OwnerClanId != clanId) return ActionResult.Fail("Not your business.");
        if (!world.Characters.TryGetValue(characterId, out var c)) return ActionResult.Fail("Character not found.");
        if (c.AffiliationClanId != clanId) return ActionResult.Fail("Not a clan member.");
        if (!c.IsAlive) return ActionResult.Fail("That person is dead.");
        if (c.Realm >= EconomySim.Cultivation.CultivationRealm.NascentSoul)
            return ActionResult.Fail($"Nascent Soul+ cultivators do not manage mortal businesses.");
        // Note: age/stage validation happens in the UI's candidate filter. The action itself is permissive.

        // If this person already has a job, unassign first
        ClearJobAssignment(world, c);

        // If business already has a manager, demote them to Idle
        if (b.ManagerCharacterId is int oldId && world.Characters.TryGetValue(oldId, out var old))
        {
            old.Job = Job.Idle;
        }

        b.ManagerCharacterId = c.Id;
        c.Job = Job.Manager(b.Id);
        RelocateToBusiness(world, c, b);

        return ActionResult.Ok($"{c.FullName} now manages {b.Name}.");
    }

    public static ActionResult AssignWorker(GameWorld world, int clanId, int businessId, int characterId)
    {
        if (!world.Businesses.TryGetValue(businessId, out var b)) return ActionResult.Fail("Business not found.");
        if (b.OwnerClanId != clanId) return ActionResult.Fail("Not your business.");
        if (!world.Characters.TryGetValue(characterId, out var c)) return ActionResult.Fail("Character not found.");
        if (c.AffiliationClanId is null) return ActionResult.Fail("Worker has no clan.");
        if (!c.IsAlive) return ActionResult.Fail("That person is dead.");
        if (c.Realm >= EconomySim.Cultivation.CultivationRealm.NascentSoul)
            return ActionResult.Fail($"Nascent Soul+ cultivators do not labor at mortal businesses.");

        int cap = BusinessKinds.WorkerCap(b.Kind, b.Level);
        if (b.WorkerCharacterIds.Count >= cap) return ActionResult.Fail($"All {cap} worker slots are full.");
        if (b.ManagerCharacterId == c.Id) return ActionResult.Fail($"{c.FullName} is already the manager.");

        ClearJobAssignment(world, c);
        b.WorkerCharacterIds.Add(c.Id);
        c.Job = Job.Worker(b.Id);
        RelocateToBusiness(world, c, b);

        bool hired = c.AffiliationClanId != clanId;
        if (hired)
        {
            int wage = BusinessKinds.WageFor(b.Kind);
            return ActionResult.Ok($"{c.FullName} ({c.SurName}) hired at {b.Name} ({wage}s/mo).");
        }
        return ActionResult.Ok($"{c.FullName} now works at {b.Name}.");
    }

    public static ActionResult UnassignFromBusiness(GameWorld world, int characterId)
    {
        if (!world.Characters.TryGetValue(characterId, out var c)) return ActionResult.Fail("Character not found.");
        ClearJobAssignment(world, c);
        return ActionResult.Ok($"{c.FullName} is now idle.");
    }

    /// <summary>Removes the character from whatever business or settlement they were assigned to
    /// and sets job to Idle.</summary>
    public static void ClearJobAssignment(GameWorld world, Character c)
    {
        if (c.Job.Kind == JobKind.Idle) return;
        if (c.Job.BusinessId is int bid && world.Businesses.TryGetValue(bid, out var b))
        {
            if (b.ManagerCharacterId == c.Id) b.ManagerCharacterId = null;
            b.WorkerCharacterIds.Remove(c.Id);
        }
        if (c.Job.SettlementId is int sid && world.Settlements.TryGetValue(sid, out var s))
        {
            if (s.GovernorCharacterId == c.Id) s.GovernorCharacterId = null;
            s.WorkerCharacterIds.Remove(c.Id);
        }
        c.Job = Job.Idle;
    }

    /// <summary>Called when a business is being removed: every assigned member goes Idle.</summary>
    private static void EvictStaffOnBusinessRemoved(GameWorld world, Business b)
    {
        if (b.ManagerCharacterId is int mid && world.Characters.TryGetValue(mid, out var mgr))
            mgr.Job = Job.Idle;
        foreach (var wid in b.WorkerCharacterIds.ToList())
            if (world.Characters.TryGetValue(wid, out var w)) w.Job = Job.Idle;
        b.ManagerCharacterId = null;
        b.WorkerCharacterIds.Clear();
    }

    /// <summary>Moves the character to wherever the business actually is — but ONLY for family
    /// members. Cross-clan hired workers commute from home; their location stays at their family's
    /// tile so they consume food from there.</summary>
    private static void RelocateToBusiness(GameWorld world, Character c, Business b)
    {
        if (c.AffiliationClanId != b.OwnerClanId) return;
        int oldTileId = c.LocationTileId;
        int? oldSettlementId = c.LocationSettlementId;

        c.LocationTileId = b.LocationTileId;
        c.LocationSettlementId = b.LocationKind == BusinessLocationKind.LeasedSlot
            ? b.LocationSettlementId
            : null;

        world.UpdateLocation(c, oldSettlementId, c.LocationSettlementId, oldTileId, c.LocationTileId);
    }

    // ---------- Transport ----------

    public const int TransportSilverPerItemSameRegion = 5;
    public const int TransportSilverPerItemCrossRegion = 25;

    public static int TransportCost(GameWorld world, int fromTileId, int toTileId, int qty)
    {
        if (qty <= 0) return 0;
        if (fromTileId == toTileId) return 0;
        if (!world.Tiles.TryGetValue(fromTileId, out var fromT)) return 0;
        if (!world.Tiles.TryGetValue(toTileId, out var toT)) return 0;
        int perItem = fromT.RegionId == toT.RegionId
            ? TransportSilverPerItemSameRegion
            : TransportSilverPerItemCrossRegion;
        return perItem * qty;
    }

    public static ActionResult TransferBetweenTiles(GameWorld world, int clanId, int fromTileId, int toTileId, int itemDefId, int qty)
    {
        if (qty <= 0) return ActionResult.Fail("Quantity must be positive.");
        if (fromTileId == toTileId) return ActionResult.Fail("Source and destination are the same tile.");
        if (!world.Clans.TryGetValue(clanId, out var clan)) return ActionResult.Fail("Clan not found.");
        if (!world.ItemDefs.TryGetValue(itemDefId, out var def)) return ActionResult.Fail("Item not found.");
        if (!world.Tiles.ContainsKey(fromTileId) || !world.Tiles.ContainsKey(toTileId))
            return ActionResult.Fail("Bad tile id.");

        var fromInv = clan.GetOrCreateInventoryAt(fromTileId);
        if (fromInv.Of(itemDefId) < qty)
            return ActionResult.Fail($"Source has only {fromInv.Of(itemDefId)} {def.Name}.");

        int cost = TransportCost(world, fromTileId, toTileId, qty);
        if (cost > 0 && !TryChargeFee(world, clan, cost, out string err))
            return ActionResult.Fail(err);

        fromInv.TryRemove(itemDefId, qty);
        clan.GetOrCreateInventoryAt(toTileId).Add(itemDefId, qty);
        return ActionResult.Ok($"Moved {qty} {def.Name} ({cost} silver shipping).");
    }

    // ---------- Bills (RimWorld-style crafting queue) ----------

    public static ActionResult AddBill(GameWorld world, int clanId, int businessId, int recipeId)
    {
        if (!world.Businesses.TryGetValue(businessId, out var b)) return ActionResult.Fail("Business not found.");
        if (b.OwnerClanId != clanId) return ActionResult.Fail("Not your business.");
        if (!world.Recipes.TryGetValue(recipeId, out var recipe)) return ActionResult.Fail("Recipe not found.");
        if (recipe.ForBusiness != b.Kind) return ActionResult.Fail("Recipe doesn't match this business.");
        b.BillRecipeIds.Add(recipeId);
        return ActionResult.Ok($"Added bill: {recipe.Name}");
    }

    public static ActionResult RemoveBill(GameWorld world, int clanId, int businessId, int billIndex)
    {
        if (!world.Businesses.TryGetValue(businessId, out var b)) return ActionResult.Fail("Business not found.");
        if (b.OwnerClanId != clanId) return ActionResult.Fail("Not your business.");
        if (billIndex < 0 || billIndex >= b.BillRecipeIds.Count) return ActionResult.Fail("Bad bill index.");
        b.BillRecipeIds.RemoveAt(billIndex);
        return ActionResult.Ok("Bill removed.");
    }

    public static ActionResult MoveBill(GameWorld world, int clanId, int businessId, int fromIndex, int delta)
    {
        if (!world.Businesses.TryGetValue(businessId, out var b)) return ActionResult.Fail("Business not found.");
        if (b.OwnerClanId != clanId) return ActionResult.Fail("Not your business.");
        int newIndex = fromIndex + delta;
        if (newIndex < 0 || newIndex >= b.BillRecipeIds.Count) return ActionResult.Fail("Out of range.");
        int id = b.BillRecipeIds[fromIndex];
        b.BillRecipeIds.RemoveAt(fromIndex);
        b.BillRecipeIds.Insert(newIndex, id);
        return ActionResult.Ok("");
    }

    public static ActionResult ClaimTile(GameWorld world, int clanId, int tileId, int silverCost = 150)
    {
        if (!world.Clans.TryGetValue(clanId, out var clan)) return ActionResult.Fail("Clan not found.");
        if (!world.Tiles.TryGetValue(tileId, out var tile)) return ActionResult.Fail("Tile not found.");
        if (tile.OwnerClanId is not null) return ActionResult.Fail("Tile is already owned.");
        if (tile.SettlementIds.Count > 0) return ActionResult.Fail("Tile contains settlements; cannot claim raw land here.");

        if (!TryChargeFee(world, clan, silverCost, out string err))
            return ActionResult.Fail(err);

        tile.OwnerClanId = clan.Id;
        clan.OwnedTileIds.Add(tile.Id);
        clan.AdjustReputation(tile.RegionId, +5);
        return ActionResult.Ok($"Claimed tile #{tile.Id} for {silverCost} silver.");
    }

    private static bool TryDebitSilver(GameWorld world, Clan clan, int amount, out string err)
    {
        err = "";
        if (amount <= 0) return true;
        int remaining = amount;
        foreach (var (tileId, inv) in clan.InventoriesByTile)
        {
            int have = inv.Of(world.Core.Silver);
            int take = Math.Min(have, remaining);
            if (take > 0) { inv.TryRemove(world.Core.Silver, take); remaining -= take; }
            if (remaining == 0) return true;
        }
        if (remaining > 0)
        {
            int paid = amount - remaining;
            // Refund what we already deducted to keep the transaction atomic.
            if (paid > 0)
            {
                var anyInv = clan.InventoriesByTile.Values.FirstOrDefault() ?? clan.GetOrCreateInventoryAt(0);
                anyInv.Add(world.Core.Silver, paid);
            }
            err = $"Not enough silver. Need {amount}, have {amount - remaining}.";
            return false;
        }
        return true;
    }

    /// <summary>Charges a fee (build cost, claim cost, lease, transport, upgrade) by debiting the
    /// payer and REDISTRIBUTING the silver to the local economy. When a settlement context is
    /// passed, the fee splits equally across every other clan with members IN that settlement —
    /// modeling that local laborers, suppliers, and tradesmen who benefit from the work are
    /// physically there. With no settlement context (tile-based / transport / claim fees), one
    /// random clan in the payer's region receives the whole amount. Keeps silver conserved.</summary>
    private static bool TryChargeFee(GameWorld world, Clan payer, int amount, out string err, int? settlementContext = null)
    {
        if (!TryDebitSilver(world, payer, amount, out err)) return false;
        if (amount <= 0) return true;
        // Only the build/claim/upgrade fee path increments PaidAsFee. The wage and rent paths
        // (called via DistributeFeeToNeighbors directly) have their own dedicated counters
        // (CumulativeWagesPaidSilver, CumulativeRentPaid) so we don't double-count here.
        payer.CumulativeSilverPaidAsFee += amount;
        RedistributeFee(world, payer, amount, settlementContext);
        return true;
    }

    public static void DistributeFeeToNeighbors(GameWorld world, Clan payer, int amount, int? settlementContext = null) =>
        RedistributeFee(world, payer, amount, settlementContext);

    private static void RedistributeFee(GameWorld world, Clan payer, int amount, int? settlementContext = null)
    {
        if (amount <= 0) return;

        // Path 1 — settlement-local distribution. Collect distinct clan IDs from characters
        // currently in this settlement, excluding the payer and dissolved clans. Split equally.
        if (settlementContext is int sid)
        {
            var seen = new HashSet<int>();
            var recipients = new List<Clan>();
            foreach (var ch in world.CharactersIn(sid))
            {
                if (ch.AffiliationClanId is not int cid) continue;
                if (cid == payer.Id) continue;
                if (!seen.Add(cid)) continue;
                if (!world.Clans.TryGetValue(cid, out var c)) continue;
                if (c.DissolvedDay.HasValue) continue;
                recipients.Add(c);
            }
            if (recipients.Count > 0)
            {
                int share = amount / recipients.Count;
                int remainder = amount % recipients.Count;
                for (int i = 0; i < recipients.Count; i++)
                {
                    var r = recipients[i];
                    int give = share + (i < remainder ? 1 : 0);
                    if (give <= 0) continue;
                    int dropTile = world.Settlements.TryGetValue(sid, out var sett) ? sett.TileId : 0;
                    r.GetOrCreateInventoryAt(dropTile).Add(world.Core.Silver, give);
                    r.CumulativeSilverFromFeeShare += give;
                }
                return;
            }
        }

        // Path 2 — regional random fallback. No clan was in the settlement (or no context given).
        // Find payer's region, collect all living non-payer clans whose anchor is there, pick one
        // pseudo-randomly via hash(payerId, amount). Deterministic but varies across fees so the
        // same neighbor isn't always the lucky recipient.
        int? payerRegionId = null;
        if (payer.OwnedTileIds.Count > 0 && world.Tiles.TryGetValue(payer.OwnedTileIds.First(), out var t))
            payerRegionId = t.RegionId;
        else
        {
            var anyMember = world.CharactersOf(payer.Id).FirstOrDefault(m => m.IsAlive);
            if (anyMember is not null && world.Tiles.TryGetValue(anyMember.LocationTileId, out var mt))
                payerRegionId = mt.RegionId;
        }

        var regionPool = new List<Clan>();
        if (payerRegionId is int rid)
        {
            foreach (var c in world.Clans.Values)
            {
                if (c.Id == payer.Id || c.DissolvedDay.HasValue) continue;
                var anchor = world.CharactersOf(c.Id).FirstOrDefault(m => m.IsAlive);
                if (anchor is null) continue;
                if (!world.Tiles.TryGetValue(anchor.LocationTileId, out var ct)) continue;
                if (ct.RegionId == rid) regionPool.Add(c);
            }
        }
        // World fallback if the region is empty of other clans
        if (regionPool.Count == 0)
        {
            foreach (var c in world.Clans.Values)
            {
                if (c.Id == payer.Id || c.DissolvedDay.HasValue) continue;
                if (!world.CharactersOf(c.Id).Any(m => m.IsAlive)) continue;
                regionPool.Add(c);
                if (regionPool.Count >= 16) break;   // cap pool for hash-pick performance
            }
        }
        if (regionPool.Count == 0)
        {
            // Truly nobody alive but payer — refund to keep silver conserved.
            var refundInv = payer.InventoriesByTile.Values.FirstOrDefault() ?? payer.GetOrCreateInventoryAt(0);
            refundInv.Add(world.Core.Silver, amount);
            return;
        }
        int pickIdx = (HashCode.Combine(payer.Id, amount) & 0x7FFFFFFF) % regionPool.Count;
        var winner = regionPool[pickIdx];
        var winnerAnchor = world.CharactersOf(winner.Id).First(m => m.IsAlive);
        winner.GetOrCreateInventoryAt(winnerAnchor.LocationTileId).Add(world.Core.Silver, amount);
        winner.CumulativeSilverFromFeeShare += amount;
    }

    private static void CreditSilver(GameWorld world, Clan clan, int tileId, int amount)
    {
        if (amount <= 0) return;
        clan.GetOrCreateInventoryAt(tileId).Add(world.Core.Silver, amount);
    }
}
