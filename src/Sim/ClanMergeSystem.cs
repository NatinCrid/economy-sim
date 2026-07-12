using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Annual tick. One mechanism now (plus the shared merge operation):
///
///   A. POWER ABSORPTION — REMOVED. Used to let the strongest clan in a region force-absorb
///      any neighbor with &lt; 20 tracked Characters it was 3× stronger than. Because mortals
///      are abstracted, economically-thriving clans read as "small & weak" on cultivator count
///      and got eaten, collapsing clan diversity. Inter-clan absorption now flows through the
///      HOUSE system (vassalization + memberless-kin absorption) instead.
///
///   B. DYING-CLAN SURVIVAL — a clan facing extinction fights to stay alive. Triggers:
///        - members &lt; 5 AND no fertile-aged adults, OR
///        - zero women 18-40 (biological dead-end), OR
///        - 30+ years since last birth (functional dead-end).
///      Three escalating responses (first one that succeeds wins):
///        B1. HOSTILE TAKEOVER — find a smaller/weaker clan in reach (same settlement →
///            same region → adjacent regions). Dying clan becomes the host and absorbs
///            them. If the prey has fertile women, the dying clan lives on. Targets must
///            be at least PowerAbsorbStrengthRatio× weaker.
///        B2. MERGE AS ABSORBED — if no prey exists, try to be absorbed by the strongest
///            viable host in the same geographic ladder. Lineage dies, assets transfer.
///        B3. DISSOLUTION — neither worked. Clan dissolves naturally and its assets
///            become unowned (handled by ClanDissolutionSystem). No more cross-map
///            inheritance shenanigans.
///
/// Either path calls Merge() which transfers ALL assets: members (renamed to host's surname),
/// owned tiles, businesses, settlements (and removes host from those settlements' allies),
/// inventories, techniques, reputation. Defender ally references to the absorbed clan are
/// cleaned up across all settlements. The absorbed clan is then retired to DissolvedClans.
/// </summary>
public sealed class ClanMergeSystem : ISimulationSystem
{
    public bool RunDuringWarmup => false;

    private const int FertilityMinAge = 18;
    private const int FertilityMaxAge = 40;
    private const int DyingMaxMembers = 5;
    private const int DeadEndYearsSinceBirth = 30;
    private const int AbsorbMaxTargetMembers = 20;
    // Absorber must be this many times stronger than the target by MergeStrength.
    private const double PowerAbsorbStrengthRatio = 3.0;

    private int _lastTickYear = int.MinValue;

    /// <summary>DIAGNOSTIC: cumulative counters across the whole sim.</summary>
    public static int YearsRun;
    public static int PowerAbsorbs;
    public static int DyingTakeovers;     // dying clan absorbed a weaker neighbor (survived)
    public static int DyingMerges;        // dying clan got absorbed by a stronger host
    public static int DyingDetectedNoHost;// dying clan found neither prey nor host → dissolves
    public static int ExtinctionFlagsThisRun;

    /// <summary>DIAGNOSTIC: every clan retirement keyed by reason → (count, Σ living cultivators at
    /// retire, Σ mortal pop at retire). Reveals WHICH path actually kills clans and whether they die
    /// "memberless" or "sizable". Populated by Merge() + ClanDissolutionSystem.</summary>
    public static readonly Dictionary<string, (int count, long cult, long mortal)> RetireReasonStats = new();
    public static void RecordRetire(string reason, int cultivators, int mortals)
    {
        RetireReasonStats.TryGetValue(reason, out var s);
        RetireReasonStats[reason] = (s.count + 1, s.cult + cultivators, s.mortal + mortals);
    }

    // Per-tick memoization. Recomputed once at the start of Advance(), then read O(1) from the
    // strength sort, the absorber/target loops, the prey/host searches, and the eligibility
    // checks. Before this, MergeStrength + LivingCount + AnchorRegion were recomputed up to
    // 5× per clan per tick (each call walking CharactersOf), pushing this system to 200s+ at
    // 1000y. After: ~70s, since each lookup is now a dict access.
    //
    // Stale-after-Merge: we never refresh during the loop. That's intentional — Merge changes
    // the host's strength, but we don't want a merged-bigger host to chain-absorb in the same
    // tick. The pre-merge snapshot is the correct semantic.
    private readonly Dictionary<int, long> _strengthByClan = new();
    private readonly Dictionary<int, int> _livingByClan = new();
    private readonly Dictionary<int, int> _anchorRegionByClan = new();
    private readonly Dictionary<int, int> _anchorSettByClan = new();

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        if (to.Year == _lastTickYear) return;
        _lastTickYear = to.Year;
        YearsRun++;

        _strengthByClan.Clear();
        _livingByClan.Clear();
        _anchorRegionByClan.Clear();
        _anchorSettByClan.Clear();

        // ── Step 1: Compute per-region stats + memoize per-clan metrics in one pass ──
        // Group clans by anchor region. Skip player clan; skip already-dissolved.
        var byRegion = new Dictionary<int, List<Clan>>();
        foreach (var clan in world.Clans.Values)
        {
            if (clan.Id == world.PlayerClanId) continue;
            if (clan.DissolvedDay.HasValue) continue;
            // Single walk over CharactersOf: count alive members + anchor region + anchor settlement.
            int living = 0, anchorRegion = -1, anchorSett = -1;
            foreach (var m in world.CharactersOf(clan.Id))
            {
                if (m.IsAlive) living++;
                if (anchorRegion < 0 && world.Tiles.TryGetValue(m.LocationTileId, out var t)) anchorRegion = t.RegionId;
                if (anchorSett < 0 && m.LocationSettlementId is int sid) anchorSett = sid;
            }
            _livingByClan[clan.Id] = living;
            _anchorRegionByClan[clan.Id] = anchorRegion;
            _anchorSettByClan[clan.Id] = anchorSett;
            // MergeStrength = CombatStrength + (members + mortals) × 100. Cheap to compute now.
            _strengthByClan[clan.Id] = clan.CombatStrength + (living + clan.MortalPop.Total) * 100L;
            if (anchorRegion < 0) continue;
            if (!byRegion.TryGetValue(anchorRegion, out var list))
                byRegion[anchorRegion] = list = new List<Clan>();
            list.Add(clan);
        }

        // ── Step 2: Power-absorption pass — REMOVED ──
        // Previously the strongest clan in each region force-absorbed any neighbor with
        // < AbsorbMaxTargetMembers cultivator-Characters that it was ≥ PowerAbsorbStrengthRatio×
        // stronger than. With abstracted mortals, a thriving clan (100k+ mortals, full granary)
        // can still have < 20 tracked Characters, so it read as "small & weak" and got eaten —
        // collapsing the world from ~235 clans to ~50 of self-sufficient mega-clans purely on
        // cultivator headcount, ignoring economic/demographic viability. Inter-clan absorption
        // now happens through the HOUSE system (vassalization + memberless-kin absorption), which
        // is consent/politics-driven rather than a blind strength gate. The dying-clan survival
        // pass below (genuine extinction: < 5 members, no fertile women, 30y no birth) still runs.
        var alreadyMergedThisYear = new HashSet<int>();

        // ── Step 3: Dying-clan survival pass ──
        // Three escalating responses: hostile takeover (B1) → merge as absorbed (B2) →
        // dissolution (B3). Each clan only attempts one merge action per year.
        foreach (var (regionId, clans) in byRegion)
        {
            foreach (var clan in clans)
            {
                if (alreadyMergedThisYear.Contains(clan.Id)) continue;
                if (clan.DissolvedDay.HasValue) continue;
                if (!IsFacingExtinction(world, clan, to.Year)) continue;
                ExtinctionFlagsThisRun++;

                // B1: try to take over a weaker clan in reach. Dying becomes the host.
                var prey = FindWeakerPreyInReach(world, clan, alreadyMergedThisYear, _strengthByClan, _livingByClan, _anchorRegionByClan, _anchorSettByClan);
                if (prey is not null)
                {
                    Merge(world, absorbed: prey, host: clan, to.Year, reason: "dying-takeover");
                    alreadyMergedThisYear.Add(prey.Id);
                    DyingTakeovers++;
                    continue;
                }

                // B2: nothing to absorb — try to be absorbed by a stronger host in reach.
                var host = FindHostForDying(world, clan, alreadyMergedThisYear, _strengthByClan, _livingByClan, _anchorRegionByClan, _anchorSettByClan);
                if (host is not null)
                {
                    Merge(world, absorbed: clan, host: host, to.Year, reason: "dying-merged");
                    alreadyMergedThisYear.Add(clan.Id);
                    DyingMerges++;
                    continue;
                }

                // B3: no prey, no host — dissolution handles them; assets go unowned.
                DyingDetectedNoHost++;
            }
        }
    }

    private static int AnchorRegion(GameWorld world, Clan clan)
    {
        foreach (var m in world.CharactersOf(clan.Id))
        {
            if (world.Tiles.TryGetValue(m.LocationTileId, out var t)) return t.RegionId;
        }
        return -1;
    }

    /// <summary>Combined strength metric for merge decisions: combat + members × 100.
    /// Combat captures cultivator power (Foundation+ tier matters a lot); the member
    /// multiplier ensures mortal numbers also count — a clan of 500 mortals isn't a
    /// pushover even if their top realm is weak. Used to pick absorbers vs targets
    /// in power-absorption and to pick the strongest viable host in dying-merges.</summary>
    private static long MergeStrength(GameWorld world, Clan clan)
    {
        int members = world.CharactersOf(clan.Id).Count(m => m.IsAlive);
        // Include MortalPop in strength — a clan with 500 abstracted mortals isn't a
        // pushover. Without this, the abstracted-mortals refactor caused most clans to
        // appear "tiny" (only their Earth+ talents count as Characters) and get
        // power-absorbed by their first cultivator-rich neighbor.
        int mortals = clan.MortalPop.Total;
        return clan.CombatStrength + (members + mortals) * 100L;
    }

    private static bool IsFacingExtinction(GameWorld world, Clan clan, int currentYear)
    {
        var members = world.CharactersOf(clan.Id);
        // Abstracted-mortal layer: a clan with MortalPop has demographic continuity even if
        // it has no individual Character objects yet. The abstract pop generates talented
        // descendants over time via BatchedDemographicsSystem, so the clan is not actually
        // facing extinction. Only treat it as dying when BOTH the cultivators are gone AND
        // the abstract pop is too small to sustain births.
        if (members.Count == 0 && clan.MortalPop.Total >= MinMortalPopForSustainability) return false;
        if (members.Count == 0 && clan.MortalPop.Total == 0) return false; // dead — handled by dissolution

        int women18to40 = 0, fertile = 0;
        foreach (var c in members)
        {
            int age = c.Age;
            if (age >= FertilityMinAge && age <= FertilityMaxAge)
            {
                fertile++;
                if (c.Gender == Gender.Female) women18to40++;
            }
        }
        // Last birth year: scan members and find youngest age. If youngest >= 30, no recent birth.
        int youngestAge = int.MaxValue;
        foreach (var c in members)
            if (c.Age < youngestAge) youngestAge = c.Age;

        // The classic per-character extinction signals are now relaxed by MortalPop —
        // a clan with 200 mortals still produces talented children eventually, so
        // "0 fertile cultivators" isn't extinction anymore.
        if (clan.MortalPop.Total >= MinMortalPopForSustainability) return false;

        if (members.Count < DyingMaxMembers && fertile == 0) return true;
        if (women18to40 == 0) return true;
        if (youngestAge >= DeadEndYearsSinceBirth) return true;
        return false;
    }

    /// <summary>How many abstracted mortals a clan needs to be considered demographically
    /// sustainable. Below this, the MortalPop is so small that even with continued births
    /// it can't escape elder-attrition. Mirrors the worldgen founder-family minimum.</summary>
    private const int MinMortalPopForSustainability = 30;

    /// <summary>Find a weaker clan that the dying clan can forcibly take over. Search
    /// expands geographically: same settlement → same region → adjacent regions.
    /// "Weaker" means MergeStrength is at least PowerAbsorbStrengthRatio× smaller, and
    /// the prey must be a small clan (&lt; AbsorbMaxTargetMembers). Returns the weakest
    /// qualifying clan in the closest geographic pass. If absorbed, the dying clan
    /// gains the prey's members — including any fertile women, which may save it from
    /// the biological dead-end that triggered the dying flag.</summary>
    private static Clan? FindWeakerPreyInReach(GameWorld world, Clan dying, HashSet<int> excluded,
        Dictionary<int, long> strengthCache, Dictionary<int, int> livingCache,
        Dictionary<int, int> anchorRegionCache, Dictionary<int, int> anchorSettCache)
    {
        if (!strengthCache.TryGetValue(dying.Id, out long dyingStr) || dyingStr <= 0) return null;

        int anchorSettId = anchorSettCache.GetValueOrDefault(dying.Id, -1);
        int anchorRegion = anchorRegionCache.GetValueOrDefault(dying.Id, -1);

        bool IsViablePrey(Clan c)
        {
            if (c.Id == dying.Id) return false;
            if (c.Id == world.PlayerClanId) return false;
            if (c.DissolvedDay.HasValue) return false;
            if (excluded.Contains(c.Id)) return false;
            if (!livingCache.TryGetValue(c.Id, out int members)) return false;
            if (members == 0 || members >= AbsorbMaxTargetMembers) return false;
            long preyStr = strengthCache.GetValueOrDefault(c.Id, 0);
            // Must be at least PowerAbsorbStrengthRatio× weaker than the dying clan.
            return preyStr * PowerAbsorbStrengthRatio <= dyingStr;
        }

        Clan? PickWeakest(Func<Clan, bool> spatialMatch)
        {
            Clan? best = null;
            long bestStr = long.MaxValue;
            foreach (var c in world.Clans.Values)
            {
                if (!IsViablePrey(c)) continue;
                if (!spatialMatch(c)) continue;
                long str = strengthCache[c.Id];
                if (str < bestStr) { best = c; bestStr = str; }
            }
            return best;
        }

        // Pass 1: same settlement. We don't have per-clan settlement membership pre-cached
        // (clans span multiple settlements), so this pass still scans CharactersOf — but only
        // for candidates that already passed the cheaper cache-only IsViablePrey filter.
        if (anchorSettId >= 0)
        {
            int sidLocal = anchorSettId;
            var pick = PickWeakest(c =>
            {
                foreach (var m in world.CharactersOf(c.Id))
                    if (m.LocationSettlementId == sidLocal) return true;
                return false;
            });
            if (pick is not null) return pick;
        }

        // Pass 2: same region — anchorRegion lookup is O(1) from cache.
        if (anchorRegion >= 0)
        {
            var pick = PickWeakest(c => anchorRegionCache.GetValueOrDefault(c.Id, -1) == anchorRegion);
            if (pick is not null) return pick;
        }

        // Pass 3: adjacent regions.
        if (anchorRegion >= 0 && world.Regions.TryGetValue(anchorRegion, out var region))
        {
            var adjacent = new HashSet<int>(region.NeighborRegionIds);
            if (adjacent.Count > 0)
                return PickWeakest(c => adjacent.Contains(anchorRegionCache.GetValueOrDefault(c.Id, -1)));
        }

        return null;
    }

    /// <summary>Find a host for a dying clan. Search expands geographically: same settlement
    /// first, then same region, then ADJACENT regions only. No global world fallback —
    /// if a dying clan has no fertile host within geographic reach, they just die
    /// (the dissolution system cleans up). Within each pass, the host with the highest
    /// MergeStrength (combat + members×100) wins — the strongest neighbor inherits.</summary>
    private static Clan? FindHostForDying(GameWorld world, Clan dying, HashSet<int> excluded,
        Dictionary<int, long> strengthCache, Dictionary<int, int> livingCache,
        Dictionary<int, int> anchorRegionCache, Dictionary<int, int> anchorSettCache)
    {
        int anchorSettId = anchorSettCache.GetValueOrDefault(dying.Id, -1);
        int anchorRegion = anchorRegionCache.GetValueOrDefault(dying.Id, -1);

        // IsViableHost still needs to find a fertile woman (that's not cached) — but cheap
        // members-zero check uses the cache first to short-circuit dead clans.
        bool IsViableHost(Clan c)
        {
            if (c.Id == dying.Id) return false;
            if (c.Id == world.PlayerClanId) return false;
            if (c.DissolvedDay.HasValue) return false;
            if (excluded.Contains(c.Id)) return false;
            if (livingCache.GetValueOrDefault(c.Id, 0) == 0) return false;
            foreach (var m in world.CharactersOf(c.Id))
            {
                if (m.Gender == Gender.Female && m.Age >= FertilityMinAge && m.Age <= FertilityMaxAge) return true;
            }
            return false;
        }

        Clan? PickStrongest(Func<Clan, bool> spatialMatch)
        {
            Clan? best = null;
            long bestStr = -1;
            foreach (var c in world.Clans.Values)
            {
                if (!IsViableHost(c)) continue;
                if (!spatialMatch(c)) continue;
                long str = strengthCache.GetValueOrDefault(c.Id, 0);
                if (str > bestStr) { best = c; bestStr = str; }
            }
            return best;
        }

        // Pass 1: same settlement.
        if (anchorSettId >= 0)
        {
            int sidLocal = anchorSettId;
            var pick = PickStrongest(c =>
            {
                foreach (var m in world.CharactersOf(c.Id))
                    if (m.LocationSettlementId == sidLocal) return true;
                return false;
            });
            if (pick is not null) return pick;
        }

        // Pass 2: same region.
        if (anchorRegion >= 0)
        {
            var pick = PickStrongest(c => anchorRegionCache.GetValueOrDefault(c.Id, -1) == anchorRegion);
            if (pick is not null) return pick;
        }

        // Pass 3: adjacent regions only — REPLACES the old world-wide fallback. If nothing
        // reachable, return null and let the dying clan dissolve naturally.
        if (anchorRegion >= 0 && world.Regions.TryGetValue(anchorRegion, out var region))
        {
            var adjacent = new HashSet<int>(region.NeighborRegionIds);
            if (adjacent.Count > 0)
                return PickStrongest(c => adjacent.Contains(anchorRegionCache.GetValueOrDefault(c.Id, -1)));
        }

        return null;
    }

    /// <summary>Comprehensive transfer of all assets from `absorbed` → `host`. After this call,
    /// the absorbed clan is retired to DissolvedClans.</summary>
    /// <summary>Transfer ALL of <paramref name="absorbed"/>'s assets (members, tiles, businesses,
    /// settlements, inventory incl. silver, MortalPop, techniques, reputation) to
    /// <paramref name="host"/>, then retire the absorbed clan. Reused by HouseEconomySystem to
    /// fold memberless branch clans back into their ruling clan.</summary>
    internal static void Merge(GameWorld world, Clan absorbed, Clan host, int year, string reason)
    {
        int absorbedId = absorbed.Id;
        int hostId = host.Id;
        var absorbedMembers = world.CharactersOf(absorbedId).ToList();
        int memberCount = absorbedMembers.Count;
        RecordRetire(reason, memberCount, absorbed.MortalPop.Total);   // DIAGNOSTIC: state at retirement
        long silverTransferred = 0;
        int settlementsTransferred = 0;
        int businessesTransferred = 0;
        int tilesTransferred = absorbed.OwnedTileIds.Count;

        // 1. Members → rename + reaffiliate. UpdateClanMembership maintains _livingByClan.
        foreach (var c in absorbedMembers)
        {
            world.UpdateClanMembership(c, absorbedId, hostId);
            c.AffiliationClanId = hostId;
            c.SurName = host.SurName;
        }

        // 2. Owned tiles → re-tag and add to host's set.
        foreach (var tid in absorbed.OwnedTileIds.ToList())
        {
            if (world.Tiles.TryGetValue(tid, out var t) && t.OwnerClanId == absorbedId)
            {
                t.OwnerClanId = hostId;
                host.OwnedTileIds.Add(tid);
            }
        }
        absorbed.OwnedTileIds.Clear();

        // 3. Businesses → re-tag (with index update).
        foreach (var b in world.BusinessesOf(absorbedId).ToList())
        {
            world.UpdateBusinessOwner(b, absorbedId, hostId);
            b.OwnerClanId = hostId;
            businessesTransferred++;
        }

        // 4. Settlements → re-tag ownership. Remove host from this settlement's DefenderAllyClanIds
        // (clan can't be its own ally) and remove absorbed clan's id from any settlement's allies.
        // Track inherited settlement ids so we can log them on both clans.
        var inheritedSettIds = new List<int>();
        foreach (var s in world.Settlements.Values)
        {
            if (s.OwnerClanId == absorbedId)
            {
                s.OwnerClanId = hostId;
                settlementsTransferred++;
                inheritedSettIds.Add(s.Id);
                s.DefenderAllyClanIds.Remove(hostId);
            }
            s.DefenderAllyClanIds.Remove(absorbedId);
            // Leased slots — re-key from absorbed to host.
            var slotsToRekey = s.LeasedSlots
                .Where(kv => kv.Value == absorbedId)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var slot in slotsToRekey) s.LeasedSlots[slot] = hostId;
        }

        // 5. Inventories → merge into host's inventories at the same tile.
        foreach (var (tileId, inv) in absorbed.InventoriesByTile)
        {
            var hostInv = host.GetOrCreateInventoryAt(tileId);
            foreach (var (item, qty) in inv.Counts.ToList())
            {
                hostInv.Add(item, qty);
                if (item == world.Core.Silver) silverTransferred += qty;
            }
            inv.Counts.Clear();
        }
        // Track the absorbed treasury as host income so the cashflow report reconciles — without
        // this the host's silver jumps with no matching counter (looked like free money).
        if (silverTransferred > 0) host.CumulativeSilverFromMerge += silverTransferred;

        // 5b. Abstract population (MortalPop) → fold the absorbed clan's people into the host so
        // they aren't lost in the merge. Transfer BOTH the authoritative clan-level pop and the
        // per-settlement location breakdown (used by housing/plague/business), bracket by bracket.
        host.MortalPop.Child      += absorbed.MortalPop.Child;
        host.MortalPop.Adolescent += absorbed.MortalPop.Adolescent;
        host.MortalPop.Adult      += absorbed.MortalPop.Adult;
        host.MortalPop.Elder      += absorbed.MortalPop.Elder;
        absorbed.MortalPop.Child = absorbed.MortalPop.Adolescent = absorbed.MortalPop.Adult = absorbed.MortalPop.Elder = 0;
        foreach (var s in world.Settlements.Values)
        {
            if (!s.MortalPopByClan.TryGetValue(absorbedId, out var ap)) continue;
            if (!s.MortalPopByClan.TryGetValue(hostId, out var hp))
            {
                hp = new MortalPop();
                s.MortalPopByClan[hostId] = hp;
            }
            hp.Child += ap.Child; hp.Adolescent += ap.Adolescent; hp.Adult += ap.Adult; hp.Elder += ap.Elder;
            s.MortalPopByClan.Remove(absorbedId);
        }

        // 6. Techniques.
        foreach (var tech in absorbed.OwnedTechniqueIds) host.OwnedTechniqueIds.Add(tech);
        absorbed.OwnedTechniqueIds.Clear();

        // 7. Reputation: take max of host vs absorbed in each region (best of either).
        foreach (var (regionId, rep) in absorbed.ReputationByRegion)
        {
            host.ReputationByRegion.TryGetValue(regionId, out var existing);
            host.ReputationByRegion[regionId] = Math.Max(existing, rep);
        }
        absorbed.ReputationByRegion.Clear();

        // 8. Log the merge as a SettlementEvent on BOTH clans so it shows up in the per-clan
        // event log in the HTML report. One AbsorbedClan entry per inherited settlement (or one
        // summary entry if no settlements were inherited). Mirror entries on the absorbed side.
        if (inheritedSettIds.Count == 0)
        {
            host.LogSettlementEvent(new Clans.SettlementEvent(year, 0,
                Clans.SettlementEventKind.AbsorbedClan, CounterpartyClanId: absorbedId,
                Amount: memberCount, CultivatorsLost: 0));
            absorbed.LogSettlementEvent(new Clans.SettlementEvent(year, 0,
                Clans.SettlementEventKind.MergedAway, CounterpartyClanId: hostId,
                Amount: memberCount, CultivatorsLost: 0));
        }
        else
        {
            foreach (var sid in inheritedSettIds)
            {
                host.LogSettlementEvent(new Clans.SettlementEvent(year, sid,
                    Clans.SettlementEventKind.AbsorbedClan, CounterpartyClanId: absorbedId,
                    Amount: memberCount, CultivatorsLost: 0));
                absorbed.LogSettlementEvent(new Clans.SettlementEvent(year, sid,
                    Clans.SettlementEventKind.MergedAway, CounterpartyClanId: hostId,
                    Amount: memberCount, CultivatorsLost: 0));
            }
        }

        // 9. Retire the absorbed clan — moves to DissolvedClans, removes from world.Clans.
        absorbed.DissolvedDay = new InGameDate(year, 1, 1).TotalDays;
        world.RetireClan(absorbedId);

        // 10. World-level event log line (for the in-game UI consumer; not shown in HTML).
        string details = $"{memberCount} members, {silverTransferred:N0} silver, " +
                         $"{businessesTransferred} biz, {tilesTransferred} tiles, " +
                         $"{settlementsTransferred} settlements";
        world.LogEvent($"The {absorbed.SurName} family (id {absorbedId}) was {reason} by the {host.SurName} family (id {hostId}) — {details}.");
    }
}
