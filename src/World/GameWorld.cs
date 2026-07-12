using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Cultivation;
using EconomySim.Economy;
using EconomySim.Sim;

namespace EconomySim.World;

public sealed class GameWorld
{
    public Dictionary<int, Character> Characters { get; set; } = new();
    public Dictionary<int, Clan> Clans { get; set; } = new();
    /// <summary>Archived clans — moved here from Clans when they dissolve so the LIVING dict
    /// stays small. Per-tick scans of `Clans.Values` no longer have to walk thousands of dead
    /// records. Lookups by ID for historical reference should check both dicts via GetAnyClan.
    /// NOTE: entries here are SLIMMED on retirement (RetireClan) — heavy collections (deceased
    /// roster, inventories, relationship/history dicts) are flushed to the cold DissolvedArchive
    /// and cleared, so this dict holds only lightweight identity stubs. Without that, the dict was
    /// the long-sim heap leak (grows with cumulative dissolutions, unbounded by the living cap).</summary>
    public Dictionary<int, Clan> DissolvedClans { get; set; } = new();

    /// <summary>Cold, append-only on-disk archive for dissolved clans' permanent record (identity +
    /// full deceased roster). Wired by the run harness before warmup; null in contexts that don't
    /// persist (e.g. some tests). See <see cref="RetireClan"/> and DissolvedClanArchive.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DissolvedClanArchive? DissolvedArchive { get; set; }
    /// <summary>Active political Houses — coalitions of Clans (ruling Clan + branches + vassals).
    /// Most of the world is independent Clans not in any House; only powerful Clans found a
    /// House. Dissolved Houses move to DissolvedHouses to keep this dict small.</summary>
    public Dictionary<int, House> Houses { get; set; } = new();
    /// <summary>Houses whose ruling Clan died out and didn't have a viable branch successor.
    /// Record kept for historical reference (genealogy, "House Wu rose Y2300, fell Y6451").</summary>
    public Dictionary<int, House> DissolvedHouses { get; set; } = new();
    public Dictionary<int, Region> Regions { get; set; } = new();
    public Dictionary<int, Tile> Tiles { get; set; } = new();
    public Dictionary<int, Settlement> Settlements { get; set; } = new();
    public Dictionary<int, Technique> Techniques { get; set; } = new();
    public Dictionary<int, ItemDef> ItemDefs { get; set; } = new();
    public Dictionary<int, Business> Businesses { get; set; } = new();
    public Dictionary<int, ItemInstance> ItemInstances { get; set; } = new();

    // Recipes are a static catalog rebuilt from RecipeLibrary on load — not persisted.
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<int, Recipe> Recipes { get; set; } = new();

    /// <summary>Cached lists of clans that qualify as logistics-for-hire (rebuilt once/year in
    /// NpcEventSystem's annual aging pass).
    /// • RegionalHaulers[regionId] — clans whose anchor (first living member) is in that region
    ///   AND own at least one active Caravan. They can be hired to ship goods within that region.
    /// • CrossRegionHaulers — clans that own at least one active TradingPost (any region). They
    ///   are the only haulers who can ship goods between regions.
    /// Not persisted — rebuilt every year from current world state.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<int, List<int>> RegionalHaulers { get; set; } = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public List<int> CrossRegionHaulers { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore]
    public int NextRecipeId { get; set; } = 1;

    public int PlayerClanId { get; set; }

    /// <summary>Master switch for performance instrumentation. When false, Simulation skips its
    /// per-system Stopwatch and toggle-aware sub-phase timers add nothing. Driven by the UI's
    /// "Capture per-system perf" toggle (AppConfig.CaptureSystemPerf); forced true by the headless
    /// EconomyTest / EconomyBench. Never serialized — purely a runtime profiling flag.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool PerfEnabled { get; set; }

    public CoreItemHandles Core { get; set; } = new();

    // Cumulative running totals — incremented by CharacterDeath.Process and the birth path.
    // Lets ChartReport and similar consumers read counts in O(1) instead of scanning the
    // characters dict every year.
    public int CumulativeBirths { get; set; }
    public int CumulativeDeathsHunger { get; set; }
    public int CumulativeDeathsOldAge { get; set; }
    public int CumulativeDeathsDisease { get; set; }
    public int CumulativeDeathsOther { get; set; }

    // DIAGNOSTIC: full CULTIVATOR (Character) death-cause breakdown + materialization (replacement)
    // count. Reveals why clans lose their living members. NOT the abstract MortalPop deaths.
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<EconomySim.Characters.DeathCause, int> CharDeathsByCause { get; } = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public int CumulativeCultivatorsMaterialized { get; set; }
    /// <summary>DIAGNOSTIC: talents DROPPED at materialization because the clan owns no settlement/tile
    /// (they revert to mortal pop, never becoming a cultivator). The landless-clan reproduction wall.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int CumulativeTalentsDroppedNoLand { get; set; }

    /// <summary>Diplomacy counters — mutated by ClanDiplomacySystem when formal status changes
    /// fire. Read by ChartReport for diagnostic timelines.</summary>
    public long CumulativeAlliancesFormed { get; set; }
    public long CumulativeAlliancesBroken { get; set; }
    public long CumulativeEnemiesDeclared { get; set; }
    public long CumulativeEnemiesResolved { get; set; }
    public long CumulativeDiplomacyTicksFired { get; set; }

    /// <summary>Per-region set of clans that had a FE/Core/NS breakthrough this year.
    /// Populated by CultivationSystem.AdvanceRealm; consumed + cleared by ClanDiplomacySystem
    /// at end of annual pass. Drives the "envy from neighbor breakthrough" SinDrift event.
    /// Key: regionId, Value: set of clanIds that had a qualifying breakthrough.</summary>
    public Dictionary<int, HashSet<int>> BreakthroughRegionsThisYear { get; set; } = new();

    /// <summary>Per-year count of settlement ownership events, broken down by type. Used by the
    /// chart report to render a stacked annual bar of FirstClaims / Resales / Conquests.
    /// Lifetime totals are derived as the sum of values. Keyed by year.</summary>
    public Dictionary<int, int> YearlyFirstClaims { get; set; } = new();
    public Dictionary<int, int> YearlyResales { get; set; } = new();
    public Dictionary<int, int> YearlyConquests { get; set; } = new();

    /// <summary>Lifetime cumulative counters — convenience for the chart report header.</summary>
    public int CumulativeFirstClaims { get; set; }
    public int CumulativeResales { get; set; }
    public int CumulativeConquests { get; set; }

    /// <summary>Cumulative count of NPC-initiated biz acquisitions via OfferToBuyBusiness.
    /// Incremented in PlayerActions when a buy succeeds; checks whether the
    /// empire-consolidation logic in NpcFamilyAi actually fires in long sims.</summary>
    public int CumulativeBusinessAcquisitions { get; set; }

    /// <summary>Cumulative count of businesses SEIZED by force (BanditrySystem.AttemptBusinessSeizure).
    /// The violent counterpart to CumulativeBusinessAcquisitions (peaceful buys).</summary>
    public int CumulativeBusinessSeizures { get; set; }

    /// <summary>World-average current market price per item (mean of settlement RollingAvgPrice),
    /// refreshed annually by MarketPriceSystem. BusinessMarketValue values producers by their output's
    /// live market price; falls back to BasePrice when an item has no market activity yet.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<int, double> MarketAvgPriceByItem { get; } = new();

    /// <summary>Recent (annually-decayed, ~10yr effective) buy-interest per business KIND — how many
    /// clans tried to buy a biz of this kind. Feeds BusinessMarketValue's demand multiplier.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<EconomySim.Economy.BusinessKind, double> BizDemandByKind { get; } = new();
    public double BizDemand(EconomySim.Economy.BusinessKind k) => BizDemandByKind.TryGetValue(k, out var v) ? v : 0;
    public void RecordBizBuyInterest(EconomySim.Economy.BusinessKind k)
    { BizDemandByKind.TryGetValue(k, out var v); BizDemandByKind[k] = v + 1; }
    public void DecayBizDemand(double keep)
    { foreach (var k in new List<EconomySim.Economy.BusinessKind>(BizDemandByKind.Keys)) BizDemandByKind[k] *= keep; }

    /// <summary>DIAGNOSTIC: per-business ownership-transfer log. Key = businessId; each entry is
    /// (fromClan, toClan, seized?). Reveals churn — the same biz bought/sold/seized repeatedly.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<int, List<(int from, int to, bool seized)>> BusinessTransferLog { get; } = new();
    public void RecordBusinessTransfer(int businessId, int fromClan, int toClan, bool seized)
    {
        if (!BusinessTransferLog.TryGetValue(businessId, out var list))
            BusinessTransferLog[businessId] = list = new();
        list.Add((fromClan, toClan, seized));
    }

    /// <summary>World-average silver per clan member (silver / (clan members + clan mortal pop)),
    /// recomputed annually by NpcEventSystem aging pass. Used by the Mystical-Herb sell-vs-keep
    /// decision: clans below this average are cash-poor and sell rare finds for silver;
    /// clans above keep finds for cultivation use. Lets the herb-income mechanic dynamically
    /// adapt to the current world's wealth distribution.</summary>
    public double WorldAvgSilverPerCapita { get; set; }

    /// <summary>Sorted list of per-clan silver-per-capita values from the most recent aging pass.
    /// Used for percentile lookups (e.g. "is this clan in the bottom 60%?"). Sorted ascending
    /// so binary search returns the percentile of a given clan's value directly.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<double> ClanSilverPerCapitaSorted { get; set; } = new();

    /// <summary>Time-at-realm diagnostics. When a char advances OUT of a realm (in
    /// CultivationSystem.AdvanceRealm), record (currentYear - char.RealmEnteredYear) into
    /// RealmDurationSumYears[fromRealm] and increment RealmAdvancesFromCount[fromRealm].
    /// Avg years at realm = sum / count, printed in the end-of-sim diagnostic.</summary>
    public Dictionary<EconomySim.Cultivation.CultivationRealm, long> RealmDurationSumYears { get; set; } = new();
    public Dictionary<EconomySim.Cultivation.CultivationRealm, int> RealmAdvancesFromCount { get; set; } = new();

    /// <summary>Running world-wide talent stats — sum + count across every living Character
    /// in every clan. Updated O(1) by RegisterLiving / MarkDead / UpdateClanMembership.
    /// Birth-time materialization filter combines (clan 50y avg, world 50y avg) to set the
    /// threshold. World-level stat means a single clan's deaths can't trap its own filter
    /// (the world distribution is the stable anchor).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public double WorldTalentSum { get; set; }   // derived (State 3) — rebuilt in RebuildIndices
    [System.Text.Json.Serialization.JsonIgnore] public int WorldTalentSampleCount { get; set; } // derived (State 3) — rebuilt in RebuildIndices
    public List<double> WorldTalentMeanHistory { get; set; } = new();

    /// <summary>Current mean effective talent across every living Character in the world.</summary>
    public double WorldTalentMean => WorldTalentSampleCount > 0 ? WorldTalentSum / WorldTalentSampleCount : 0;

    public double WorldTalentMean50YearAverage
    {
        get
        {
            if (WorldTalentMeanHistory.Count == 0) return WorldTalentMean;
            double s = 0;
            foreach (var v in WorldTalentMeanHistory) s += v;
            return s / WorldTalentMeanHistory.Count;
        }
    }

    public void PushWorldTalentMeanSnapshot()
    {
        WorldTalentMeanHistory.Add(WorldTalentMean);
        if (WorldTalentMeanHistory.Count > EconomySim.Clans.Clan.TalentHistoryYears)
            WorldTalentMeanHistory.RemoveAt(0);
    }

    // ── FERTILITY SCHEDULING (3-year ring buffer) ─────────────────────────────────────
    // Replaces the old "every married woman checked every year" loop with a scheduled
    // event system. Each fertile married woman is in EXACTLY ONE of these 6 slots at any
    // time (or none if aged out / unmarried / dead).
    //
    //   _pregnancySlots[year % 3] → she's scheduled to attempt a birth this year
    //   _noBabySlots[year % 3]    → she rolled empty, cooldown until her year fires
    //
    // Maintained by NpcEventSystem.ScheduleNextWindow + on Marriage.Wed (initial seed) +
    // on CharacterDeath.Process (cleanup). RemoveFromFertilitySchedule uses the character's
    // NextFertilityYear + IsScheduledForBirth fields to locate the correct slot in O(1).
    public const int FertilityRingSize = 3;
    private readonly List<HashSet<int>> _pregnancySlots = new() { new(), new(), new() };
    private readonly List<HashSet<int>> _noBabySlots = new() { new(), new(), new() };

    public HashSet<int> GetPregnancySlotForYear(int year) =>
        _pregnancySlots[((year % FertilityRingSize) + FertilityRingSize) % FertilityRingSize];

    public HashSet<int> GetNoBabySlotForYear(int year) =>
        _noBabySlots[((year % FertilityRingSize) + FertilityRingSize) % FertilityRingSize];

    /// <summary>Remove a character from whichever fertility slot they're in. No-op if they're
    /// not currently scheduled (NextFertilityYear &lt; 0). Called on death + when re-scheduling
    /// (we always strip before re-adding so a stale entry never lingers).</summary>
    public void RemoveFromFertilitySchedule(EconomySim.Characters.Character c)
    {
        if (c.NextFertilityYear < 0) return;
        var slot = c.IsScheduledForBirth
            ? GetPregnancySlotForYear(c.NextFertilityYear)
            : GetNoBabySlotForYear(c.NextFertilityYear);
        slot.Remove(c.Id);
        c.NextFertilityYear = -1;
        c.IsScheduledForBirth = false;
    }

    /// <summary>Place a character in the pregnancy slot for the target year. Strips any
    /// existing schedule first so she can't end up in two slots simultaneously.</summary>
    public void ScheduleForBirth(EconomySim.Characters.Character c, int targetYear)
    {
        RemoveFromFertilitySchedule(c);
        GetPregnancySlotForYear(targetYear).Add(c.Id);
        c.NextFertilityYear = targetYear;
        c.IsScheduledForBirth = true;
    }

    /// <summary>Place a character in the no-baby cooldown slot for the target year.</summary>
    public void ScheduleForNoBaby(EconomySim.Characters.Character c, int targetYear)
    {
        RemoveFromFertilitySchedule(c);
        GetNoBabySlotForYear(targetYear).Add(c.Id);
        c.NextFertilityYear = targetYear;
        c.IsScheduledForBirth = false;
    }

    /// <summary>Increment the per-year + cumulative settlement-event counters.</summary>
    public void RecordSettlementEvent(int year, EconomySim.Clans.SettlementEventKind kind)
    {
        switch (kind)
        {
            case EconomySim.Clans.SettlementEventKind.FirstClaim:
                YearlyFirstClaims[year] = YearlyFirstClaims.GetValueOrDefault(year) + 1;
                CumulativeFirstClaims++;
                break;
            case EconomySim.Clans.SettlementEventKind.Bought:
            case EconomySim.Clans.SettlementEventKind.Sold:
                // Resale: count once per transaction (count only on Bought to avoid double-count;
                // Sold is the other-side mirror of the same event).
                if (kind == EconomySim.Clans.SettlementEventKind.Bought)
                {
                    YearlyResales[year] = YearlyResales.GetValueOrDefault(year) + 1;
                    CumulativeResales++;
                }
                break;
            case EconomySim.Clans.SettlementEventKind.Conquered:
                YearlyConquests[year] = YearlyConquests.GetValueOrDefault(year) + 1;
                CumulativeConquests++;
                break;
            // LostToConquest / AlliedDefenseWon / AlliedDefenseLost are clan-side mirrors of
            // events already counted on the active side — don't double-count.
        }
    }

    public int NextCharacterId { get; set; } = 1;
    public int NextClanId { get; set; } = 1;
    public int NextRegionId { get; set; } = 1;
    public int NextTileId { get; set; } = 1;
    public int NextSettlementId { get; set; } = 1;
    public int NextTechniqueId { get; set; } = 1;
    public int NextItemDefId { get; set; } = 1;
    public int NextResourceNodeId { get; set; } = 1;
    public int NextBusinessId { get; set; } = 1;
    public int NextItemInstanceId { get; set; } = 1;
    // Backing field (not auto-property) so NewListingId can Interlocked.Increment it by ref. The
    // property keeps the same JSON name, so save/load is unchanged.
    private int _nextListingId = 1;
    public int NextListingId { get => _nextListingId; set => _nextListingId = value; }
    public int NextHouseId { get; set; } = 1;

    public int NewCharacterId() => NextCharacterId++;
    public int NewClanId() => NextClanId++;
    public int NewHouseId() => NextHouseId++;
    public int NewRegionId() => NextRegionId++;
    public int NewTileId() => NextTileId++;
    public int NewSettlementId() => NextSettlementId++;
    public int NewTechniqueId() => NextTechniqueId++;
    public int NewItemDefId() => NextItemDefId++;
    public int NewResourceNodeId() => NextResourceNodeId++;
    public int NewBusinessId() => NextBusinessId++;
    public int NewItemInstanceId() => NextItemInstanceId++;
    // Listing ids are handed out from the parallel sell-resolve pass (NpcFamilyAiSystem phase 1),
    // so this must be atomic — a plain x++ would race and hand two listings the same id. Lock-free
    // Interlocked.Increment is far cheaper than a lock under the heavy concurrent call rate; the
    // "-1" preserves the old post-increment semantics (return current, then advance).
    public int NewListingId() => System.Threading.Interlocked.Increment(ref _nextListingId) - 1;

    // ── Unmet-demand signal (failed buy attempts) ───────────────────────────────
    // Counts goods buyers WANTED but the market couldn't supply (no/insufficient stock), per item —
    // globally and per region (the "local"/influence-range proxy until scouting exists). Surfaces the
    // LATENT demand that successful-buy demand misses entirely: a landless clan that finds NO food today
    // registers zero demand, so price never rises and nothing signals "produce/ship more." Transient
    // signal (rebuilt from activity) → not saved; decays monthly so it tracks RECENT shortage.
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<int, long> UnmetDemandGlobalByItem { get; } = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<int, Dictionary<int, long>> UnmetDemandByRegionItem { get; } = new();

    /// <summary>Record a failed/partial buy: <paramref name="qty"/> units a buyer wanted but the market
    /// couldn't supply at <paramref name="settlement"/>. Bumps the global counter and the settlement's
    /// region counter (the local scope).</summary>
    public void RecordUnmetDemand(Settlement settlement, int itemDefId, int qty)
    {
        if (qty <= 0) return;
        UnmetDemandGlobalByItem.TryGetValue(itemDefId, out long g);
        UnmetDemandGlobalByItem[itemDefId] = g + qty;
        int regionId = Tiles.TryGetValue(settlement.TileId, out var t) ? t.RegionId : -1;
        if (regionId < 0) return;
        if (!UnmetDemandByRegionItem.TryGetValue(regionId, out var byItem))
            UnmetDemandByRegionItem[regionId] = byItem = new Dictionary<int, long>();
        byItem.TryGetValue(itemDefId, out long r);
        byItem[itemDefId] = r + qty;
    }

    /// <summary>Region-scoped unmet demand for one item (0 if none). The "local" signal a clan in that
    /// region reads.</summary>
    public long UnmetDemandIn(int regionId, int itemDefId)
        => UnmetDemandByRegionItem.TryGetValue(regionId, out var byItem)
           && byItem.TryGetValue(itemDefId, out long v) ? v : 0;

    /// <summary>Bleed the unmet-demand accumulators toward zero (called monthly from MarketPriceSystem)
    /// so the signal reflects RECENT shortage, not all-time. keep ~0.85/mo ≈ a ~4-month memory.</summary>
    public void DecayUnmetDemand(double keepFraction)
    {
        foreach (var k in new List<int>(UnmetDemandGlobalByItem.Keys))
        {
            long v = (long)(UnmetDemandGlobalByItem[k] * keepFraction);
            if (v <= 0) UnmetDemandGlobalByItem.Remove(k); else UnmetDemandGlobalByItem[k] = v;
        }
        foreach (var byItem in UnmetDemandByRegionItem.Values)
            foreach (var k in new List<int>(byItem.Keys))
            {
                long v = (long)(byItem[k] * keepFraction);
                if (v <= 0) byItem.Remove(k); else byItem[k] = v;
            }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public Clan PlayerClan => Clans[PlayerClanId];

    /// <summary>Look up a clan by ID across BOTH living and dissolved dicts. Use this for
    /// historical references (chart report, UI lineage display, foreign-key lookups on
    /// dead characters who reference a now-dissolved clan).</summary>
    public Clan? GetAnyClan(int id)
    {
        if (Clans.TryGetValue(id, out var live)) return live;
        if (DissolvedClans.TryGetValue(id, out var dead)) return dead;
        return null;
    }

    /// <summary>Move a clan from Clans → DissolvedClans. Called by ClanDissolutionSystem
    /// once the last member dies. After this the clan no longer appears in any per-tick
    /// iteration of Clans.Values, removing the cumulative scan cost of dead clans over a
    /// long simulation.</summary>
    /// <summary>Mark-sweep GC for orphaned unique-item instances. <see cref="ItemInstances"/> are
    /// created by CraftingSystem and tracked in a clan inventory's <c>UniqueItemIds</c>, but were
    /// never removed — so when a clan dissolves (its inventories cleared by <see cref="RetireClan"/>)
    /// or otherwise drops a unique item, the instance dangles in this dict FOREVER (an unbounded leak
    /// with cumulative crafting). This sweeps every instance not referenced by ANY living clan's
    /// inventory. Safe by construction: it only removes instances nothing points at. Returns the
    /// count removed. Run periodically (annual gate in NpcEventSystem) — O(instances + unique ids).</summary>
    public int GarbageCollectItemInstances()
    {
        if (ItemInstances.Count == 0) return 0;
        var referenced = new HashSet<int>();
        foreach (var clan in Clans.Values)   // living clans only; dissolved clans have cleared inventories
            foreach (var inv in clan.InventoriesByTile.Values)
            {
                var uids = inv.UniqueItemIds;
                for (int i = 0; i < uids.Count; i++) referenced.Add(uids[i]);
            }
        List<int>? toRemove = null;
        foreach (var id in ItemInstances.Keys)
            if (!referenced.Contains(id)) (toRemove ??= new List<int>()).Add(id);
        if (toRemove is null) return 0;
        foreach (var id in toRemove) ItemInstances.Remove(id);
        return toRemove.Count;
    }

    public void RetireClan(int clanId)
    {
        if (Clans.TryGetValue(clanId, out var clan))
        {
            Clans.Remove(clanId);
            // COLD ARCHIVE + SLIM: flush the clan's permanent record (identity + deceased roster) to
            // the on-disk archive, then drop the heavy collections from the in-memory object. A
            // dissolved clan does nothing in the live sim and is excluded from Clans.Values scans, so
            // it only needs a lightweight identity stub for GetAnyClan lookups. Keeping the full
            // payload (≤100 deceased stubs + inventories + ~15 dicts) per dead clan FOREVER was the
            // long-run heap leak. Also shrinks the save file (these collections are serialized).
            DissolvedArchive?.WriteClan(clan);   // reads the collections synchronously, before we clear
            // SAFETY: only DROP the deceased roster (the lore) once it's been written to the cold
            // archive. If no archive is wired (a misconfigured run path), KEEP it — we'd rather leak
            // memory (noticeable, recoverable) than silently destroy lineage that was never saved.
            // The transient collections below are NOT lore, so they always clear.
            if (DissolvedArchive is not null) clan.DeceasedMembers.Clear();
            clan.InventoriesByTile.Clear();
            clan.OpinionOf.Clear();
            clan.InteractionsWith.Clear();
            clan.AlliedClans.Clear();
            clan.EnemyClans.Clear();
            clan.CumulativeSilverEarnedByItem.Clear();
            clan.CumulativeSilverSpentByItem.Clear();
            clan.RecentSentimentHistory.Clear();
            clan.TalentMeanHistory.Clear();
            clan.ReputationByRegion.Clear();
            clan.PendingTalents.Clear();
            clan.PendingTierVotes.Clear();
            clan.OwnedTileIds.Clear();
            clan.OwnedTechniqueIds.Clear();
            clan.ElderIds.Clear();
            clan.DiscipleIds.Clear();
            clan.ForagersBySettlement.Clear();
            clan.IdleCultivatorsBySettlement.Clear();
            // NOTE: SettlementHistory is deliberately NOT cleared — it's already capped at
            // SettlementHistoryMemoryCap (last-N, [JsonIgnore]), so it's bounded (no leak) and the
            // report still shows the dead clan's recent event log from it.
            DissolvedClans[clanId] = clan;
        }
    }

    // ───────────────────────────────────────────────────────────────
    // Incrementally-maintained living indices.
    //
    // Hot loops iterate these directly instead of filtering Characters.Values, which after a
    // long simulation contains 10x–20x more dead than living. Indices are updated in O(1) at
    // the call sites that mutate state (RegisterLiving / MarkDead / UpdateClanMembership /
    // UpdateLocation). Never iterate Characters.Values in a per-tick path — use these.
    //
    // Dead characters stay in `Characters` for ID lookups (parent refs, genealogy, UI history).
    // ───────────────────────────────────────────────────────────────

    [System.Text.Json.Serialization.JsonIgnore]
    private readonly Dictionary<int, Character> _livingById = new();
    // IndexedList instead of List: O(1) Remove via swap-with-last + position-dict update.
    // Previously list.Remove was O(N) so per-death cost scaled with region/settlement size,
    // making death processing O(pop²) at carrying capacity. Now it's O(pop).
    [System.Text.Json.Serialization.JsonIgnore]
    private readonly Dictionary<int, IndexedList<Character>> _livingByClan = new();
    [System.Text.Json.Serialization.JsonIgnore]
    private readonly Dictionary<int, IndexedList<Character>> _livingBySettlement = new();
    [System.Text.Json.Serialization.JsonIgnore]
    private readonly Dictionary<int, IndexedList<Character>> _livingByRegion = new();
    [System.Text.Json.Serialization.JsonIgnore]
    private readonly Dictionary<int, IndexedList<Business>> _bizByClan = new();
    // Unified per-tile business index. Every business sits at a tile (LocationTileId is always
    // set), so a single index covers both "businesses on this tile" (DecideForFamily hot path)
    // and "businesses at this settlement" (settlements live at a specific tile — translate via
    // s.TileId). Maintained incrementally in RegisterBusiness/UnregisterBusiness.
    [System.Text.Json.Serialization.JsonIgnore]
    private readonly Dictionary<int, IndexedList<Business>> _bizByTile = new();

    // WAR ROSTER (State-3 derived index): per-clan, per-realm lists of war-eligible (Foundation+)
    // living members. Lets banditry casualties pull the lowest-realm members in O(kills) instead of
    // walking + sorting the WHOLE clan roster every battle (the late-game crawl: cost tracked
    // character count, leaking through per-roster scans like this). Maintained incrementally via
    // WarAdd/WarRemove (register/death/clan-move) + OnCharacterRealmChanged (breakthroughs). ALL
    // mutation points are SEQUENTIAL — the cultivation tick is single-threaded (CultivationSystem
    // backed out cross-clan parallelism), and deaths/marriage-moves are deferred/applied serially —
    // so no synchronization is needed. Rebuilt in RebuildIndices; never serialized.
    [System.Text.Json.Serialization.JsonIgnore]
    private readonly Dictionary<int, IndexedList<Character>[]> _warRosterByClan = new();
    private static readonly int RealmBucketCount = System.Enum.GetValues(typeof(CultivationRealm)).Length;
    private const CultivationRealm WarEligibleRealm = CultivationRealm.FoundationEstablishment;

    // CAPITAL-REGION INDEX (State-3 derived): per-clan, per-region COUNT of Foundation+ cultivators
    // — the war roster partitioned by region. Lets ComputeClanReach find a clan's capital
    // (region with the most Foundation+ cultivators) in O(regions) instead of walking every member
    // (the banditry/raidResolution late-game climb). Maintained incrementally at the SAME chokepoints
    // as the war roster PLUS UpdateLocation (capital depends on WHERE, which the realm-only roster
    // ignores). Rebuilt in RebuildIndices; never serialized; all mutations sequential.
    [System.Text.Json.Serialization.JsonIgnore]
    private readonly Dictionary<int, Dictionary<int, int>> _foundationByClanRegion = new();

    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<Character> LivingCharacters => _livingById.Values;

    [System.Text.Json.Serialization.JsonIgnore]
    public int LivingCharacterCount => _livingById.Count;

    /// <summary>Living members of a clan. O(1) lookup, returns a snapshot reference — callers
    /// that mutate the world during iteration should ToList() first.</summary>
    public IReadOnlyList<Character> CharactersOf(int clanId) =>
        _livingByClan.TryGetValue(clanId, out var list) ? list.Items : Array.Empty<Character>();

    /// <summary>Living characters whose LocationSettlementId is this settlement. Characters at
    /// owned tiles outside any settlement (managers/workers relocated to a remote farm) are
    /// NOT in this list — use CharactersInRegion for region-wide lookups.</summary>
    public IReadOnlyList<Character> CharactersIn(int settlementId) =>
        _livingBySettlement.TryGetValue(settlementId, out var list) ? list.Items : Array.Empty<Character>();

    /// <summary>Living characters in a region (all settlements + owned-tile residents combined).
    /// Use this for marriage / cross-region hiring / anything that needs a regional pool.</summary>
    public IReadOnlyList<Character> CharactersInRegion(int regionId) =>
        _livingByRegion.TryGetValue(regionId, out var list) ? list.Items : Array.Empty<Character>();

    public IEnumerable<Character> CharactersOnTile(int tileId)
    {
        // Tile-level is rarely on a hot path; fall back to scanning the living set.
        foreach (var c in _livingById.Values)
            if (c.LocationTileId == tileId) yield return c;
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<Character> UnaffiliatedCharacters
    {
        get
        {
            foreach (var c in _livingById.Values)
                if (c.AffiliationClanId is null) yield return c;
        }
    }

    public IReadOnlyList<Business> BusinessesOf(int clanId) =>
        _bizByClan.TryGetValue(clanId, out var list) ? list.Items : Array.Empty<Business>();

    /// <summary>Businesses at this settlement (anchored to its tile). Includes leased-slot biz
    /// AND any tile-based biz that happens to be on the same tile (rare but consistent). Filter
    /// by Kind / LocationKind on the caller side if needed. O(1) lookup (one settlement dict +
    /// one tile dict).</summary>
    public IReadOnlyList<Business> BusinessesAtSettlement(int settlementId)
    {
        if (!Settlements.TryGetValue(settlementId, out var s)) return Array.Empty<Business>();
        return _bizByTile.TryGetValue(s.TileId, out var list) ? list.Items : Array.Empty<Business>();
    }

    /// <summary>All businesses on a tile. O(1) lookup via the per-tile index.</summary>
    public IReadOnlyList<Business> BusinessesOnTile(int tileId) =>
        _bizByTile.TryGetValue(tileId, out var list) ? list.Items : Array.Empty<Business>();

    // ───────── Index mutation API (call when state changes) ─────────

    /// <summary>Add a living character to all indices. Call exactly once per character at
    /// creation (worldgen, birth). Also adds to Characters dict.</summary>
    public void RegisterLiving(Character c)
    {
        Characters[c.Id] = c;
        if (!c.IsAlive) return;
        _livingById[c.Id] = c;
        double et = c.EffectiveTalent();
        // World-wide talent stats — every Character contributes, regardless of affiliation.
        // Used by the birth filter alongside per-clan stats to set the threshold via
        // min(clan_50y_avg, world_50y_avg × 1.5). World stat is the stable anchor that
        // prevents elite clans from filtering themselves into extinction.
        WorldTalentSum += et;
        WorldTalentSampleCount++;
        if (c.AffiliationClanId is int cid)
        {
            AddTo(_livingByClan, cid, c);
            if (Clans.TryGetValue(cid, out var clan))
                clan.OnCharacterJoinedTalentStats(et);
            WarAddTo(cid, c);   // war roster (no-op below Foundation — e.g. births)
        }
        if (c.LocationSettlementId is int sid) AddTo(_livingBySettlement, sid, c);
        int region = ResolveRegionId(c);
        if (region >= 0) AddTo(_livingByRegion, region, c);
        if (region >= 0 && c.Realm >= WarEligibleRealm && c.AffiliationClanId is int fcid)
            FoundationRegionAdd(fcid, region);
    }

    /// <summary>Remove from all living indices. Character record stays in `Characters` so
    /// other characters can still resolve parent/spouse references for history/UI.</summary>
    public void MarkDead(Character c)
    {
        if (!_livingById.Remove(c.Id)) return;
        double et = c.EffectiveTalent();
        if (WorldTalentSampleCount > 0)
        {
            WorldTalentSum -= et;
            WorldTalentSampleCount--;
            if (WorldTalentSum < 0) WorldTalentSum = 0;
        }
        if (c.AffiliationClanId is int cid)
        {
            RemoveFrom(_livingByClan, cid, c);
            if (Clans.TryGetValue(cid, out var clan))
                clan.OnCharacterLeftTalentStats(et);
            WarRemove(cid, c.Realm, c);   // war roster (filed under current realm)
        }
        if (c.LocationSettlementId is int sid) RemoveFrom(_livingBySettlement, sid, c);
        int region = ResolveRegionId(c);
        if (region >= 0) RemoveFrom(_livingByRegion, region, c);
        if (region >= 0 && c.Realm >= WarEligibleRealm && c.AffiliationClanId is int fcid)
            FoundationRegionRemove(fcid, region);
    }

    /// <summary>Call when a character's AffiliationClanId changes (marriage moves wife to
    /// husband's clan). Pass the old clan id BEFORE mutating the character.</summary>
    public void UpdateClanMembership(Character c, int? oldClanId, int? newClanId)
    {
        if (!c.IsAlive) return;
        if (oldClanId == newClanId) return;
        double et = c.EffectiveTalent();
        if (oldClanId is int oid)
        {
            RemoveFrom(_livingByClan, oid, c);
            if (Clans.TryGetValue(oid, out var oldClan))
                oldClan.OnCharacterLeftTalentStats(et);
            WarRemove(oid, c.Realm, c);   // war roster
        }
        if (newClanId is int nid)
        {
            AddTo(_livingByClan, nid, c);
            if (Clans.TryGetValue(nid, out var newClan))
                newClan.OnCharacterJoinedTalentStats(et);
            WarAddTo(nid, c);   // war roster
        }
        // Capital index: clan changed, location did not — move the Foundation+ count between clans
        // at the character's current region.
        if (c.Realm >= WarEligibleRealm)
        {
            int region = ResolveRegionId(c);
            if (region >= 0)
            {
                if (oldClanId is int oid2) FoundationRegionRemove(oid2, region);
                if (newClanId is int nid2) FoundationRegionAdd(nid2, region);
            }
        }
    }

    // ── War roster maintenance (all callers sequential — see _warRosterByClan decl) ──
    private IndexedList<Character>[] WarBuckets(int clanId)
    {
        if (!_warRosterByClan.TryGetValue(clanId, out var arr))
        {
            arr = new IndexedList<Character>[RealmBucketCount];
            for (int i = 0; i < arr.Length; i++) arr[i] = new IndexedList<Character>();
            _warRosterByClan[clanId] = arr;
        }
        return arr;
    }
    private void WarAddTo(int clanId, Character c)
    {
        if (c.Realm >= WarEligibleRealm) WarBuckets(clanId)[(int)c.Realm].Add(c);
    }
    private void WarAdd(Character c)
    {
        if (c.AffiliationClanId is int cid) WarAddTo(cid, c);
    }
    private void WarRemove(int clanId, CultivationRealm filedRealm, Character c)
    {
        if (filedRealm >= WarEligibleRealm && _warRosterByClan.TryGetValue(clanId, out var arr))
            arr[(int)filedRealm].Remove(c);
    }

    /// <summary>Breakthrough chokepoint — call AFTER c.Realm is updated, passing the realm it had
    /// BEFORE. Moves the character between war-roster buckets (into/out of the roster as it crosses
    /// the Foundation line). Sequential (cultivation tick is single-threaded).</summary>
    public void OnCharacterRealmChanged(Character c, CultivationRealm oldRealm)
    {
        if (!c.IsAlive || oldRealm == c.Realm) return;
        if (c.AffiliationClanId is not int cid) return;
        WarRemove(cid, oldRealm, c);
        WarAddTo(cid, c);

        // Capital index: only the Foundation threshold crossing matters (region unchanged here).
        bool wasFp = oldRealm >= WarEligibleRealm;
        bool isFp = c.Realm >= WarEligibleRealm;
        if (wasFp == isFp) return;
        int region = ResolveRegionId(c);
        if (region < 0) return;
        if (isFp) FoundationRegionAdd(cid, region); else FoundationRegionRemove(cid, region);
    }

    // ── Capital-region index maintenance (Foundation+ count per clan per region) ──
    private void FoundationRegionAdd(int clanId, int region)
    {
        if (region < 0) return;
        if (!_foundationByClanRegion.TryGetValue(clanId, out var byRegion))
            _foundationByClanRegion[clanId] = byRegion = new Dictionary<int, int>();
        byRegion[region] = byRegion.GetValueOrDefault(region) + 1;
    }
    private void FoundationRegionRemove(int clanId, int region)
    {
        if (region < 0) return;
        if (!_foundationByClanRegion.TryGetValue(clanId, out var byRegion)) return;
        if (!byRegion.TryGetValue(region, out var n)) return;
        if (n <= 1) byRegion.Remove(region); else byRegion[region] = n - 1;
        if (byRegion.Count == 0) _foundationByClanRegion.Remove(clanId);
    }

    /// <summary>The clan's capital = region holding the most of its Foundation+ cultivators, in
    /// O(regions the clan occupies) — no member walk. Tiebreak: lowest region id (deterministic).
    /// Returns null if the clan has no Foundation+ cultivators in any resolvable region (caller
    /// falls back to the settlement/member heuristics).</summary>
    public int? CapitalRegionByFoundation(int clanId)
    {
        if (!_foundationByClanRegion.TryGetValue(clanId, out var byRegion) || byRegion.Count == 0)
            return null;
        int bestRegion = -1, bestCount = 0;
        foreach (var (region, count) in byRegion)
            if (count > bestCount || (count == bestCount && region < bestRegion))
            {
                bestCount = count;
                bestRegion = region;
            }
        return bestRegion >= 0 ? bestRegion : (int?)null;
    }

    /// <summary>Up to `count` lowest-realm war-eligible (Foundation+) members of a clan, ascending
    /// by realm. O(count + realms) — no roster walk or sort. Used by banditry casualties.</summary>
    public List<Character> LowestRealmWarMembers(int clanId, int count)
    {
        var result = new List<Character>(count > 0 ? System.Math.Min(count, 256) : 4);
        if (count <= 0 || !_warRosterByClan.TryGetValue(clanId, out var arr)) return result;
        for (int r = (int)WarEligibleRealm; r < arr.Length && result.Count < count; r++)
        {
            var items = arr[r].Items;
            for (int i = 0; i < items.Count && result.Count < count; i++)
                result.Add(items[i]);
        }
        return result;
    }

    /// <summary>Up to `count` HIGHEST-realm war-eligible (Foundation+) members of a clan, descending
    /// by realm. O(count + realms) — no walk/sort. Used by ClanRoleSystem to pick a clan's elders
    /// (its strongest cultivators) straight off the maintained roster.</summary>
    public List<Character> HighestRealmWarMembers(int clanId, int count)
    {
        var result = new List<Character>(count > 0 ? System.Math.Min(count, 256) : 4);
        if (count <= 0 || !_warRosterByClan.TryGetValue(clanId, out var arr)) return result;
        for (int r = arr.Length - 1; r >= (int)WarEligibleRealm && result.Count < count; r--)
        {
            var items = arr[r].Items;
            for (int i = 0; i < items.Count && result.Count < count; i++)
                result.Add(items[i]);
        }
        return result;
    }

    /// <summary>Count of a clan's war-eligible (Foundation+) members. O(realms).</summary>
    public int WarMemberCount(int clanId)
    {
        if (!_warRosterByClan.TryGetValue(clanId, out var arr)) return 0;
        int n = 0;
        for (int r = (int)WarEligibleRealm; r < arr.Length; r++) n += arr[r].Items.Count;
        return n;
    }

    /// <summary>Call when a character's LocationSettlementId or LocationTileId changes
    /// (RelocateToBusiness, manual moves). Pass the OLD settlement id before mutating.</summary>
    public void UpdateLocation(Character c, int? oldSettlementId, int? newSettlementId, int oldTileId, int newTileId)
    {
        if (!c.IsAlive) return;
        if (oldSettlementId != newSettlementId)
        {
            if (oldSettlementId is int oid) RemoveFrom(_livingBySettlement, oid, c);
            if (newSettlementId is int nid) AddTo(_livingBySettlement, nid, c);
        }
        int oldRegion = ResolveRegionFromTile(oldTileId);
        int newRegion = ResolveRegionFromTile(newTileId);
        if (oldRegion != newRegion)
        {
            if (oldRegion >= 0) RemoveFrom(_livingByRegion, oldRegion, c);
            if (newRegion >= 0) AddTo(_livingByRegion, newRegion, c);
            // Capital index: a Foundation+ cultivator changing region moves its clan's count.
            if (c.Realm >= WarEligibleRealm && c.AffiliationClanId is int fcid)
            {
                FoundationRegionRemove(fcid, oldRegion);
                FoundationRegionAdd(fcid, newRegion);
            }
        }
    }

    /// <summary>Add a business to the per-clan + per-tile indices. Call when creating. The
    /// business's LocationTileId must be set BEFORE this call — all existing call sites use
    /// object initializers that set both fields before invoking RegisterBusiness.</summary>
    public void RegisterBusiness(Business b)
    {
        Businesses[b.Id] = b;
        AddTo(_bizByClan, b.OwnerClanId, b);
        AddTo(_bizByTile, b.LocationTileId, b);
    }

    /// <summary>Remove a business from the indices. Call when demolishing.</summary>
    public void UnregisterBusiness(Business b)
    {
        Businesses.Remove(b.Id);
        RemoveFrom(_bizByClan, b.OwnerClanId, b);
        RemoveFrom(_bizByTile, b.LocationTileId, b);
    }

    /// <summary>Change a business's owner clan. Updates the _bizByClan index. Pass the old
    /// owner's id BEFORE mutating the business's OwnerClanId.</summary>
    public void UpdateBusinessOwner(Business b, int oldOwnerClanId, int newOwnerClanId)
    {
        if (oldOwnerClanId == newOwnerClanId) return;
        RemoveFrom(_bizByClan, oldOwnerClanId, b);
        AddTo(_bizByClan, newOwnerClanId, b);
    }

    /// <summary>Rebuilds all living/business indices from `Characters` and `Businesses`.
    /// Call after loading from JSON (the indices themselves aren't persisted) or after any
    /// out-of-band bulk mutation.</summary>
    public void RebuildIndices()
    {
        _livingById.Clear();
        _livingByClan.Clear();
        _livingBySettlement.Clear();
        _livingByRegion.Clear();
        _bizByClan.Clear();
        _bizByTile.Clear();
        _warRosterByClan.Clear();
        _foundationByClanRegion.Clear();

        // Reset ALL derived (State-3) scalar caches so this method fully reconstructs them from
        // the authoritative character/clan data — derived state is rebuilt on load, never trusted
        // from the save. This lets these fields be excluded from State 2 (they recompute here).
        WorldTalentSum = 0;
        WorldTalentSampleCount = 0;
        foreach (var clan in Clans.Values)
        {
            clan.TalentSum = 0;
            clan.TalentSampleCount = 0;
        }

        // Per-clan derived aggregates, accumulated in the single living-character walk below.
        // MUST mirror NpcEventSystem's annual aging pass so a freshly-loaded world is identical to
        // a continuously-run one: vitality sum/count → AvgVitality; adult Earth+ → AdultCultivatorCount;
        // Σ RealmCombatStrength → CombatStrength; Foundation+ → FoundationPlusCount.
        var agg = new Dictionary<int, (double vitSum, int count, int cultivators, long combat, int foundationPlus)>();

        foreach (var c in Characters.Values)
        {
            if (!c.IsAlive) continue;
            _livingById[c.Id] = c;
            double et = c.EffectiveTalent();
            WorldTalentSum += et;
            WorldTalentSampleCount++;
            if (c.AffiliationClanId is int cid)
            {
                AddTo(_livingByClan, cid, c);
                if (Clans.TryGetValue(cid, out var clan))
                    clan.OnCharacterJoinedTalentStats(et);
                WarAddTo(cid, c);   // war roster (no-op below Foundation)
                bool isCultivator = LifeStages.FromAge(c.Age) >= LifeStage.Adult
                    && c.TalentTier >= EconomySim.Cultivation.TalentTier.Earth;
                bool isFoundationPlus = c.Realm >= EconomySim.Cultivation.CultivationRealm.FoundationEstablishment;
                long strength = EconomySim.Sim.BanditrySystem.RealmCombatStrength(c.Realm, c.SubStage);
                var p = agg.GetValueOrDefault(cid);
                agg[cid] = (p.vitSum + c.Vitality, p.count + 1,
                            p.cultivators + (isCultivator ? 1 : 0),
                            p.combat + strength,
                            p.foundationPlus + (isFoundationPlus ? 1 : 0));
            }
            if (c.LocationSettlementId is int sid) AddTo(_livingBySettlement, sid, c);
            int region = ResolveRegionId(c);
            if (region >= 0) AddTo(_livingByRegion, region, c);
            if (region >= 0 && c.Realm >= WarEligibleRealm && c.AffiliationClanId is int fcid)
                FoundationRegionAdd(fcid, region);
        }

        // Apply per-clan derived aggregates + recompute the cached home region.
        foreach (var clan in Clans.Values)
        {
            if (agg.TryGetValue(clan.Id, out var v) && v.count > 0)
            {
                clan.AvgVitality = v.vitSum / v.count;
                clan.AdultCultivatorCount = v.cultivators;
                clan.CombatStrength = v.combat;
                clan.FoundationPlusCount = v.foundationPlus;
            }
            else
            {
                clan.AvgVitality = 100.0;
                clan.AdultCultivatorCount = 0;
                clan.CombatStrength = 0;
                clan.FoundationPlusCount = 0;
            }
            clan.HomeRegionId = ResolveClanHomeRegion(clan);
        }

        foreach (var b in Businesses.Values)
        {
            AddTo(_bizByClan, b.OwnerClanId, b);
            AddTo(_bizByTile, b.LocationTileId, b);
        }
    }

    /// <summary>Cached home region = first owned tile's region, else a living member's tile region,
    /// else keep the prior value. Mirrors the annual aging-pass refresh.</summary>
    private int ResolveClanHomeRegion(Clans.Clan clan)
    {
        foreach (var tid in clan.OwnedTileIds)
            if (Tiles.TryGetValue(tid, out var t)) return t.RegionId;
        foreach (var m in CharactersOf(clan.Id))
            if (Tiles.TryGetValue(m.LocationTileId, out var t)) return t.RegionId;
        return clan.HomeRegionId;
    }

    /// <summary>Back-compat no-op. The old per-tick cache invalidation isn't needed anymore
    /// since all indices are maintained incrementally.</summary>
    public void InvalidateClanIndices() { }

    // ───────── Internal helpers ─────────

    private int ResolveRegionId(Character c)
    {
        if (Tiles.TryGetValue(c.LocationTileId, out var t)) return t.RegionId;
        return -1;
    }

    private int ResolveRegionFromTile(int tileId)
    {
        if (Tiles.TryGetValue(tileId, out var t)) return t.RegionId;
        return -1;
    }

    private static void AddTo<TKey, TVal>(Dictionary<TKey, IndexedList<TVal>> dict, TKey key, TVal val)
        where TKey : notnull where TVal : class
    {
        if (!dict.TryGetValue(key, out var list)) dict[key] = list = new IndexedList<TVal>();
        list.Add(val);
    }

    private static void RemoveFrom<TKey, TVal>(Dictionary<TKey, IndexedList<TVal>> dict, TKey key, TVal val)
        where TKey : notnull where TVal : class
    {
        if (dict.TryGetValue(key, out var list)) list.Remove(val);
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public Queue<string> EventLog { get; } = new();
    // Guards EventLog mutations. LogEvent is callable from systems that may run on parallel
    // worker threads (ConcurrentGroupSystem) — without the lock, Queue.Enqueue would corrupt
    // the underlying array under concurrent writes.
    [System.Text.Json.Serialization.JsonIgnore]
    private readonly object _eventLogLock = new();

    public void LogEvent(string msg)
    {
        lock (_eventLogLock)
        {
            EventLog.Enqueue(msg);
            while (EventLog.Count > 100) EventLog.Dequeue();
        }
    }
}
