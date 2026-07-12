using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Annual diplomatic tick. Maintains:
///   1. Opinion decay — every clan's stored opinions drift toward 0 each year, faster for
///      larger absolute values (|opinion| / 30 per year, min 1 toward zero once non-zero).
///   2. Decision ticks — every 2-10 years per clan (rolled per-tick for stagger), the clan
///      reviews its opinions and pending-tier votes, potentially promoting to Ally/Enemy or
///      demoting back to None. Status changes require 2 consecutive ticks of matching intent
///      AND mutual-consent (both sides' opinions must satisfy the tier threshold).
///
/// Storage shape: ring buffer of 10 buckets keyed by (year % 10). Each clan lives in the
/// bucket matching its NextDiplomacyTickYear. Each year we process exactly one bucket and
/// reassign processed clans into a future bucket. Cost per year ≈ O(clans_due_this_year),
/// which averages ~clans / 6 (mean reroll = 6 years).
/// </summary>
public sealed class ClanDiplomacySystem : ISimulationSystem, ITimedSystem
{
    public string PerfPrefix => "diplomacy";

    public bool RunDuringWarmup => false;

    // Tier thresholds — opinion at or beyond these triggers a vote toward that status.
    public const int AllyOpinionThreshold = 60;
    public const int EnemyOpinionThreshold = -60;

    // Intent codes for PendingTierVotes.
    private const int IntentNeutral = 0;
    private const int IntentAlly = 1;
    private const int IntentEnemy = 2;

    // Number of consecutive matching ticks required before a status change fires.
    private const int VotesNeededForChange = 2;

    // Decision tick reroll range — after firing, clan's next tick is rolled within this
    // bound from current year. With base 2-10y, the steady-state mean is ~6 years.
    private const int TickRerollMinYears = 2;
    private const int TickRerollMaxYears = 10;

    // Ring-buffer size — keep the modulus aligned with the max reroll year window so any
    // future tick lands in some bucket.
    private const int RingBufferSize = 10;

    private readonly int _seed;
    private int _lastTickedYear = int.MinValue;
    private bool _bucketsInitialized = false;

    /// <summary>Per-year buckets of clan IDs scheduled to tick that year. Index = year % 10.</summary>
    private readonly List<HashSet<int>> _tickBuckets = new(RingBufferSize);

    /// <summary>Cumulative ms by sub-phase so we can see what portion of the diplomacy
    /// system's wall time is opinion decay vs the new sin-scan work vs decision ticks.
    /// Picked up by the perf-capture toggle exactly like other systems' PhaseTimingsMs.</summary>
    public Dictionary<string, double> PhaseTimingsMs { get; } = new();

    public ClanDiplomacySystem(int seed)
    {
        _seed = seed;
        for (int i = 0; i < RingBufferSize; i++) _tickBuckets.Add(new HashSet<int>());
    }

    private void Record(string phase, System.Diagnostics.Stopwatch sw)
    {
        sw.Stop();
        PhaseTimingsMs[phase] = PhaseTimingsMs.GetValueOrDefault(phase) + sw.Elapsed.TotalMilliseconds;
    }

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        if (to.Year == _lastTickedYear) return;
        _lastTickedYear = to.Year;

        // First entry — seed the buckets from every living clan's NextDiplomacyTickYear
        // (set by worldgen to a random year 1..10). Done lazily here so SimulationFactory
        // doesn't need to know about world state.
        if (!_bucketsInitialized) { InitializeBuckets(world, to.Year); _bucketsInitialized = true; }

        // ── PHASE 1: Annual opinion decay + sin regression across all clans ──
        // For each clan, drift opinions toward 0. High-Wrath clans hold grudges longer (decay
        // halved at Wrath 100, unchanged at Wrath 50, faster at Wrath 0). Sin scores also
        // regress 1 step toward 50 each year — without continued reinforcement, personalities
        // normalize over decades.
        //
        // Also: compute world-median TotalCash once so we can apply the "outperforming"
        // virtue event to wealthy clans (-1 Envy if clan silver >= 1.5× median).
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int silverMedian = 0;
        {
            var cashes = new List<int>(world.Clans.Count);
            foreach (var c2 in world.Clans.Values)
            {
                if (c2.DissolvedDay.HasValue) continue;
                cashes.Add(c2.TotalCash(world.Core.Silver, world.Core.Gold));
            }
            if (cashes.Count > 0)
            {
                cashes.Sort();
                silverMedian = cashes[cashes.Count / 2];
            }
        }
        int outperformThreshold = silverMedian + silverMedian / 2;   // 1.5×
        Record("median + outperform setup", sw);
        sw.Restart();

        // ── REGIONAL SCAN: per-region top realm + dominant-clan + max-silver clan ──
        // Drives the cultivator-dominance Pride boost and the wealthy-neighbor Envy/Greed
        // boost. One pass over Foundation+ characters builds the top-realm picture; one
        // pass over clans builds per-region silver. Both used below in the per-clan loop.
        var regionTopRealm = new Dictionary<int, EconomySim.Cultivation.CultivationRealm>();
        var regionTopRealmHoldings = new Dictionary<int, Dictionary<int, int>>();   // region → clan → count at top realm
        foreach (var c in world.LivingCharacters)
        {
            if (c.Realm < EconomySim.Cultivation.CultivationRealm.FoundationEstablishment) continue;
            if (c.AffiliationClanId is not int cid) continue;
            if (!world.Tiles.TryGetValue(c.LocationTileId, out var tile)) continue;
            int rid = tile.RegionId;
            if (!regionTopRealm.TryGetValue(rid, out var curTop) || c.Realm > curTop)
            {
                regionTopRealm[rid] = c.Realm;
                regionTopRealmHoldings[rid] = new Dictionary<int, int> { [cid] = 1 };
            }
            else if (c.Realm == curTop)
            {
                var holdings = regionTopRealmHoldings[rid];
                holdings[cid] = holdings.GetValueOrDefault(cid) + 1;
            }
        }

        // Region silver: track {clansInRegion (with their silver), maxSilver, maxSilverClanId}.
        // A clan is "in" a region if any of its members live there. Same clan can be "in"
        // multiple regions if its members are spread; we credit each region's local stake.
        var regionMaxSilver = new Dictionary<int, int>();
        var regionClanSilver = new Dictionary<int, Dictionary<int, int>>();   // region → clan → silver (latest seen)
        foreach (var clan in world.Clans.Values)
        {
            if (clan.DissolvedDay.HasValue) continue;
            int cash = clan.TotalCash(world.Core.Silver, world.Core.Gold);
            // Pick the clan's home region (cached annually) — keeps the scan O(clans), not O(members).
            int rid = clan.HomeRegionId;
            if (rid < 0) continue;
            if (!regionClanSilver.TryGetValue(rid, out var perClan))
                regionClanSilver[rid] = perClan = new Dictionary<int, int>();
            perClan[clan.Id] = cash;
            if (!regionMaxSilver.TryGetValue(rid, out var curMax) || cash > curMax)
                regionMaxSilver[rid] = cash;
        }
        // Settlements-owned count per clan, precomputed ONCE (one pass over settlements) instead of
        // scanning all settlements inside the per-clan loop below (was O(clans × settlements)).
        // Behavior-IDENTICAL: this pass mutates only opinion/alliance/sin state, never settlement
        // ownership, so every clan sees the same ownership it would have seen scanning live.
        var ownedCountByClan = new Dictionary<int, int>();
        foreach (var s in world.Settlements.Values)
            if (s.OwnerClanId is int oc) ownedCountByClan[oc] = ownedCountByClan.GetValueOrDefault(oc) + 1;

        Record("regional precompute (top realm + max silver)", sw);
        sw.Restart();

        foreach (var clan in world.Clans.Values)
        {
            if (clan.DissolvedDay.HasValue) continue;

            // Wrath modulates negative-opinion decay: high Wrath = slower decay of grudges.
            // Wrath 50 → multiplier 1.0; Wrath 100 → 0.5; Wrath 0 → 1.5. Positive opinions
            // decay at the standard rate regardless of Wrath.
            double wrathMul = 1.0 + (50 - clan.Wrath) / 100.0;   // 0.5 .. 1.5

            if (clan.OpinionOf.Count > 0)
            {
                var toRemove = new List<int>();
                var snapshotKeys = new List<int>(clan.OpinionOf.Keys);
                foreach (var k in snapshotKeys)
                {
                    int v = clan.OpinionOf[k];
                    if (v == 0) { toRemove.Add(k); continue; }
                    double baseDecay = Math.Max(1.0, Math.Abs(v) / 30.0);
                    int absDecay = v < 0
                        ? Math.Max(1, (int)Math.Round(baseDecay * wrathMul))
                        : Math.Max(1, (int)Math.Round(baseDecay));
                    int next = v > 0 ? Math.Max(0, v - absDecay) : Math.Min(0, v + absDecay);
                    if (next == 0) toRemove.Add(k);
                    else clan.OpinionOf[k] = next;
                }
                foreach (var k in toRemove) clan.OpinionOf.Remove(k);
            }

            SinDrift.AnnualRegression(clan);

            int clanSilver = clan.TotalCash(world.Core.Silver, world.Core.Gold);

            // Outperforming-neighbors virtue: wealthy clans don't envy others as much.
            if (silverMedian > 0 && clanSilver >= outperformThreshold)
            {
                SinDrift.OnOutperformingNeighbors(clan);
            }

            // Regional cultivator dominance — Pride boost scaled by how big a share of the
            // region's top-realm cultivators this clan holds. SS clan-of-three holding all 3
            // gets +3 Pride/year; QR clan-of-many holding all gets +1.
            int hrid = clan.HomeRegionId;
            if (hrid >= 0 && regionTopRealm.TryGetValue(hrid, out var topRealm)
                && regionTopRealmHoldings.TryGetValue(hrid, out var holdings)
                && holdings.TryGetValue(clan.Id, out var myTopCount))
            {
                int totalAtTop = 0;
                foreach (var kv in holdings) totalAtTop += kv.Value;
                double ownFraction = totalAtTop > 0 ? (double)myTopCount / totalAtTop : 0;
                SinDrift.OnRegionalCultivatorDominance(clan, ownFraction, (int)topRealm);
            }

            // Wealthy-neighbor observation — Envy + Greed boost if a regional rival is much
            // wealthier than you. Skip if you ARE the wealthiest (covered by Outperforming).
            if (hrid >= 0 && regionMaxSilver.TryGetValue(hrid, out var rmax) && rmax > 0
                && clanSilver < rmax)
            {
                double gap = (double)rmax / Math.Max(1, clanSilver);
                if (gap >= 1.5) SinDrift.OnWealthyNeighborObserved(clan, gap);
            }

            // ── Annual food-stockpile check (Gluttony from BOTH extremes) ──
            // Compute months-of-food-per-eater. Excess (≥24mo) and famine (≤3mo) both push
            // Gluttony up; moderate band pushes it down.
            int eaterCount = 0;
            foreach (var m in world.CharactersOf(clan.Id))
            {
                if (!m.IsAlive) continue;
                if (m.Realm >= EconomySim.Cultivation.CultivationRealm.FoundationEstablishment) continue;
                eaterCount++;
            }
            if (eaterCount > 0)
            {
                int food = clan.TotalOf(world.Core.Food);
                double months = (double)food / eaterCount;
                SinDrift.OnAnnualFoodCheck(clan, months);
            }

            // ── Territorial-loss grudge: any LostToConquest in the last 50 years? ──
            int curYear = to.Year;
            foreach (var ev in clan.SettlementHistory)
            {
                if (ev.Kind != Clans.SettlementEventKind.LostToConquest) continue;
                if (curYear - ev.Year > 50) continue;
                SinDrift.OnTerritorialLossGrudge(clan);
                break;   // one grudge tick per year regardless of how many losses
            }

            // ── Trade-heavy year: ≥10% of this year's income came from selling ──
            long curSelling = clan.CumulativeSilverEarnedSelling;
            long curTotalIncome = clan.CumulativeSilverEarnedSelling
                                + clan.CumulativeTaxRevenueSilver
                                + clan.CumulativeRentReceived
                                + clan.CumulativeWageIncomeSilver
                                + clan.CumulativeSilverMinedSilver
                                + clan.CumulativeSilverFromBanditry
                                + clan.CumulativeSilverFromFeeShare
                                + clan.CumulativeSilverFromConsignFee
                                + clan.CumulativeSilverFromMarketTax;
            long dSelling = curSelling - clan.LastYearCumEarnedSelling;
            long dTotal = curTotalIncome - clan.LastYearCumTotalIncome;
            if (dTotal > 0 && dSelling * 10 >= dTotal)
                SinDrift.OnTradeHeavyYear(clan);
            clan.LastYearCumEarnedSelling = curSelling;
            clan.LastYearCumTotalIncome = curTotalIncome;

            // ── Pride from settlements owned ── (count precomputed above — identical value)
            int ownedCount = ownedCountByClan.GetValueOrDefault(clan.Id);
            if (ownedCount >= 3) SinDrift.OnSettlementsOwned(clan, ownedCount);

            // ── Envy from neighbor breakthroughs in own region (FE..NS only) ──
            // Fires AT MOST ONCE per clan per year regardless of how many breakthroughs the
            // region saw. Previous "fire per breakthrough" added 5-10+ Envy/year per clan and
            // ceiling-locked the global average at ~88 by Y100. Single-fire keeps the signal
            // meaningful without saturating.
            if (hrid >= 0
                && world.BreakthroughRegionsThisYear.TryGetValue(hrid, out var bset)
                && bset.Count > 0
                && !bset.Contains(clan.Id))
            {
                SinDrift.OnNeighborBreakthroughObserved(clan);
            }

            // ── Sentiment-decline check: current sentiment vs 10-year rolling average ──
            // Need at least 5 prior years of history to have a meaningful baseline. Fires
            // when current sentiment is at least 3 points below the average — small enough
            // to catch real declines, large enough to ignore year-to-year noise.
            var sentHist = clan.RecentSentimentHistory;
            if (sentHist.Count >= 5)
            {
                double sum = 0;
                foreach (var s in sentHist) sum += s;
                double avg = sum / sentHist.Count;
                if (clan.Sentiment < avg - 3.0)
                    SinDrift.OnSentimentDeclined(clan);
            }
            // Push current sentiment into history; trim to 10 entries.
            sentHist.Add(clan.Sentiment);
            if (sentHist.Count > 10) sentHist.RemoveAt(0);
        }

        // Clear per-year breakthrough tracking — next CultivationSystem pass refills it.
        world.BreakthroughRegionsThisYear.Clear();
        Record("per-clan annual scan (decay + sin events)", sw);
        sw.Restart();

        // ── PHASE 2: Decision ticks for clans in this year's bucket ──
        int bucketIdx = ((to.Year % RingBufferSize) + RingBufferSize) % RingBufferSize;
        var bucket = _tickBuckets[bucketIdx];
        if (bucket.Count == 0) { Record("decision ticks", sw); return; }

        // Snapshot the bucket since we'll mutate it during reroll.
        var dueClans = new List<int>(bucket);
        bucket.Clear();

        foreach (var clanId in dueClans)
        {
            if (!world.Clans.TryGetValue(clanId, out var clan)) continue;
            if (clan.DissolvedDay.HasValue) continue;
            RunDecisionTick(world, clan, to.Year);
            world.CumulativeDiplomacyTicksFired++;

            // Reroll next tick year and place in the corresponding future bucket.
            var rng = new Random(HashCode.Combine(_seed, clan.Id, to.Year));
            int rerollOffset = rng.Next(TickRerollMinYears, TickRerollMaxYears + 1);
            clan.NextDiplomacyTickYear = to.Year + rerollOffset;
            int futureIdx = ((clan.NextDiplomacyTickYear % RingBufferSize) + RingBufferSize) % RingBufferSize;
            _tickBuckets[futureIdx].Add(clan.Id);
        }
        Record("decision ticks", sw);
    }

    /// <summary>One clan's diplomatic review. For every other clan with non-zero opinion,
    /// compute the "candidate intent" (Ally / Enemy / Neutral) based on this clan's opinion
    /// AND the target's reciprocal opinion. Compare to current formal status. If the candidate
    /// matches the pending vote, increment count and fire status change on threshold; otherwise
    /// reset the pending vote.</summary>
    private void RunDecisionTick(GameWorld world, Clan clan, int year)
    {
        // Snapshot keys we'll evaluate. Include current AlliedClans + EnemyClans so we can
        // also vote to DEMOTE relationships whose underlying opinion has fallen.
        var targets = new HashSet<int>();
        foreach (var k in clan.OpinionOf.Keys) targets.Add(k);
        foreach (var k in clan.AlliedClans) targets.Add(k);
        foreach (var k in clan.EnemyClans) targets.Add(k);

        var votesToRemove = new List<int>();
        foreach (var tid in targets)
        {
            if (tid == clan.Id) continue;
            if (!world.Clans.TryGetValue(tid, out var other)) { votesToRemove.Add(tid); continue; }
            if (other.DissolvedDay.HasValue) { votesToRemove.Add(tid); continue; }

            int myOpinion = clan.OpinionFor(tid);
            int theirOpinion = other.OpinionFor(clan.Id);
            int candidate = ComputeCandidateIntent(myOpinion, theirOpinion);

            // Current formal status from clan's POV:
            int currentStatus = clan.AlliedClans.Contains(tid) ? IntentAlly
                              : clan.EnemyClans.Contains(tid) ? IntentEnemy
                              : IntentNeutral;

            if (candidate == currentStatus)
            {
                // No change wanted — clear any pending vote.
                votesToRemove.Add(tid);
                continue;
            }

            // Candidate differs from current. Check pending vote.
            if (clan.PendingTierVotes.TryGetValue(tid, out var pending) && pending.Intent == candidate)
            {
                int newCount = pending.Count + 1;
                if (newCount >= VotesNeededForChange)
                {
                    ApplyStatusChange(world, clan, other, currentStatus, candidate, year);
                    votesToRemove.Add(tid);
                }
                else
                {
                    clan.PendingTierVotes[tid] = (candidate, newCount);
                }
            }
            else
            {
                clan.PendingTierVotes[tid] = (candidate, 1);
            }
        }

        // Cleanup stale pending votes (deceased targets / matched-current cases).
        foreach (var k in votesToRemove) clan.PendingTierVotes.Remove(k);
    }

    /// <summary>Compute candidate intent. ALLIES require mutual consent (both A→B and B→A
    /// at the ally threshold) — alliance is a pact and both sides must agree. ENEMIES are
    /// asymmetric: this clan's view alone is enough. A may declare B an enemy without B
    /// reciprocating; B might still be neutral toward A. Each side tracks its own enmities.</summary>
    private static int ComputeCandidateIntent(int myOpinion, int theirOpinion)
    {
        if (myOpinion >= AllyOpinionThreshold && theirOpinion >= AllyOpinionThreshold)
            return IntentAlly;
        if (myOpinion <= EnemyOpinionThreshold)
            return IntentEnemy;
        return IntentNeutral;
    }

    /// <summary>Apply a formal-status change. Allies are symmetric (both sides updated).
    /// Enemies are asymmetric — only the deciding clan's enmity set is touched; the target
    /// may or may not reciprocate when their own decision tick fires. Drives diagnostic
    /// counters and a world event log entry.</summary>
    private void ApplyStatusChange(GameWorld world, Clan a, Clan b, int fromStatus, int toStatus, int year)
    {
        // Strip old status. Allies symmetric; enemies asymmetric.
        if (fromStatus == IntentAlly)
        {
            a.AlliedClans.Remove(b.Id);
            b.AlliedClans.Remove(a.Id);
            world.CumulativeAlliancesBroken++;
        }
        else if (fromStatus == IntentEnemy)
        {
            a.EnemyClans.Remove(b.Id);
            world.CumulativeEnemiesResolved++;
        }

        // Apply new status.
        if (toStatus == IntentAlly)
        {
            a.AlliedClans.Add(b.Id);
            b.AlliedClans.Add(a.Id);
            // Drop stale enemy on this side; do NOT touch b's enemy list (b's enmity is its own).
            a.EnemyClans.Remove(b.Id);
            world.CumulativeAlliancesFormed++;
            // Virtue event: alliance formation softens both sides (Pride, Wrath).
            SinDrift.OnAllianceFormed(a, b);
            world.LogEvent($"{a.SurName} clan and {b.SurName} clan declared a formal alliance.");
        }
        else if (toStatus == IntentEnemy)
        {
            a.EnemyClans.Add(b.Id);
            // If a was b's ally, that pact dissolves on BOTH sides (alliance is symmetric).
            if (a.AlliedClans.Remove(b.Id)) { b.AlliedClans.Remove(a.Id); world.CumulativeAlliancesBroken++; }
            world.CumulativeEnemiesDeclared++;
            world.LogEvent($"{a.SurName} clan declared {b.SurName} clan a sworn enemy.");
        }
        // toStatus == IntentNeutral: already stripped above; nothing to add.
    }

    /// <summary>Seed the ring buffer from every living clan's NextDiplomacyTickYear. Worldgen
    /// rolls that value to 1..10 for each clan, so the buckets get a uniform initial fill.</summary>
    private void InitializeBuckets(GameWorld world, int currentYear)
    {
        foreach (var bucket in _tickBuckets) bucket.Clear();
        foreach (var clan in world.Clans.Values)
        {
            if (clan.DissolvedDay.HasValue) continue;
            int target = clan.NextDiplomacyTickYear;
            if (target <= 0) target = currentYear + 1;  // safety net
            int idx = ((target % RingBufferSize) + RingBufferSize) % RingBufferSize;
            _tickBuckets[idx].Add(clan.Id);
        }
    }
}
