using EconomySim.Core;
using EconomySim.Economy;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Monthly tick. A business produces only if it has a living manager. Worker count adds to output.
///
/// Settlements are treated as another kind of "business event" here — same monthly handler, same
/// cycle. After each tick of all businesses we run the settlement tick: owned settlements collect
/// taxes from cross-clan tenant businesses, then pay governor + worker wages from the owner's
/// silver. Putting it here keeps tax revenue collected from THIS month's earnings (businesses
/// produced silver first, then settlements skim their cut) without needing a separate system.
/// </summary>
public sealed class BusinessSystem : ISimulationSystem, ITimedSystem
{
    public string PerfPrefix => "biz";

    private const double ManagerBaseOutputMultiplier = 1.0;
    // Diminishing returns on labor: each extra worker adds less than the last (sqrt curve).
    // Linear scaling caused exponential output (50 workers → 13.5x) that drove a boom-bust
    // pop cycle. With sqrt: 2 workers → 1.7x, 10 → 2.6x, 50 → 4.5x, 100 → 6.0x.
    private const double PerWorkerBonus = 0.5;

    // Settlement economics — owners collect this from each cross-clan tenant biz, and pay
    // these wages to assigned staff every month. Tuned so that a fully-leased Town (4 slots)
    // earns roughly enough tax to pay 1 governor + 2 workers (~25s/mo cost vs 30-40s revenue).
    public const int TaxPerTenantBusinessSilver = 10;
    public const int GovernorWageSilver = 15;
    public const int SettlementWorkerWageSilver = 5;

    /// <summary>Base monthly transport capacity per caravan, in weight units. A managed Caravan
    /// biz at level 1 with no workers contributes this much; manager + workers + level multiply
    /// it the same way other businesses scale (managerMul × (1 + sqrt(workers) × 0.5) × level).</summary>
    public const int CaravanBaseWeightPerMonth = 2000;

    /// <summary>Sum of all this clan's currently-active Caravan businesses' monthly capacity,
    /// each scaled by manager/worker/level the same way production is scaled. Reports the total
    /// weight the clan can move from any tile inv into its Storefront listings this month.</summary>
    public static int ClanMonthlyCaravanCapacity(GameWorld world, Clans.Clan clan)
    {
        int total = 0;
        foreach (var b in world.BusinessesOf(clan.Id))
        {
            if (b.Kind != BusinessKind.Caravan || !b.Active) continue;
            bool managerAlive = b.ManagerCharacterId is int mid
                && world.Characters.TryGetValue(mid, out var mgr) && mgr.IsAlive;
            double leadershipMul = managerAlive ? 1.0 : (b.WorkerCharacterIds.Count > 0 ? 0.5 : 0.0);
            if (leadershipMul == 0) continue;
            int workerCount = b.WorkerCharacterIds.Count;
            double workerMul = 1.0 + Math.Sqrt(workerCount) * 0.5;
            int level = Math.Max(1, b.Level);
            // Level-scaling for capacity is now superlinear: each level multiplies capacity by
            // 2× (so a level-5 caravan has 16× capacity vs level 1). Owners can pay UpgradeCost
            // silver to bump level, dramatically increasing throughput. Was linear in level —
            // upgrades barely mattered. Now upgrading is a major lever.
            double levelMul = Math.Pow(2.0, level - 1);
            total += (int)(CaravanBaseWeightPerMonth * leadershipMul * workerMul * levelMul);
        }
        return total;
    }

    private int _lastTickedMonthIndex = int.MinValue;

    /// <summary>Per-sub-phase timing for the business + settlement passes. Same shape as the
    /// other systems' PhaseTimingsMs — accumulated across whole run, dumped by the test rig.</summary>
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
        int monthsElapsed = month - _lastTickedMonthIndex;
        _lastTickedMonthIndex = month;

        // Two-pass business tick. OwnedTile bizes (Farms, Weavers, Mines, etc.) only mutate
        // their own clan's inventory + already-deferred cross-clan wage credits, so they're safe
        // to run in parallel grouped by owner clan. LeasedSlot bizes (Storefront/TradingPost/
        // AlchemyShop) pay rent which fans out via DistributeFeeToNeighbors and mutates up to
        // ~4 other clans' inventories — that's a cross-clan race we can't easily defer (the
        // recipient selection is itself stateful), so those run sequentially after.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var tileBizByOwner = new Dictionary<int, List<Business>>();
        var leasedBizes = new List<Business>();
        foreach (var b in world.Businesses.Values)
        {
            if (b.LocationKind == BusinessLocationKind.OwnedTile)
            {
                if (!tileBizByOwner.TryGetValue(b.OwnerClanId, out var list))
                    tileBizByOwner[b.OwnerClanId] = list = new List<Business>();
                list.Add(b);
            }
            else
            {
                leasedBizes.Add(b);
            }
        }
        var deferredWageCredits = new System.Collections.Concurrent.ConcurrentBag<WageCredit>();
        System.Threading.Tasks.Parallel.ForEach(tileBizByOwner.Values, group =>
        {
            var localDeferred = new List<WageCredit>();
            foreach (var b in group)
            {
                for (int m = 0; m < monthsElapsed; m++)
                {
                    TickBusinessOnce(world, b, localDeferred);
                }
            }
            foreach (var d in localDeferred) deferredWageCredits.Add(d);
        });
        // Sequential apply — credit cross-clan worker inventories with deferred wages.
        foreach (var d in deferredWageCredits)
        {
            if (!world.Clans.TryGetValue(d.WorkerClanId, out var wc)) continue;
            wc.GetOrCreateInventoryAt(d.TileId).Add(world.Core.Silver, d.Amount);
            wc.CumulativeWageIncomeSilver += d.Amount;
        }
        // Sequential leased-slot pass — rent redistribution touches neighbor clan inventories.
        foreach (var b in leasedBizes)
        {
            for (int m = 0; m < monthsElapsed; m++)
            {
                TickBusinessOnce(world, b, deferredCredits: null);
            }
        }
        Record("Businesses (production + rent + wages)", sw);

        // Settlements are just another kind of business event in this handler. Tax collection +
        // payroll happen after business production so taxes come out of THIS month's earnings.
        // NOTE: tried parallelizing this per-settlement — at 100y/30-region scale only 10-30
        // settlements are owned, so the per-task work is too small to amortize Parallel.ForEach
        // overhead. Lock contention on DistributeFeeToNeighbors's cross-clan inv writes also
        // hurts. Kept sequential. If profiling at huge late-game scale (many more owned
        // settlements per tick) shows this dominating, revisit with a gate threshold.
        sw.Restart();
        foreach (var s in world.Settlements.Values.ToList())
        {
            for (int m = 0; m < monthsElapsed; m++)
            {
                TickSettlementOnce(world, s);
            }
        }
        Record("Settlements (tax + payroll)", sw);
    }

    /// <summary>Monthly food demand for a settlement's urban pop (beyond foraging). Bought from
    /// the local market with the owner's silver; food flows into the settlement's ForagePool.
    /// Creates structural demand: settlements with owners actively pay producers for grain,
    /// pulling silver out of settlement-owner pockets and into market sellers' clans. This is
    /// the mechanism that turns settlement ownership into a real ongoing cost (vs pure
    /// income from taxes + mining).</summary>
    /// <summary>Monthly urban food demand. Sized so the cost roughly balances tax revenue +
    /// SilverMine income at a fully-staffed settlement, keeping ownership marginally profitable
    /// (vs the original 50/150/400 which made every settlement a heavy net-loss).</summary>
    private static int UrbanFoodDemand(SettlementKind k) => k switch
    {
        SettlementKind.City => 80,
        SettlementKind.Town => 30,
        _ => 10,
    };

    private static void TickSettlementOnce(GameWorld world, Settlement s)
    {
        if (s.OwnerClanId is not int ownerId) return;
        if (!world.Clans.TryGetValue(ownerId, out var owner) || owner.DissolvedDay.HasValue) return;

        // ── URBAN FOOD CONSUMPTION ──
        // Settlement owner buys food from local market for the urban populace. Bought food
        // is moved into the ForagePool, replenishing it beyond natural regen. The silver flows
        // from owner clan → market sellers, creating real demand for grain producers.
        // Only buy if forage pool isn't already topped up — no point hoarding past capacity.
        int desired = UrbanFoodDemand(s.Kind);
        int poolHeadroom = Math.Max(0, s.ForageCapacity - s.ForagePool);
        int foodWanted = Math.Min(desired, poolHeadroom);
        if (foodWanted > 0)
        {
            var quote = s.Market.GetOrInit(world.Core.Food, world.ItemDefs[world.Core.Food].BasePrice);
            int currentPrice = Math.Max(1, quote.CurrentPrice);
            int silver = owner.TotalCash(world.Core.Silver, world.Core.Gold);
            int affordableQty = silver / currentPrice;
            int available = s.Market.AvailableQty(world.Core.Food);
            int qty = Math.Min(foodWanted, Math.Min(available, affordableQty));
            if (qty > 0)
            {
                int maxPrice = currentPrice * 2;
                var r = PlayerActions.BuyFromMarket(world, ownerId, s.Id, world.Core.Food, qty, maxPrice);
                if (r.Success)
                {
                    // Move purchased food from owner inventory → settlement ForagePool. Foragers
                    // in the settlement will draw from this pool just like the natural regen.
                    int actualBought = Math.Min(qty, owner.TotalOf(world.Core.Food));
                    owner.TryConsumeAggregate(world.Core.Food, actualBought);
                    s.ForagePool = Math.Min(s.ForageCapacity, s.ForagePool + actualBought);
                }
            }
        }

        // Collect taxes from every CROSS-CLAN tenant business in this settlement. The owner's
        // OWN businesses are SKIPPED — taxing yourself moves silver from one pocket to the other
        // (a net wash) and merely inflated both the paid and received counters, making
        // settlement-heavy clans look like they paid as much tax as they collected. Tax is
        // external income only now.
        // Use the indexed lookup — previously scanned all ~3400 bizes per owned settlement
        // (O(B × S_owned) per tick) to find ~30-50 relevant ones. BusinessesAtSettlement
        // includes any tile-biz on the same tile (e.g. owner-built SilverMine), so we keep
        // the LocationSettlementId == s.Id check to match the original tax-base behavior.
        foreach (var b in world.BusinessesAtSettlement(s.Id))
        {
            if (b.LocationSettlementId != s.Id) continue;
            if (b.OwnerClanId == ownerId) continue;  // don't tax your own businesses — self-tax is a wash
            if (!world.Clans.TryGetValue(b.OwnerClanId, out var tenant) || tenant.DissolvedDay.HasValue) continue;
            int collected = PlayerActions.CollectFee(world, tenant, owner, TaxPerTenantBusinessSilver, s.TileId);
            owner.CumulativeTaxRevenueSilver += collected;
            tenant.CumulativeTaxPaidSilver += collected;
        }

        // Pay governor wage out of owner's silver. If governor is a family member, free labor
        // (matches business workers' "AffiliationClanId == OwnerClanId → unpaid" rule). If
        // they can't afford an outside hire, the governor is fired.
        if (s.GovernorCharacterId is int govId)
        {
            if (!world.Characters.TryGetValue(govId, out var gov) || !gov.IsAlive)
            {
                s.GovernorCharacterId = null;
            }
            else if (gov.AffiliationClanId == owner.Id)
            {
                // Family governor — works for the clan, no wage flow.
            }
            else if (TryPaySettlementWage(world, owner, GovernorWageSilver, s.Id))
            {
                owner.CumulativeWagesPaidSilver += GovernorWageSilver;
            }
            else
            {
                gov.Job = Job.Idle;
                s.GovernorCharacterId = null;
            }
        }

        // Pay each settlement worker. Iterate snapshot so we can prune fired workers.
        // Same family-worker-unpaid rule applies — own-clan workers serve free.
        foreach (var workerId in s.WorkerCharacterIds.ToList())
        {
            if (!world.Characters.TryGetValue(workerId, out var w) || !w.IsAlive)
            {
                s.WorkerCharacterIds.Remove(workerId);
                continue;
            }
            if (w.AffiliationClanId == owner.Id)
            {
                // Family worker — no wage flow.
            }
            else if (TryPaySettlementWage(world, owner, SettlementWorkerWageSilver, s.Id))
            {
                owner.CumulativeWagesPaidSilver += SettlementWorkerWageSilver;
            }
            else
            {
                w.Job = Job.Idle;
                s.WorkerCharacterIds.Remove(workerId);
            }
        }
    }

    private static bool TryPaySettlementWage(GameWorld world, Clans.Clan owner, int wage, int settlementId)
    {
        if (owner.TotalOf(world.Core.Silver) < wage) return false;
        owner.TryConsumeAggregate(world.Core.Silver, wage);
        // Wage flows to clans IN this settlement (with regional random fallback). Silver stays conserved.
        PlayerActions.DistributeFeeToNeighbors(world, owner, wage, settlementContext: settlementId);
        return true;
    }

    /// <summary>Cross-clan wage payment deferred from the parallel business tick. Owner clan's
    /// silver is already deducted; the worker clan's credit must be applied sequentially after
    /// the parallel phase since two threads ticking different clans could both add to the same
    /// worker clan's inventory.</summary>
    private readonly record struct WageCredit(int WorkerClanId, int TileId, int Amount);

    private void TickBusinessOnce(GameWorld world, Business b, List<WageCredit>? deferredCredits = null)
    {
        if (!b.Active) return;
        if (!world.Clans.TryGetValue(b.OwnerClanId, out var clan)) return;
        if (!world.Tiles.TryGetValue(b.LocationTileId, out var tile)) return;

        // Basic businesses (farms, weavers, shops, mines, caravans) auto-produce from local
        // MortalPop in the abstracted-mortals model. No named manager/worker required — the
        // assumption is that any reasonably populated settlement (5+ MortalPop adults) has
        // enough mortal labor to staff a farm or weaver. Production scales with biz level only.
        // Specialized businesses (Alchemy, HerbGarden, SpiritFarm) still need cultivator
        // workers because the work requires qi/affinity skills no mortal has.
        double leadershipMul;
        if (!EconomySim.Economy.BusinessKinds.RequiresCultivatorWorkforce(b.Kind))
        {
            // Find local mortal workforce. Tile-based biz looks at the tile's settlement (if any);
            // settlement-leased biz looks at the host settlement. Need at least the worker cap's
            // worth of MortalPop adults at the settlement to run at full output.
            int? settIdForPop = b.LocationKind == BusinessLocationKind.LeasedSlot
                ? b.LocationSettlementId
                : (world.Tiles.TryGetValue(b.LocationTileId, out var t)
                    && t.SettlementIds.Count > 0 ? t.SettlementIds[0] : (int?)null);
            int settMortalAdults = 0;
            if (settIdForPop is int sid && world.Settlements.TryGetValue(sid, out var settForPop))
            {
                if (settForPop.MortalPopByClan.TryGetValue(b.OwnerClanId, out var ownerPop))
                    settMortalAdults += ownerPop.Adult + ownerPop.Adolescent / 2;
            }
            // Fallback: clan-wide MortalPop if no settlement-level data (tile-only biz without
            // a settlement nearby — caravans, lumber camps, etc.).
            if (settMortalAdults == 0)
                settMortalAdults = clan.MortalPop.Adult + clan.MortalPop.Adolescent / 2;
            int neededAdults = BusinessKinds.WorkerCap(b.Kind, b.Level);
            // Labor SCALES UP beyond rated capacity. A Farm in a populated settlement uses
            // more hands and produces proportionally more food. Capped at 30× so a single
            // megabusiness can absorb a dense settlement's labor without us needing 30+ small
            // farms. Bumped 10× → 30× alongside the 3× base output bump to enable 100M-mortal
            // pop targets: world food ceiling now ~12M/month → ~108M/month at full scale.
            const double MaxLaborScaling = 30.0;
            double laborFraction = neededAdults > 0
                ? System.Math.Min((double)settMortalAdults / neededAdults, MaxLaborScaling)
                : 0;
            if (laborFraction <= 0) return;
            // Roll the implied worker bonus into the leadership multiplier so the downstream
            // formula (`multiplier = (1.0 + WorkerCharacterIds.Count * 0.5) * leadershipMul`)
            // produces the right final value. WorkerCharacterIds.Count is 0 for basic biz,
            // so this is the only path that contributes the worker bonus for them.
            leadershipMul = (ManagerBaseOutputMultiplier + neededAdults * PerWorkerBonus) * laborFraction;
        }
        else
        {
            // Cultivator-required biz: original manager/worker gating applies.
            bool managerAlive = b.ManagerCharacterId is int mid
                && world.Characters.TryGetValue(mid, out var mgr)
                && mgr.IsAlive;
            if (managerAlive)
            {
                leadershipMul = 1.0;
            }
            else
            {
                if (b.WorkerCharacterIds.Count == 0) return; // no leader AND no labor → idle
                leadershipMul = 0.5;
            }
        }

        // Prune dead workers (defensive; CharacterDeath.Process also cleans up)
        b.WorkerCharacterIds.RemoveAll(wid =>
            !world.Characters.TryGetValue(wid, out var w) || !w.IsAlive);

        // Pay wages to hired (cross-clan) workers FIRST. If owner can't afford the full wage
        // bill, production stalls this month (workers stay employed, hoping for better days).
        // Cross-clan credits are deferred (when called from the parallel phase) to avoid races.
        if (!PayWages(world, b, clan, deferredCredits)) return;

        double multiplier = (ManagerBaseOutputMultiplier + b.WorkerCharacterIds.Count * PerWorkerBonus)
            * leadershipMul;
        var clanInv = clan.GetOrCreateInventoryAt(tile.Id);

        if (b.LocationKind == BusinessLocationKind.OwnedTile)
        {
            TickTileBusiness(world, b, tile, clan, clanInv, multiplier);
        }
        else
        {
            TickSettlementBusiness(world, b, clan, clanInv, multiplier);
        }
    }

    // ── Production throttle (Lever 1) ────────────────────────────────────────────
    // Farms/weavers produce UNCONDITIONALLY today — a single L1 Farm makes ~144k food/mo regardless of
    // how much the clan already holds, which outruns the 10%/yr decay and piles food to ~6,630× need.
    // Cap output at a stock TARGET = monthly need × N months. The target sits ABOVE the sell trigger
    // (food sells >24mo) so a sellable surplus still flows to market; it just stops the absurd multiples.
    // Scoped to FOOD + CLOTH (the bulk-hoarded goods); herbs/pills are cultivation-gated, lower-volume,
    // left unthrottled for now. Tunable.
    private const int FoodTargetMonths = 36;    // ~3yr buffer; sell trigger 24mo → ~12mo surplus flows out
    private const int ClothTargetMonths = 12;

    /// <summary>Clamp a proposed production amount so the clan's total stock of the item won't exceed
    /// monthlyNeed × targetMonths. Returns 0 once at/over target (the producer idles this tick).</summary>
    private static int ThrottleToTarget(GameWorld world, Clans.Clan clan, int itemDefId, int proposed, int targetMonths)
    {
        if (proposed <= 0) return proposed;
        long monthlyNeed = clan.MortalPop.Total + world.CharactersOf(clan.Id).Count;   // eaters/wearers
        long target = System.Math.Max(1, monthlyNeed) * targetMonths;
        long have = clan.TotalOf(itemDefId);
        if (have >= target) return 0;
        long room = target - have;
        return room < proposed ? (int)room : proposed;
    }

    private void TickTileBusiness(GameWorld world, Business b, Tile tile, Clans.Clan clan, Inventory clanInv, double mul)
    {
        int level = Math.Max(1, b.Level);
        int Scale(int baseAmount) => Math.Max(0, (int)Math.Round(baseAmount * mul * level));

        switch (b.Kind)
        {
            case BusinessKind.Mine:
            {
                var vein = tile.Nodes.FirstOrDefault(n => n.Kind == ResourceNodeKind.OreVein);
                if (vein is null || vein.Stock <= 0) return;
                int take = Math.Min(vein.Stock, Scale(10));
                vein.Stock -= take;
                clanInv.Add(vein.ProducedItemDefId, take);
                break;
            }
            case BusinessKind.HerbGarden:
                clanInv.Add(world.Core.CommonHerb, Scale(24));
                break;
            case BusinessKind.LumberCamp:
            {
                var stand = tile.Nodes.FirstOrDefault(n => n.Kind == ResourceNodeKind.TimberStand);
                int produced = 0;
                if (stand is not null && stand.Stock > 0)
                {
                    int take = Math.Min(stand.Stock, Scale(20));
                    stand.Stock -= take;
                    produced += take;
                }
                produced += Scale(8);
                clanInv.Add(world.Core.Timber, produced);
                break;
            }
            case BusinessKind.Farm:
                // REVERTED to 2400. A 10× cut crashed the population ~12-15× (62M → 4M): fertility is
                // per-clan foodMonths = clan's own food ÷ its own mouths, so cutting each farm's output
                // starved GROWTH (not via famine — avgHunger stayed 0 — but via Sentiment→fertility).
                // "Small numerous farms" must come from clans BUILDING many, never from shrinking each.
                // LEVER 1: throttle so a clan doesn't pile food past ~FoodTargetMonths of need.
                clanInv.Add(world.Core.Food, ThrottleToTarget(world, clan, world.Core.Food, Scale(2400), FoodTargetMonths));
                break;
            case BusinessKind.Quarry:
                clanInv.Add(world.Core.Timber, Scale(12));
                break;
            case BusinessKind.SpiritFarm:
            {
                // Output matched to Weaver (6/mo base) — SpiritFarm is expensive (300s build,
                // node-locked), so its yield should reward that investment. Still capped by node
                // Stock so a high-output farm on a low-regen field drains the field.
                var field = tile.Nodes.FirstOrDefault(n => n.Kind == ResourceNodeKind.SpiritHerbField);
                if (field is null || field.Stock <= 0) return;
                int take = Math.Min(field.Stock, Scale(6));
                field.Stock -= take;
                clanInv.Add(field.ProducedItemDefId, take);
                break;
            }
            case BusinessKind.Weaver:
                // Per-weaver output CUT ~10× (36 → 4), same as farms — smaller, cheaper, more numerous
                // weavers (one manager per tile covers them all). The 30× labor scaling stays.
                // LEVER 1: throttle to ~ClothTargetMonths of need.
                clanInv.Add(world.Core.Cloth, ThrottleToTarget(world, clan, world.Core.Cloth, Scale(4), ClothTargetMonths));
                break;
            case BusinessKind.SilverMine:
            {
                // The ONE silver faucet in the economy. Slow, deliberate trickle so the world
                // silver supply grows only when clans invest in mines. Bumped 15 → 30/month
                // to keep the silver economy liquid in the 5×-pop world.
                int minted = Scale(30);
                clanInv.Add(world.Core.Silver, minted);
                clan.CumulativeSilverMinedSilver += minted;
                break;
            }
            case BusinessKind.Caravan:
                // Caravan businesses are pure transport — no item production. Their "output" is
                // the monthly transport capacity their owner clan gets to use. That capacity is
                // applied by NpcFamilyAiSystem (caravan tick) in a later phase. For now they
                // just exist as a buildable kind so worldgen + tests can stage the supply chain.
                break;
        }
    }

    private void TickSettlementBusiness(GameWorld world, Business b, Clans.Clan clan, Inventory clanInv, double mul)
    {
        _ = clanInv; _ = mul; // kept in signature for symmetry with TickTileBusiness call site
        // Try rent first. Owner debited; rent redistributed to nearby clans (silver-conserving
        // since this is just money flowing to landlords/locals, not minted from thin air).
        if (b.MonthlyRent > 0)
        {
            int rentRemaining = b.MonthlyRent;
            foreach (var inv in clan.InventoriesByTile.Values)
            {
                int have = inv.Of(world.Core.Silver);
                int take = Math.Min(have, rentRemaining);
                if (take > 0) { inv.TryRemove(world.Core.Silver, take); rentRemaining -= take; }
                if (rentRemaining == 0) break;
            }
            if (rentRemaining > 0) return;
            int rentPaid = b.MonthlyRent - rentRemaining;
            clan.CumulativeRentPaid += rentPaid;

            // Settlement owner gets a GUARANTEED 1/2 stake; the remaining 1/2 fans out to
            // region neighbors. Originally 1/4 — bumped because mega-empire owners were
            // leaking 75% of their own businesses' rent to neighbors, leaving the treasury
            // chronically broke even when they ran 800+ businesses.
            if (b.LocationSettlementId is int sidR
                && world.Settlements.TryGetValue(sidR, out var settForRent)
                && settForRent.OwnerClanId is int ownerIdR
                && world.Clans.TryGetValue(ownerIdR, out var rentOwner)
                && !rentOwner.DissolvedDay.HasValue)
            {
                int ownerShare = rentPaid / 2;
                int neighborShare = rentPaid - ownerShare;
                if (ownerShare > 0)
                {
                    rentOwner.GetOrCreateInventoryAt(settForRent.TileId).Add(world.Core.Silver, ownerShare);
                    rentOwner.CumulativeRentReceived += ownerShare;
                }
                if (neighborShare > 0)
                    PlayerActions.DistributeFeeToNeighbors(world, clan, neighborShare, settlementContext: b.LocationSettlementId);
            }
            else
            {
                // No identifiable owner (orphaned biz?) — fall back to full neighbor redistribution.
                PlayerActions.DistributeFeeToNeighbors(world, clan, rentPaid, settlementContext: b.LocationSettlementId);
            }
        }

        // SILVER MINT REMOVED (Phase 1 of the conservation rework). Settlement businesses
        // (Storefront/TradingPost/AlchemyShop) used to generate silver as abstract "revenue"
        // every month — unbounded printing. Under the new model they earn silver by SELLING.
        //
        // AlchemyShop still produces a tangible product, just not silver: it converts inputs
        // into fungible MortalPill output. Owner's inventory at the settlement's tile gets the
        // pills, then DecideTrade can list them and Caravan capacity moves them to market.
        if (b.Kind == BusinessKind.AlchemyShop)
        {
            // Need a manager to operate. Workers + level scale output, same shape as tile biz.
            bool mgrAlive = b.ManagerCharacterId is int mid
                && world.Characters.TryGetValue(mid, out var mgr) && mgr.IsAlive;
            if (!mgrAlive) return;
            // Recipe: 1 CommonHerb → 2 pills (was 1:1, briefly 1:5 which over-corrected and
            // killed cherb demand entirely). 1:2 halves alchemist feedstock cost while keeping
            // meaningful cherb consumption for the herb-exporter regions. Base 10 pills/month.
            int level = Math.Max(1, b.Level);
            double workerMul = 1.0 + Math.Sqrt(b.WorkerCharacterIds.Count) * 0.5;
            int baseOut = 10;
            int desiredPills = (int)Math.Round(baseOut * workerMul * level);
            int herbsAvail = clan.TotalOf(world.Core.CommonHerb);
            const int PillsPerHerb = 2;
            int herbsToUse = Math.Min(herbsAvail, (desiredPills + PillsPerHerb - 1) / PillsPerHerb);
            int actualPills = Math.Min(desiredPills, herbsToUse * PillsPerHerb);
            if (actualPills <= 0) return;
            clan.TryConsumeAggregate(world.Core.CommonHerb, herbsToUse);
            // Deposit pills at the shop's tile (b.LocationTileId = settlement's tile).
            clan.GetOrCreateInventoryAt(b.LocationTileId).Add(world.Core.MortalPill, actualPills);
        }
    }

    private static int MonthIndex(InGameDate d) => d.Year * InGameDate.MonthsPerYear + (d.Month - 1);

    /// <summary>Pays each cross-clan (hired) worker their monthly wage from the owner's silver.
    /// Returns false if the owner can't afford the full bill — in that case nothing is paid and
    /// the caller stalls production for the month.</summary>
    private static bool PayWages(GameWorld world, Business b, Clans.Clan owner, List<WageCredit>? deferredCredits = null)
    {
        int wage = BusinessKinds.WageFor(b.Kind);
        var hiredWorkers = new List<Characters.Character>();
        foreach (var wid in b.WorkerCharacterIds)
        {
            if (!world.Characters.TryGetValue(wid, out var w)) continue;
            if (!w.IsAlive) continue;
            if (w.AffiliationClanId == b.OwnerClanId) continue; // family worker, unpaid
            hiredWorkers.Add(w);
        }
        if (hiredWorkers.Count == 0) return true;
        int totalWages = hiredWorkers.Count * wage;
        if (owner.TotalOf(world.Core.Silver) < totalWages) return false;

        foreach (var w in hiredWorkers)
        {
            owner.TryConsumeAggregate(world.Core.Silver, wage);
            owner.CumulativeBusinessWagesPaidSilver += wage;
            if (w.AffiliationClanId is int wcid)
            {
                if (deferredCredits is not null)
                {
                    // Parallel context — defer the worker-clan inventory credit to the apply phase
                    // so we don't race with another thread mutating the same worker clan's inv.
                    deferredCredits.Add(new WageCredit(wcid, w.LocationTileId, wage));
                }
                else if (world.Clans.TryGetValue(wcid, out var wc))
                {
                    // Sequential context — apply inline as before.
                    wc.GetOrCreateInventoryAt(w.LocationTileId).Add(world.Core.Silver, wage);
                    wc.CumulativeWageIncomeSilver += wage;
                }
            }
        }
        return true;
    }
}
