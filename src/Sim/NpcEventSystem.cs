using System.Collections.Concurrent;
using EconomySim.Characters;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.World;
using EconomySim.Worldgen;

namespace EconomySim.Sim;

/// <summary>
/// Fused per-character events: aging/disease, hunger, marriage, and birth — all in a single
/// monthly tick.
///
/// The old design ran four separate ISimulationSystems, each iterating the full living-character
/// set, filtering, and re-grouping. That meant ~4 dictionary enumerations of 64k characters
/// every month with most of each character's data getting evicted from CPU cache between
/// passes. This system does ONE traversal that builds all the per-system groupings at once,
/// then runs each phase's work in parallel on those shared groupings.
///
/// Phase layout per tick:
///   A) Single sequential pass over LivingCharacters — populate:
///        membersByClan, menByRegion, womenByRegion, dueMothers
///   B) Parallel batched work, in the SAME logical order as the old systems:
///        1. Lifecycle aging (chunked parallel) → deaths (collected)
///        2. Apply lifecycle deaths (serial)
///        3. Hunger per-clan (parallel)         → deaths (collected)
///        4. Apply hunger deaths (serial)
///        5. Marriage per-region (parallel)     → pairs (collected)
///        6. Apply marriages (serial — Marriage.Wed mutates clan/location indices)
///        7. Births: pregnancy roll (sequential for now — allocation-heavy, GC-unfriendly in parallel)
///
/// Determinism: each parallel work-unit (chunk / clan / region) creates a local Random seeded
/// from (systemSeed, unit-key, monthKey). Same seed + same world → identical outcome
/// regardless of scheduler.
/// </summary>
public sealed class NpcEventSystem : ISimulationSystem, ITimedSystem
{
    // ── Lifecycle constants ──
    private const double ElderVitalityDrainChancePerMonth = 0.12;
    private const int ElderVitalityDrainMin = 2;
    private const int ElderVitalityDrainMax = 5;
    private const int VitalityWeakThreshold = 50;
    private const int VitalityCriticalThreshold = 20;
    private const double InfantDiseaseChancePerMonth = 0.0025;
    private const double ChildDiseaseChancePerMonth = 0.0004;
    private const double AdolescentDiseaseChancePerMonth = 0.00015;
    private const double AdultDiseaseChancePerMonth = 0.00009;
    private const double ElderDiseaseChancePerMonth = 0.0004;
    public const int MortalityGracePeriodYears = 200;

    // ── Hunger constants ──
    private const int FedHungerDelta = -10;
    private const int StarvingHungerDelta = 20;
    private const int CriticalHunger = 80;
    private const int HighHunger = 60;

    /// <summary>Master switch for disease deaths. Currently OFF — the per-char monthly disease
    /// roll was the dominant RNG cost in the hot path. We removed it to ship perf wins; a
    /// better disease system (e.g. plagues at the settlement level, not individual rolls) will
    /// be added later. When false, no disease deaths occur; chars only die of old age, hunger,
    /// banditry, or tribulation.</summary>
    private const bool DiseaseEnabled = false;
    private const int MoodLossThreshold = 40;
    private const int HealthDamageCritical = 2;
    private const int HealthDamageHigh = 1;

    // ── Marriage constants ──
    private const double PerTickMatchAttemptChance = 0.15;

    // ── Birth constants ──
    private const double BasePregnancyChance = 0.30;

    private readonly int _seed;
    private readonly NameGenerator _names;
    private int _lastTickedMonthIndex = int.MinValue;
    private int _lastAgedYear = int.MinValue;

    // ── Phase 1 perf: pre-allocated buffer pools, reused across ticks instead of allocating
    // fresh Lists/Dicts every month. At 80-100k pop these allocations were causing measurable
    // GC pressure. Buffers Clear()'d at the start of each TickOnce; sized once on demand.
    private readonly Dictionary<int, List<Character>> _menByRegion = new();
    private readonly Dictionary<int, List<Character>> _womenByRegion = new();
    // (_dueMothers removed — the new scheduled-births model in Phase B4 reads directly from
    // GameWorld._pregnancySlots / _noBabySlots instead of rebuilding a list every tick.)
    private readonly Dictionary<int, Dictionary<int, int>> _residentsBySettlement = new();

    // Sub-phase tick accumulators for B1+B2 per-char events. Updated atomically via
    // Interlocked.Add from the parallel per-clan loop using Stopwatch.GetTimestamp() boundaries.
    // GetTimestamp() is a ~30ns syscall, so 4 measurements per clan-tick × 152 clans × 12000
    // months ≈ 22M timestamps ≈ ~1s overhead per 1000y run — cheap enough.
    private long _b12HungerSetupTicks;   // eater indices + food consume + cloth + pill distribution
    private long _b12SentimentTicks;     // sentiment asymmetric update
    private long _b12StarvSelectTicks;   // shortage detection + starvation sampling
    private long _b12CharLoopTicks;      // per-character event loop (old age / disease / hunger / elder)
    private const long _b12ShufFisherSwaps = 0;  // (Fisher-Yates eliminated)
    private long _b12CharsVisited;     // total char iterations
    private long _b12CharsFastPath;    // chars processed in "all fed" branch (no shuffle)
    private long _b12CharsShortagePath;// chars processed in shortage branch
    private long _b12DiseaseRolls;     // RNG rolls actually executed (post grace + non-fatal age)
    private long _b12ElderChecks;      // chars who hit the elder vitality branch

    /// <summary>Accumulated wall-clock time per sub-phase across all ticks. Useful for finding
    /// which slice of this system is the actual bottleneck.</summary>
    public Dictionary<string, double> PhaseTimingsMs { get; } = new();
    public string PerfPrefix => "event";

    /// <summary>Skip warmup so the pre-game world isn't ticked with hunger-driven deaths. (Old
    /// HungerSystem opted out of warmup; merged system inherits that.)</summary>
    public bool RunDuringWarmup => false;

    /// <summary>True once the fertility scheduler has done its initial seeding pass over the
    /// existing married women. Set at first tick; never reset. Worldgen creates marriages
    /// before any tick fires, so this catches all founder couples in one batch.</summary>
    private bool _fertilityScheduleSeeded;

    /// <summary>The last sim YEAR for which we ran the scheduled-births annual pass. Births
    /// fire once per year (on the first month-tick where year != _lastBirthYearProcessed),
    /// not monthly. Marriage/death events still trigger immediate schedule updates.</summary>
    private int _lastBirthYearProcessed = int.MinValue;

    public NpcEventSystem(int seed = 0)
    {
        _seed = seed == 0 ? Environment.TickCount : seed;
        _names = new NameGenerator(new Random(_seed ^ 0x5BD1E995));
    }


    private void Record(string phase, System.Diagnostics.Stopwatch sw)
    {
        sw.Stop();
        PhaseTimingsMs[phase] = PhaseTimingsMs.GetValueOrDefault(phase) + sw.Elapsed.TotalMilliseconds;
    }

    /// <summary>Cumulative B1+B2 sub-phase profile: ticks for setup/shuffle/loop and counts of
    /// branches taken. Test rig calls this once at end of run to print the breakdown.</summary>
    public (long hungerSetupTicks, long sentimentTicks, long starvSelectTicks, long charLoopTicks,
            long charsVisited, long charsFastPath, long charsShortagePath,
            long diseaseRolls, long elderChecks, long fisherSwaps) GetB12Profile() =>
        (_b12HungerSetupTicks, _b12SentimentTicks, _b12StarvSelectTicks, _b12CharLoopTicks,
         _b12CharsVisited, _b12CharsFastPath, _b12CharsShortagePath,
         _b12DiseaseRolls, _b12ElderChecks, _b12ShufFisherSwaps);

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        int month = MonthIndex(to);
        if (month == _lastTickedMonthIndex) return;
        if (_lastTickedMonthIndex == int.MinValue) { _lastTickedMonthIndex = month; _lastAgedYear = to.Year; return; }
        int monthsElapsed = month - _lastTickedMonthIndex;
        _lastTickedMonthIndex = month;

        // Once-per-year aging pass: refresh c.Age on every living character. The hot per-tick
        // loops read this cached field instead of recomputing age from BirthDate every tick.
        if (to.Year > _lastAgedYear)
        {
            var swAge = System.Diagnostics.Stopwatch.StartNew();
            // Materialize once so Parallel.For can partition over an array (cheaper than the
            // generic IEnumerable partitioner for a large source).
            var livingArr = world.LivingCharacters.ToArray();

            // ── Pass 1: Age refresh — trivially parallel (per-char writes, no shared state) ──
            System.Threading.Tasks.Parallel.For(0, livingArr.Length, i =>
            {
                livingArr[i].Age = livingArr[i].AgeIn(to);
            });
            _lastAgedYear = to.Year;

            // Settlement market-flow snapshot — close out the year. Sequential; trivial work.
            foreach (var s in world.Settlements.Values)
            {
                s.LastYearMarketSilverFlow = s.CumulativeMarketSilverFlow - s.YearStartMarketFlowSnapshot;
                s.YearStartMarketFlowSnapshot = s.CumulativeMarketSilverFlow;
            }

            // ── Pass 2: per-clan annual recompute (clanVitSum + foragers) — parallel via
            // thread-local aggregation. Each worker thread accumulates into its own private
            // dicts; the localFinally callback merges them into the shared totals under a lock.
            // Per-char write contention is ZERO because each thread only mutates its own dicts.
            var clanVitSum = new Dictionary<int, (double sum, int count, int cultivators, long combatStrength, int foundationPlus)>();
            var foragersAgg = new Dictionary<int, Dictionary<int, (int Count, int AnchorTileId)>>();
            foreach (var clan in world.Clans.Values)
            {
                clan.ForagersBySettlement.Clear();
                clan.IdleCultivatorsBySettlement.Clear();
            }

            var mergeLock = new object();
            System.Threading.Tasks.Parallel.ForEach(
                livingArr,
                () => (Vit: new Dictionary<int, (double sum, int count, int cultivators, long combatStrength, int foundationPlus)>(),
                       Foragers: new Dictionary<int, Dictionary<int, (int Count, int AnchorTileId)>>(),
                       IdleCults: new Dictionary<int, Dictionary<int, (int Count, int AnchorTileId)>>()),
                (c, _, local) =>
                {
                    if (c.AffiliationClanId is not int cid) return local;
                    bool isCultivator = LifeStages.FromAge(c.Age) >= LifeStage.Adult
                        && c.TalentTier >= TalentTier.Earth;
                    bool isFoundationPlus = c.Realm >= CultivationRealm.FoundationEstablishment;
                    long strength = BanditrySystem.RealmCombatStrength(c.Realm, c.SubStage);
                    var prev = local.Vit.GetValueOrDefault(cid);
                    local.Vit[cid] = (prev.sum + c.Vitality, prev.count + 1,
                                      prev.cultivators + (isCultivator ? 1 : 0),
                                      prev.combatStrength + strength,
                                      prev.foundationPlus + (isFoundationPlus ? 1 : 0));

                    if (c.LocationSettlementId is int sid && c.Job.Kind == JobKind.Idle)
                    {
                        if (!local.Foragers.TryGetValue(cid, out var clanForagers))
                            local.Foragers[cid] = clanForagers = new();
                        if (clanForagers.TryGetValue(sid, out var bucket))
                            clanForagers[sid] = (bucket.Count + 1, bucket.AnchorTileId);
                        else
                            clanForagers[sid] = (1, c.LocationTileId);

                        // Mystical-Herb foraging: ONLY idle cultivators count — must have broken
                        // through to QiRefining or higher (not just Earth+ talent kids). Earth-tier
                        // kids still at Mortal realm don't yet sense mystical herbs; they need real
                        // qi to find them. Tracked separately so SettlementForage can roll the
                        // rare-find chance per actual cultivator.
                        if (c.Realm >= CultivationRealm.QiRefining)
                        {
                            if (!local.IdleCults.TryGetValue(cid, out var clanIdleCults))
                                local.IdleCults[cid] = clanIdleCults = new();
                            if (clanIdleCults.TryGetValue(sid, out var b2))
                                clanIdleCults[sid] = (b2.Count + 1, b2.AnchorTileId);
                            else
                                clanIdleCults[sid] = (1, c.LocationTileId);
                        }
                    }
                    return local;
                },
                local =>
                {
                    lock (mergeLock)
                    {
                        foreach (var (cid, v) in local.Vit)
                        {
                            var prev = clanVitSum.GetValueOrDefault(cid);
                            clanVitSum[cid] = (prev.sum + v.sum, prev.count + v.count,
                                               prev.cultivators + v.cultivators,
                                               prev.combatStrength + v.combatStrength,
                                               prev.foundationPlus + v.foundationPlus);
                        }
                        foreach (var (cid, threadClanForagers) in local.Foragers)
                        {
                            if (!world.Clans.TryGetValue(cid, out var fClan)) continue;
                            foreach (var (sid, bucket) in threadClanForagers)
                            {
                                if (fClan.ForagersBySettlement.TryGetValue(sid, out var existing))
                                    fClan.ForagersBySettlement[sid] = (existing.Count + bucket.Count, existing.AnchorTileId);
                                else
                                    fClan.ForagersBySettlement[sid] = bucket;
                            }
                        }
                        foreach (var (cid, threadIdleCults) in local.IdleCults)
                        {
                            if (!world.Clans.TryGetValue(cid, out var fClan)) continue;
                            foreach (var (sid, bucket) in threadIdleCults)
                            {
                                if (fClan.IdleCultivatorsBySettlement.TryGetValue(sid, out var existing))
                                    fClan.IdleCultivatorsBySettlement[sid] = (existing.Count + bucket.Count, existing.AnchorTileId);
                                else
                                    fClan.IdleCultivatorsBySettlement[sid] = bucket;
                            }
                        }
                    }
                });
            foreach (var clan in world.Clans.Values)
            {
                if (!clanVitSum.TryGetValue(clan.Id, out var v) || v.count == 0)
                {
                    clan.AvgVitality = 100.0;
                    clan.AdultCultivatorCount = 0;
                    clan.FoundationPlusCount = 0;
                    clan.CombatStrength = 0L;
                    clan.RecentPeakPopulationCount = 0;
                    clan.AnnualForeignTradeVolume = 0;   // can't be charged if no members
                    continue;
                }
                clan.AvgVitality = v.sum / v.count;
                clan.AdultCultivatorCount = v.cultivators;
                clan.FoundationPlusCount = v.foundationPlus;
                clan.CombatStrength = v.combatStrength;

                // Planning-population anchor: latch up immediately on growth (clan adds members
                // → trade thresholds rise this year). On shrinkage, halve the gap toward current
                // each year — so a 2-year dip from 1000→600 keeps the peak at 800 → 700 → 650
                // rather than crashing to 600 immediately. Stops the "pop-dip → panic-dump
                // food → can't rebuy when pop rebounds" oscillation cycle.
                int currentPop = v.count;
                if (currentPop >= clan.RecentPeakPopulationCount)
                    clan.RecentPeakPopulationCount = currentPop;
                else
                    clan.RecentPeakPopulationCount -= Math.Max(1, (clan.RecentPeakPopulationCount - currentPop) / 2);

                // Refresh home region from first owned tile (or first member's tile as fallback).
                // Drives "foreign trade" detection in PostSellListing/BuyFromMarket.
                clan.HomeRegionId = ResolveHomeRegion(world, clan);

                // Annual foreign-trade fee — 10% of this year's volume, redistributed to
                // neighbors via the normal fee mechanism (silver stays in circulation).
                if (clan.AnnualForeignTradeVolume > 0)
                {
                    int fee = (int)(clan.AnnualForeignTradeVolume / 10);
                    int silverHave = clan.TotalCash(world.Core.Silver, world.Core.Gold);
                    int actualFee = Math.Min(fee, silverHave);
                    if (actualFee > 0)
                    {
                        clan.TryConsumeAggregate(world.Core.Silver, actualFee);
                        clan.CumulativeSilverPaidAsForeignTradeFee += actualFee;
                        PlayerActions.DistributeFeeToNeighbors(world, clan, actualFee);
                    }
                    clan.CumulativeForeignTradeVolume += clan.AnnualForeignTradeVolume;
                    clan.AnnualForeignTradeVolume = 0;
                }
                // Asymmetric desire update — fast climb when frail, slow decay when healthy.
                // BASELINE: PillDesire never drops below 10 — clans always want SOME preparedness
                // stockpile, even when vitality is healthy. Spikes when vitality drops below 90.
                const double Baseline = 10.0;
                if (clan.AvgVitality < 90)
                    clan.PillDesire = Math.Min(100.0, clan.PillDesire + (90 - clan.AvgVitality) * 0.5);
                else
                    clan.PillDesire = Math.Max(Baseline, clan.PillDesire - 0.5);
            }

            // ── Refresh world avg silver-per-capita + sorted distribution for Mystical-Herb
            // sell-vs-keep decision. Per-capita = clan silver / (chars + mortal pop). Sorted
            // ascending so a quick binary search finds the percentile of any clan's value.
            world.ClanSilverPerCapitaSorted.Clear();
            double totalSilverPerCap = 0;
            int clansWithPop = 0;
            foreach (var clan in world.Clans.Values)
            {
                if (clan.DissolvedDay.HasValue) continue;
                int pop = world.CharactersOf(clan.Id).Count + clan.MortalPop.Total;
                if (pop <= 0) continue;
                int silver = clan.TotalCash(world.Core.Silver, world.Core.Gold);
                double spc = (double)silver / pop;
                world.ClanSilverPerCapitaSorted.Add(spc);
                totalSilverPerCap += spc;
                clansWithPop++;
            }
            world.WorldAvgSilverPerCapita = clansWithPop > 0 ? totalSilverPerCap / clansWithPop : 0;
            world.ClanSilverPerCapitaSorted.Sort();

            RebuildHaulerCaches(world);

            // Periodic mark-sweep of orphaned unique-item instances. Unique crafted items (artifacts)
            // are added to world.ItemInstances but never removed, so dissolved/dropped ones dangle
            // forever — an unbounded leak with cumulative crafting. Every 25y amortizes the O(n) sweep.
            if (to.Year % 25 == 0) world.GarbageCollectItemInstances();

            Record("Annual aging pass", swAge);
        }

        for (int m = 0; m < monthsElapsed; m++)
            TickOnce(world, to, month - monthsElapsed + 1 + m);
    }

    private void TickOnce(GameWorld world, InGameDate today, int monthKey)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Marriage matching runs QUARTERLY (months 1/4/7/10) — people don't propose every
        // month in any real-world simulation, and at scale this saves ~1s on a 100y run.
        // Phase A (build pools) + Phase B3 (matching) skip together; Phase B1/B2 (lifecycle)
        // and B4 (births) still run every month for hunger + scheduled birth responsiveness.
        bool runMarriage = (today.Month == 1 || today.Month == 4 || today.Month == 7 || today.Month == 10);

        // ════════════ PHASE A: build marriage pools (parallel per-clan) ═══════════════════
        // Iterate clans in parallel — each clan's filtering is independent. Per-clan thread
        // builds thread-local marriage buckets, then merge serially.
        // (Pregnancy due-mothers list was removed — Phase B4 now uses the ring-buffer
        // fertility schedule on GameWorld directly.)
        var menByRegion = _menByRegion;
        var womenByRegion = _womenByRegion;
        if (runMarriage)
        {
            var clanIdsForA = world.Clans.Keys.ToArray();
            var perClanA = new (Dictionary<int, List<Character>>? men,
                                Dictionary<int, List<Character>>? women)[clanIdsForA.Length];

            System.Threading.Tasks.Parallel.For(0, clanIdsForA.Length, idx =>
            {
                int clanId = clanIdsForA[idx];
                bool isPlayerClan = clanId == world.PlayerClanId;
                Dictionary<int, List<Character>>? localMen = null;
                Dictionary<int, List<Character>>? localWomen = null;

                foreach (var c in world.CharactersOf(clanId))
                {
                    // Marriage pool — NPC singles of adult age in a known region.
                    if (!isPlayerClan && !c.IsMarried && LifeStages.FromAge(c.Age) >= LifeStage.Adult)
                    {
                        int region = RegionOf(world, c);
                        if (region >= 0)
                        {
                            Dictionary<int, List<Character>> bucket;
                            if (c.Gender == Gender.Male) bucket = localMen ??= new();
                            else bucket = localWomen ??= new();
                            if (!bucket.TryGetValue(region, out var list))
                                bucket[region] = list = new List<Character>();
                            list.Add(c);
                        }
                    }
                }
                perClanA[idx] = (localMen, localWomen);
            });

            // Serial merge into the POOLED buffers (cleared on entry). Avoids allocating fresh
            // Dictionary/List instances every month.
            foreach (var list in menByRegion.Values) list.Clear();
            foreach (var list in womenByRegion.Values) list.Clear();
            for (int idx = 0; idx < clanIdsForA.Length; idx++)
            {
                var (m, w) = perClanA[idx];
                if (m is not null)
                    foreach (var (region, list) in m)
                    {
                        if (!menByRegion.TryGetValue(region, out var dest))
                            menByRegion[region] = dest = new List<Character>(list.Count);
                        dest.AddRange(list);
                    }
                if (w is not null)
                    foreach (var (region, list) in w)
                    {
                        if (!womenByRegion.TryGetValue(region, out var dest))
                            womenByRegion[region] = dest = new List<Character>(list.Count);
                        dest.AddRange(list);
                    }
            }

            Record("A: build groupings", sw);
        }

        // ════════════ PHASE B1+B2 FUSED: per-clan, per-character monthly events ═══════════
        // For each living character we visit them ONCE and run all per-character events with
        // cheap filters first (skip expensive logic when the filter says "not applicable"):
        //   1) age >= NaturalDeathAge        → instant OldAge death
        //   2) disease roll (past grace yr)  → instant Disease death
        //   3) hunger (fed/not-fed)          → hunger meter + starvation damage
        //   4) elder-only vitality decay     → vitality drain + health bleed
        //   5) final health check            → death from accumulated damage (Hunger cause)
        // Member lists come from the incremental _livingByClan via CharactersOf — no copy.
        sw.Restart();
        var clanIds = world.Clans.Keys.Where(id => world.CharactersOf(id).Count > 0).ToArray();

        var deaths = new ConcurrentBag<(Character c, DeathCause cause, string? clanName)>();
        if (clanIds.Length > 0)
        {
            int eventSeed = HashCode.Combine(_seed, 0xF00D, monthKey);
            bool diseaseActive = today.Year > MortalityGracePeriodYears;

            // ── Housing-crowding precompute (PER REGION, from authoritative clan.MortalPop) ──
            // Read-only in the parallel loop below, where it scales each clan's sentiment (and
            // thus fertility). Housing is the PRIMARY population cap: as a region's settlements
            // fill, resident clans' sentiment falls and births taper, so population settles near
            // the housing capacity (~100M world-wide) instead of overshooting into famine.
            // We bucket by REGION (not per settlement) because the per-settlement MortalPopByClan
            // breakdown isn't maintained by the bulk demographic engine — clan.MortalPop is the
            // authoritative count, and clan.HomeRegionId is refreshed annually. Region housing =
            // sum of its settlements' capacity; region pop = sum of home-region clans' mortals.
            var regionHousing = new Dictionary<int, double>();
            foreach (var sett in world.Settlements.Values)
            {
                if (sett.HousingCapacity <= 0) continue;
                if (!world.Tiles.TryGetValue(sett.TileId, out var stile)) continue;
                regionHousing[stile.RegionId] = regionHousing.GetValueOrDefault(stile.RegionId) + sett.HousingCapacity;
            }
            var regionPop = new Dictionary<int, long>();
            foreach (var c in world.Clans.Values)
            {
                long pop = c.MortalPop.Total;
                if (pop > 0) regionPop[c.HomeRegionId] = regionPop.GetValueOrDefault(c.HomeRegionId) + pop;
            }
            var regionCrowding = new Dictionary<int, double>();
            foreach (var (rid, pop) in regionPop)
                regionCrowding[rid] = pop / Math.Max(1.0, regionHousing.GetValueOrDefault(rid));

            System.Threading.Tasks.Parallel.For(0, clanIds.Length, idx =>
            {
                int clanId = clanIds[idx];
                var members = world.CharactersOf(clanId);
                if (!world.Clans.TryGetValue(clanId, out var clan)) return;
                if (members.Count == 0) return;

                var rng = new Random(HashCode.Combine(eventSeed, clanId));

                long tPhaseStart = System.Diagnostics.Stopwatch.GetTimestamp();

                // Hunger pre-pass: clan attempts to consume one food per non-Core eater. With
                // mortals abstracted, eaters = (per-char non-Core members) + (entire MortalPop —
                // mortals never reach Core). Cultivators above Core sustain on qi.
                int aliveCount = members.Count;
                // First just COUNT non-Core eaters — most ticks (~95%) have no food shortage,
                // in which case the index list is unused. Pre-allocating it was the dominant
                // allocation on this hot path (~9M lists, 720MB GC over 500y). Build the
                // index list LAZILY only when shortage is detected below.
                int perCharEaters = 0;
                for (int mi = 0; mi < aliveCount; mi++)
                {
                    if (members[mi].Realm < CultivationRealm.CoreFormation)
                        perCharEaters++;
                }
                List<int>? eaterIndices = null;
                int mortalPopEaters = clan.MortalPop.Total;
                int totalEaters = perCharEaters + mortalPopEaters;
                if (totalEaters == 0) return;

                int eaten = totalEaters > 0
                    ? clan.TryConsumeAggregate(world.Core.Food, totalEaters)
                    : 0;

                // Famine deaths on the abstract pop — if the clan failed to feed everyone,
                // a portion of MortalPop dies of hunger. Per-char hunger is handled below by
                // the per-character loop; this is the abstract layer's equivalent.
                if (mortalPopEaters > 0 && eaten < totalEaters)
                {
                    int unfed = totalEaters - eaten;
                    // Apportion the famine deaths between per-char and mortal-pop proportionally.
                    int mortalUnfed = (int)((long)unfed * mortalPopEaters / totalEaters);
                    if (mortalUnfed > 0)
                    {
                        // ~5% of unfed mortals die in a single starvation month (matches the per-char
                        // health-drain → death rate over a few months of failure).
                        int famineDeaths = System.Math.Max(1, mortalUnfed / 20);
                        famineDeaths = System.Math.Min(famineDeaths, mortalPopEaters);
                        // Weight deaths toward children + elders (frail brackets), spare adults.
                        int killC = System.Math.Min(famineDeaths * 4 / 10, clan.MortalPop.Child);
                        int killE = System.Math.Min(famineDeaths * 3 / 10, clan.MortalPop.Elder);
                        int killA = System.Math.Min(famineDeaths - killC - killE, clan.MortalPop.Adult);
                        clan.MortalPop.Remove(MortalAgeBracket.Child, killC);
                        clan.MortalPop.Remove(MortalAgeBracket.Elder, killE);
                        clan.MortalPop.Remove(MortalAgeBracket.Adult, killA);
                        int totalKilled = killC + killE + killA;
                        clan.MortalDeathsHunger += totalKilled;
                        // World-level CumulativeDeathsHunger is a property (no Interlocked-friendly
                        // backing field) and we're in a parallel-per-clan loop — skip the world
                        // counter here. Per-clan totals can be summed at report time if needed.
                    }
                }
                // Cap perCharEaters into the legacy local name for the rest of the function
                // below, which still operates on per-character eater indices for starvation
                // sampling + per-char death rolls.
                int eaterCount = perCharEaters;

                // Food crisis cooldown — if intake fell below 50% of need this is a true famine,
                // not just a tight month. Lock food sells for 12 months. Otherwise tick the
                // existing cooldown down. The lockout is read by NpcFamilyAi.GatherTradeIntents
                // to suppress food sell intents — a starving clan should NEVER be on the sell
                // side of the food market even if a brief windfall makes it look surplus.
                if (eaterCount > 0 && eaten < eaterCount / 2)
                    clan.FoodCrisisCooldownMonths = 12;
                else if (clan.FoodCrisisCooldownMonths > 0)
                    clan.FoodCrisisCooldownMonths--;

                int clothHave = clan.TotalOf(world.Core.Cloth);
                int clothDesire = aliveCount * 5;
                double clothedRatio = clothDesire > 0 ? Math.Min(1.0, (double)clothHave / clothDesire) : 1.0;

                // Phase 4 — distribute pills (each +5 vitality) to the lowest-vitality members
                // until pills run out OR no candidate member found. Pills only help with the
                // elder vitality drain mechanism; they DON'T prevent starvation/disease deaths.
                int pillsAvail = clan.TotalOf(world.Core.MortalPill);
                int pillsToConsume = Math.Min(pillsAvail, aliveCount);
                if (pillsToConsume > 0)
                {
                    // Sort members ascending by vitality (lowest first). We'll only consume a
                    // pill on members whose vitality is below 100 (no point dosing the healthy).
                    var memberIds = new List<(int idx, int vit)>(aliveCount);
                    for (int mi = 0; mi < aliveCount; mi++)
                    {
                        var mem = members[mi];
                        if (mem.Vitality < 100) memberIds.Add((mi, mem.Vitality));
                    }
                    memberIds.Sort((a, b) => a.vit.CompareTo(b.vit));
                    int consumed = 0;
                    foreach (var (idx2, _) in memberIds)
                    {
                        if (consumed >= pillsToConsume) break;
                        var m = members[idx2];
                        m.Vitality = Math.Min(m.MaxVitality, m.Vitality + 5);
                        consumed++;
                    }
                    if (consumed > 0)
                        clan.TryConsumeAggregate(world.Core.MortalPill, consumed);
                }

                long tHungerEnd = System.Diagnostics.Stopwatch.GetTimestamp();
                System.Threading.Interlocked.Add(ref _b12HungerSetupTicks, tHungerEnd - tPhaseStart);

                // Sentiment is a direct snapshot of clan SECURITY — recomputed each tick from
                // actual resources. No stateful asymmetric drift, no shield layered separately.
                // The old "drop fast, heal slow" mechanic was creating multi-decade death
                // spirals: rich clans crashed to sent=0 for years despite having millions in
                // silver. Now sentiment IS the security score.
                //
                // Formula M — each resource contributes asymptotically (no hard caps), weights
                // reflect how directly the resource solves a food crisis:
                //   food:   foodMo / (foodMo + 6) * 50    — max 50 pts, half at 6 months stock
                //   silver: silvMo / (silvMo + 500) * 30  — max 30 pts, half at 500 months
                //   cloth:  clothMo / (clothMo + 50) * 15 — max 15 pts, half at 50 months
                // Total possible: ~95 pts. Distribution across all clans: clean bell centered
                // around 50, range ~5-92. Year-to-year delta is naturally smooth (p50 = 0.8
                // points, p99 = 10 points) because food/silver/cloth per member don't whiplash.
                //
                // The "months" units are food-equivalent: silver / (food_price × eaters) is
                // "how many months of food this silver could buy at base prices". Same for cloth.
                // This makes everything dynamic and clan-size-relative — no fixed thresholds.
                const int FoodBasePrice = 2;    // matches ItemCatalogSeeder
                const int ClothBasePrice = 6;
                int foodLeft = clan.TotalOf(world.Core.Food);
                int silverHave = clan.TotalCash(world.Core.Silver, world.Core.Gold);
                // MORTAL-AWARE: food security must measure stock against ALL eaters (mortals +
                // non-Core cultivators), not just the handful of Characters. The old eaterCount
                // (cultivators only) made a clan with millions of starving mortals read "hundreds
                // of months of food" → sentiment stayed high → fertility never throttled → the
                // population overshot the food supply and mass-starved. totalEaters is the real
                // monthly food draw (matches the hunger pass above).
                int monthlyNeed = Math.Max(1, totalEaters);
                // SILVER is a cultivator-tier resource — mortals subsist on food/cloth/forage and
                // never spend silver. Measure silver security against the LIVING CHARACTER (cultivator)
                // count, NOT the whole population: dividing a clan's hoard across millions of mortals
                // who don't touch silver made wealthy clans read "silver-poor" and capped sentiment.
                // Food + cloth stay on total pop (monthlyNeed) — everyone eats and wears.
                int cultivatorNeed = Math.Max(1, aliveCount);
                double foodMonths   = (double)foodLeft / monthlyNeed;
                double silverMonths = (double)silverHave / (FoodBasePrice * cultivatorNeed);
                double clothMonths  = (double)clothHave * ClothBasePrice / (FoodBasePrice * monthlyNeed);
                // Sentiment is FULLY SATISFIED at ~3 months of food/cloth — fertility is decoupled from
                // HOARDING. Clans still store 36mo food / 12mo cloth (buffer + trade), but they don't
                // need that hoard to be fertile, so they can sell the surplus down (market stays liquid)
                // AND the population grows. (The old unthrottled-hoard era maxed this term only by piling
                // up thousands of months of food — which killed the market.) Silver stays curve-based.
                // Fully satisfied at ~3 months — fertility decoupled from hoarding. Clans still keep 36mo
                // food / 12mo cloth (buffer + trade) but don't need it to be fertile.
                const double FoodSentimentMonths = 3.0;
                const double ClothSentimentMonths = 3.0;
                double foodContrib   = Math.Min(1.0, foodMonths  / FoodSentimentMonths)  * 60.0;
                double silverContrib = silverMonths / (silverMonths + 500.0) * 30.0;
                double clothContrib  = Math.Min(1.0, clothMonths / ClothSentimentMonths) * 5.0;
                double resourceScore = foodContrib + silverContrib + clothContrib;

                // HOUSING headroom — the primary population cap, folded into sentiment so it
                // gates fertility through the same signal as food/cloth/silver. headroom = 1 when
                // the clan's home region has room, falling to 0 as that region's housing fills.
                // crowding^4 keeps births near-full until ~70% occupancy then drops sharply, so
                // population settles near the housing cap rather than overshooting it. Clans whose
                // home region has no population bucket yet read headroom = 1 (room to grow).
                double housingHeadroom = 1.0;
                if (regionCrowding.TryGetValue(clan.HomeRegionId, out var crowding))
                {
                    double c2 = crowding * crowding;
                    housingHeadroom = Math.Clamp(1.0 - c2 * c2, 0.0, 1.0);
                }
                clan.Sentiment = Math.Clamp(resourceScore * housingHeadroom, 0.0, 100.0);

                long tSentimentEnd = System.Diagnostics.Stopwatch.GetTimestamp();
                System.Threading.Interlocked.Add(ref _b12SentimentTicks, tSentimentEnd - tHungerEnd);

                // SMART starvation selection — instead of allocating a Character[] copy and
                // running Fisher-Yates over the whole clan, we directly sample a SMALL set of
                // indices into the members list. Pick the smaller of (starving, fed) counts so
                // the sampling stays cheap even when most chars are in one category.
                bool shortage = eaten < eaterCount;
                if (shortage)
                    System.Threading.Interlocked.Add(ref _b12CharsShortagePath, aliveCount);
                else
                    System.Threading.Interlocked.Add(ref _b12CharsFastPath, aliveCount);

                HashSet<int>? selectedSet = null;
                bool selectedAreStarving = false;
                if (shortage)
                {
                    // Build the eater-index list NOW (lazy — see hunger pre-pass above).
                    eaterIndices = new List<int>(perCharEaters);
                    for (int mi = 0; mi < aliveCount; mi++)
                    {
                        if (members[mi].Realm < CultivationRealm.CoreFormation)
                            eaterIndices.Add(mi);
                    }
                    int starvCount = eaterCount - eaten;
                    int sampleCount = Math.Min(starvCount, eaten);
                    selectedAreStarving = sampleCount == starvCount;
                    selectedSet = new HashSet<int>(sampleCount);
                    while (selectedSet.Count < sampleCount)
                        selectedSet.Add(eaterIndices[rng.Next(eaterCount)]);
                }

                long tStarvSelectEnd = System.Diagnostics.Stopwatch.GetTimestamp();
                System.Threading.Interlocked.Add(ref _b12StarvSelectTicks, tStarvSelectEnd - tSentimentEnd);

                // Iterate the underlying member list directly (no array copy). Fed/starving
                // status is determined by checking the pre-sampled index set.
                int iterCount = members.Count;
                int currentMonthIdx = monthKey;
                // Quick-win: if no shortage was detected, all members are fed (regardless of
                // realm). Skip the per-member fed-check chain entirely in this common case.
                bool clanFullyFed = (selectedSet is null);

                // BIG PERF: when the clan is fully fed AND it's not a "strategic" month
                // (Q1 of each quarter), skip the entire per-char loop. Old-age deaths +
                // health schedules + pill effects are delayed by up to 3 months but the
                // 3.7B visits over 1000y go down to ~1.2B. Each visit is ~33ns so this
                // saves ~80s on a 1000y sim.
                if (clanFullyFed && (today.Month != 1 && today.Month != 4 && today.Month != 7 && today.Month != 10))
                {
                    long tFastSkipEnd = System.Diagnostics.Stopwatch.GetTimestamp();
                    System.Threading.Interlocked.Add(ref _b12CharLoopTicks, tFastSkipEnd - tStarvSelectEnd);
                    return;   // exit this clan's parallel work for the tick
                }
                for (int i = 0; i < iterCount; i++)
                {
                    var c = members[i];

                    // ── ALWAYS-CHEAP: Old-age check (just an int compare) ──
                    int age = c.Age;
                    if (age >= c.NaturalDeathAge)
                    {
                        c.DeathDate = today;
                        c.DeathCause = DeathCause.OldAge;
                        deaths.Add((c, DeathCause.OldAge, null));
                        continue;
                    }

                    // ── ALWAYS-CHEAP: Hunger delta + immediate damage (must run every month
                    // so food shortages propagate even for chars on a multi-month schedule).
                    // Foundation+ cultivators no longer require food — they sustain on qi alone.
                    bool fed;
                    if (clanFullyFed) fed = true;
                    else if (c.Realm >= CultivationRealm.FoundationEstablishment) fed = true;
                    else if (selectedAreStarving) fed = !selectedSet!.Contains(i);
                    else fed = selectedSet!.Contains(i);
                    int delta = fed ? FedHungerDelta : StarvingHungerDelta;
                    c.Hunger = Math.Clamp(c.Hunger + delta, 0, 100);

                    if (c.Hunger >= CriticalHunger)
                        c.Health = Math.Max(0, c.Health - HealthDamageCritical);
                    else if (c.Hunger >= HighHunger)
                        c.Health = Math.Max(0, c.Health - HealthDamageHigh);
                    if (!fed)
                        c.Health = Math.Max(0, c.Health - 8);
                    if (c.Hunger >= MoodLossThreshold)
                        c.Mood = Math.Max(0, c.Mood - 1);
                    if (clothedRatio < 0.5)
                        c.Mood = Math.Max(0, c.Mood - 1);

                    // ── FORCE-ACTIVATION: any reason to fully process this month? ──
                    // Hungry/starving/low-vitality chars get yanked out of the slow lane onto
                    // the immediate-check fast lane. Prevents silent deaths on long schedules.
                    if (c.Hunger >= HighHunger || c.Vitality < VitalityWeakThreshold || c.Health < 50)
                        c.NextHealthCheckMonth = currentMonthIdx;

                    // ── SCHEDULED GATE: skip expensive RNG if not due this month ──
                    if (c.NextHealthCheckMonth > currentMonthIdx)
                    {
                        // Still apply final-health check (cheap) in case health dropped to 0
                        // from the always-on hunger damage above.
                        if (c.Health <= 0)
                        {
                            c.DeathDate = today;
                            c.DeathCause = DeathCause.Hunger;
                            deaths.Add((c, DeathCause.Hunger, clan.SurName));
                        }
                        continue;
                    }

                    // How many months have passed since the last full check (for catch-up rolls).
                    int monthsElapsed = Math.Max(1, currentMonthIdx - c.LastHealthCheckMonth);
                    if (monthsElapsed > 24) monthsElapsed = 24; // sanity cap

                    // ── SCHEDULED: Disease roll (with N-month catch-up via geometric formula) ──
                    // Disabled — see DiseaseEnabled constant at top of file. The per-char monthly
                    // disease RNG roll was the dominant hot-path cost; we removed it pending a
                    // better settlement-level plague system.
                    if (DiseaseEnabled && diseaseActive)
                    {
                        System.Threading.Interlocked.Increment(ref _b12DiseaseRolls);
                        double monthChance = age switch
                        {
                            < 3 => InfantDiseaseChancePerMonth,
                            < 13 => ChildDiseaseChancePerMonth,
                            < 18 => AdolescentDiseaseChancePerMonth,
                            < 60 => AdultDiseaseChancePerMonth,
                            _ => ElderDiseaseChancePerMonth,
                        };
                        // Probability of disease over N months: 1 - (1-p)^N
                        double cumulativeChance = monthsElapsed == 1
                            ? monthChance
                            : 1.0 - Math.Pow(1.0 - monthChance, monthsElapsed);
                        if (rng.NextDouble() < cumulativeChance)
                        {
                            c.DeathDate = today;
                            c.DeathCause = DeathCause.Disease;
                            deaths.Add((c, DeathCause.Disease, null));
                            continue;
                        }
                    }

                    // ── SCHEDULED: Elder vitality decay (with N-month catch-up) ──
                    if (LifeStages.FromAge(age) == LifeStage.Elder)
                    {
                        System.Threading.Interlocked.Increment(ref _b12ElderChecks);
                        // Apply up to `monthsElapsed` independent decay rolls (typically 1-3).
                        for (int m = 0; m < monthsElapsed; m++)
                        {
                            if (rng.NextDouble() < ElderVitalityDrainChancePerMonth)
                            {
                                int drain = rng.Next(ElderVitalityDrainMin, ElderVitalityDrainMax + 1);
                                c.Vitality = Math.Max(0, c.Vitality - drain);
                            }
                        }
                        if (c.Vitality < VitalityCriticalThreshold)
                            c.Health = Math.Max(0, c.Health - 2 * monthsElapsed);
                        else if (c.Vitality < VitalityWeakThreshold)
                            c.Health = Math.Max(0, c.Health - 1 * monthsElapsed);
                    }

                    // ── FINAL HEALTH CHECK ──
                    if (c.Health <= 0)
                    {
                        c.DeathDate = today;
                        c.DeathCause = DeathCause.Hunger;
                        deaths.Add((c, DeathCause.Hunger, clan.SurName));
                        continue;
                    }

                    // ── RESCHEDULE next full check based on current state ──
                    int interval = ScheduleInterval(c, age);
                    c.LastHealthCheckMonth = currentMonthIdx;
                    c.NextHealthCheckMonth = currentMonthIdx + interval;
                }
                System.Threading.Interlocked.Add(ref _b12CharsVisited, iterCount);
                long tCharLoopEnd = System.Diagnostics.Stopwatch.GetTimestamp();
                System.Threading.Interlocked.Add(ref _b12CharLoopTicks, tCharLoopEnd - tStarvSelectEnd);
            });
        }

        Record("B1+B2: per-char events (parallel)", sw);

        sw.Restart();
        foreach (var (c, cause, clanName) in deaths)
        {
            if (cause == DeathCause.Hunger && clanName is not null)
                world.LogEvent($"{c.FullName} ({clanName}) starved to death.");
            CharacterDeath.Process(world, c);
        }
        Record("B1+B2: apply deaths", sw);

        // ════════════ PHASE B3: Marriage per-region (parallel) ════════════
        // Skipped on non-marriage months — menByRegion / womenByRegion are unpopulated
        // when Phase A didn't run, so the match loop has nothing to do anyway.
        if (!runMarriage) goto skipB3;
        sw.Restart();
        var regions = menByRegion.Keys.ToArray();
        var pairs = new ConcurrentBag<(Character husband, Character wife)>();
        if (regions.Length > 0)
        {
            int marriageSeed = HashCode.Combine(_seed, 0xBEEF, monthKey);
            int dayKey = today.TotalDays;
            System.Threading.Tasks.Parallel.For(0, regions.Length, regionIdx =>
            {
                int region = regions[regionIdx];
                var men = menByRegion[region];
                if (!womenByRegion.TryGetValue(region, out var women) || women.Count == 0) return;

                var rng = new Random(HashCode.Combine(marriageSeed, region, dayKey));
                Shuffle(men, rng);
                Shuffle(women, rng);

                int wIdx = 0;
                foreach (var m in men)
                {
                    if (!m.IsAlive) continue; // may have died in lifecycle/hunger this tick
                    if (wIdx >= women.Count) break;
                    if (rng.NextDouble() > PerTickMatchAttemptChance) continue;

                    while (wIdx < women.Count)
                    {
                        var w = women[wIdx++];
                        if (!w.IsAlive) continue;
                        if (w.IsMarried) continue;
                        if (Kinship.AreCloseRelatives(world, m, w)) continue;
                        pairs.Add((m, w));
                        break;
                    }
                }
            });
        }

        Record("B3: marriage matching (parallel)", sw);

        sw.Restart();
        foreach (var (h, w) in pairs)
        {
            if (!h.IsAlive || !w.IsAlive) continue;
            if (h.IsMarried || w.IsMarried) continue;
            Marriage.Wed(world, h, w, today);
        }
        Record("B3: apply marriages", sw);

skipB3:
        // ════════════ PHASE B4: Scheduled births (fires once per YEAR, not monthly) ═══════
        // Event-driven model: each fertile married woman lives in exactly one of 6 ring-buffer
        // slots (3 pregnancy + 3 no-baby, year-mod-3). Each year only the women in THIS year's
        // slots get processed. ~1/3 the volume of the old "check every fertile woman every
        // year" loop. See GameWorld._pregnancySlots / _noBabySlots for the storage.
        //
        // Births fire ANNUALLY (year-rollover detection) rather than monthly — the rest of
        // NpcEventSystem still runs monthly (hunger, aging, marriage) but B4 is event-batched.
        int currentYear = today.Year;
        if (currentYear == _lastBirthYearProcessed) return;
        _lastBirthYearProcessed = currentYear;
        sw.Restart();

        // ── Housing precompute (shared by fire-validate + re-schedule passes) ──
        // Per settlement, count residents per clan. Drives the housing soft-cap on fertility.
        // Reuses the pooled _residentsBySettlement dict (clears nested dicts in place).
        var residentsBySettlement = _residentsBySettlement;
        foreach (var inner in residentsBySettlement.Values) inner.Clear();
        foreach (var sett in world.Settlements.Values)
        {
            if (!residentsBySettlement.TryGetValue(sett.Id, out var counts))
                residentsBySettlement[sett.Id] = counts = new Dictionary<int, int>();
            foreach (var c in world.CharactersIn(sett.Id))
            {
                if (c.AffiliationClanId is int cid)
                    counts[cid] = counts.GetValueOrDefault(cid) + 1;
            }
        }

        var birthRng = new Random(HashCode.Combine(_seed, 0xBABE, currentYear));

        // ── ONE-TIME SEEDING: initial schedule for every existing married fertile woman ──
        // Worldgen creates marriages before any tick fires; without this seed the slots stay
        // empty forever. Runs once on the first B4 tick of the run.
        if (!_fertilityScheduleSeeded)
        {
            foreach (var w in world.LivingCharacters)
            {
                if (w.Gender != Gender.Female || !w.IsMarried) continue;
                if (w.Age < Marriage.FertilityMinAge || w.Age > Marriage.FertilityMaxAge) continue;
                if (w.NextFertilityYear >= 0) continue;
                ScheduleNextWindow(world, w, currentYear, residentsBySettlement, birthRng);
            }
            _fertilityScheduleSeeded = true;
        }

        // ── FIRE pass: process this year's pregnancy slot ──
        // Snapshot the slot (we mutate while iterating via re-schedule). Each woman gets
        // fire-time validation + 3-roll: any-success triggers BirthChild. Then re-roll the
        // next 3y window regardless of outcome.
        var pregSlot = world.GetPregnancySlotForYear(currentYear);
        var pregBatch = pregSlot.Count > 0 ? new List<int>(pregSlot) : null;
        pregSlot.Clear();
        if (pregBatch is not null)
        {
            foreach (var charId in pregBatch)
            {
                if (!world.Characters.TryGetValue(charId, out var mother) || !mother.IsAlive) continue;
                // Clear schedule fields (we removed her by clearing the slot above).
                mother.NextFertilityYear = -1;
                mother.IsScheduledForBirth = false;
                TryFireScheduledBirth(world, mother, today, residentsBySettlement, birthRng);
                ScheduleNextWindow(world, mother, currentYear, residentsBySettlement, birthRng);
            }
        }

        // ── NO-BABY pass: process this year's cooldown slot (just re-schedule, no birth) ──
        var noBabySlot = world.GetNoBabySlotForYear(currentYear);
        var noBabyBatch = noBabySlot.Count > 0 ? new List<int>(noBabySlot) : null;
        noBabySlot.Clear();
        if (noBabyBatch is not null)
        {
            foreach (var charId in noBabyBatch)
            {
                if (!world.Characters.TryGetValue(charId, out var mother) || !mother.IsAlive) continue;
                mother.NextFertilityYear = -1;
                mother.IsScheduledForBirth = false;
                ScheduleNextWindow(world, mother, currentYear, residentsBySettlement, birthRng);
            }
        }

        Record("B4: scheduled births", sw);
    }

    /// <summary>Fire-time birth attempt. Validates current conditions (husband alive + in
    /// fertility window, no severe hunger), then rolls pregnancy chance 3 times — ANY hit
    /// triggers BirthChild. The triple-roll smooths the validation: a single bad roll
    /// doesn't cancel a scheduled birth, but conditions that crashed the chance to near-zero
    /// (e.g. famine, housing overflow) will reliably fail all three.</summary>
    private void TryFireScheduledBirth(GameWorld world, Character mother, InGameDate today,
        Dictionary<int, Dictionary<int, int>> residentsBySettlement, Random rng)
    {
        if (mother.SpouseId is not int sid
            || !world.Characters.TryGetValue(sid, out var father)
            || !father.IsAlive) return;
        if (mother.Age < Marriage.FertilityMinAge || mother.Age > Marriage.FertilityMaxAge) return;
        if (father.Age < Marriage.FertilityMinAge || father.Age > Marriage.FertilityMaxAge) return;
        if (mother.Hunger >= 60) return;

        double pregChance = ComputePregnancyChance(world, mother, residentsBySettlement);
        if (pregChance <= 0) return;

        for (int i = 0; i < 3; i++)
        {
            if (rng.NextDouble() < pregChance)
            {
                BirthChild(world, mother, father, today, rng);
                return;
            }
        }
    }

    /// <summary>Roll a new schedule for the next 3-year window. For each of years +1, +2, +3,
    /// check age eligibility first (currentAge + N ≤ FertilityMaxAge), then roll the per-year
    /// pregnancy chance. The FIRST success wins (only one pregnancy scheduled per window) —
    /// she goes into that year's PregnancySlot. If all 3 rolls fail (or were age-skipped) but
    /// at least one year was eligible, she goes into NoBabySlot at +3 for cooldown. If NO year
    /// was age-eligible, she's aged out — no slot, removed from the system.</summary>
    private static void ScheduleNextWindow(GameWorld world, Character mother, int currentYear,
        Dictionary<int, Dictionary<int, int>> residentsBySettlement, Random rng)
    {
        if (mother.SpouseId is not int sid
            || !world.Characters.TryGetValue(sid, out var father)
            || !father.IsAlive) return;

        double pregChance = ComputePregnancyChance(world, mother, residentsBySettlement);
        bool anyEligible = false;
        for (int yearOffset = 1; yearOffset <= 3; yearOffset++)
        {
            int targetAge = mother.Age + yearOffset;
            if (targetAge > Marriage.FertilityMaxAge) continue;
            anyEligible = true;
            if (pregChance > 0 && rng.NextDouble() < pregChance)
            {
                world.ScheduleForBirth(mother, currentYear + yearOffset);
                return;
            }
        }
        if (anyEligible) world.ScheduleForNoBaby(mother, currentYear + 3);
        // else: aged out entirely. No schedule.
    }

    /// <summary>Sentiment × housing soft-cap. Shared by fire-time validation and schedule
    /// rolls so both use the same probability under the same precomputed housing snapshot.</summary>
    private static double ComputePregnancyChance(GameWorld world, Character mother,
        Dictionary<int, Dictionary<int, int>> residentsBySettlement)
    {
        double sentiment = mother.AffiliationClanId is int mcid
            && world.Clans.TryGetValue(mcid, out var motherClan)
            ? motherClan.Sentiment : 100.0;
        double pregChance = BasePregnancyChance * (sentiment / 100.0);

        int? motherSett = mother.LocationSettlementId;
        int motherClanId = mother.AffiliationClanId ?? -1;
        if (motherSett is int settId
            && world.Settlements.TryGetValue(settId, out var sett)
            && motherClanId >= 0
            && residentsBySettlement.TryGetValue(settId, out var clanResidents))
        {
            int totalHousing = sett.HousingCapacity;
            int ownerHalf = totalHousing / 2;
            int sharedHalf = totalHousing - ownerHalf;
            int myHousing;
            if (sett.OwnerClanId == motherClanId)
            {
                myHousing = ownerHalf;
            }
            else
            {
                int nonOwnerClanCount = 0;
                foreach (var (cid, _) in clanResidents)
                    if (cid != sett.OwnerClanId) nonOwnerClanCount++;
                myHousing = sharedHalf / Math.Max(1, nonOwnerClanCount);
            }
            int myResidents = clanResidents.GetValueOrDefault(motherClanId);
            double ratio = (double)myResidents / Math.Max(1, myHousing);
            if (ratio > 0.9)
            {
                double over = ratio - 0.9;
                pregChance *= 1.0 / (1.0 + over * over * 10.0);
            }
        }
        return pregChance;
    }

    // ───────────────────────── helpers ─────────────────────────

    private void BirthChild(GameWorld world, Character mother, Character father, InGameDate today, Random rng)
    {
        var gender = rng.Next(2) == 0 ? Gender.Male : Gender.Female;
        string surName = father.SurName;
        // Allocate a temporary Character to run inheritance (talent + affinity) so we can
        // decide whether to keep it or absorb the result into MortalPop. The Character object
        // is only registered with the world if the child rolls Earth+ talent.
        var child = new Character(world.NewCharacterId(), _names.Given(gender), surName, gender, today)
        {
            AffiliationClanId = father.AffiliationClanId ?? mother.AffiliationClanId,
            LocationTileId = mother.LocationTileId,
            LocationSettlementId = mother.LocationSettlementId,
            FatherId = father.Id,
            MotherId = mother.Id,
            Role = "Child",
        };

        InheritAffinity(child, mother, father, rng);
        InheritTalent(child, mother, father, rng);

        // Abstracted-mortal gate: if the child rolled Mortal-tier they go into the clan's
        // abstract pop instead of becoming an individual Character. This stops Earth+ × Earth+
        // couples from compounding the Character-tracked population exponentially — most of
        // their kids still revert to mortal flavor (per the genre + worldgen distribution).
        if (child.TalentTier == EconomySim.Cultivation.TalentTier.Mortal)
        {
            int? clanId = child.AffiliationClanId;
            if (clanId is int cid && world.Clans.TryGetValue(cid, out var clan))
            {
                clan.MortalPop.Add(MortalAgeBracket.Child);
                if (child.LocationSettlementId is int settId
                    && world.Settlements.TryGetValue(settId, out var sett))
                {
                    if (!sett.MortalPopByClan.TryGetValue(cid, out var settPop))
                    {
                        settPop = new MortalPop();
                        sett.MortalPopByClan[cid] = settPop;
                    }
                    settPop.Add(MortalAgeBracket.Child);
                }
            }
            world.CumulativeBirths++;
            return;  // Character object discarded — never registered
        }

        // Earth+ talent: keep as a tracked individual.
        int baseMaxVitality = rng.Next(90, 111);
        int baseMaxHealth = rng.Next(90, 111);
        child.RecomputeMaxStats(baseMaxVitality, baseMaxHealth, baseMaxMood: 100);
        child.Vitality = child.MaxVitality;
        child.Health = child.MaxHealth;
        child.Mood = child.MaxMood;

        bool inGracePeriod = today.Year <= MortalityGracePeriodYears;
        bool diesYoung = !inGracePeriod && rng.NextDouble() < 0.20;
        child.NaturalDeathAge = diesYoung ? rng.Next(0, 14) : rng.Next(50, 71);

        child.NextMarriageCheckDay = today.TotalDays + InGameDate.DaysPerYear * 18 + rng.Next(0, 360);
        // Talent voiding deadline: this Earth+ kid has 10-20 years from birth to break through
        // to Qi Refining. If they don't, CultivationSystem voids them back to MortalPop.
        child.TalentDeadlineYear = today.Year + rng.Next(10, 21);

        world.RegisterLiving(child);
        mother.ChildrenIds.Add(child.Id);
        father.ChildrenIds.Add(child.Id);
        world.CumulativeBirths++;
    }

    private static void InheritAffinity(Character child, Character mother, Character father, Random rng)
    {
        foreach (Element e in Enum.GetValues<Element>())
        {
            int avg = (mother.Affinity.GetElement(e) + father.Affinity.GetElement(e)) / 2;
            int variance = rng.Next(-15, 16);
            int value = Math.Clamp(avg + variance, 0, 100);
            child.Affinity.SetElement(e, value);
        }
        foreach (SpecialVariant v in Enum.GetValues<SpecialVariant>())
        {
            if (v == SpecialVariant.None) continue;
            bool motherHas = mother.Affinity.Variants.HasFlag(v);
            bool fatherHas = father.Affinity.Variants.HasFlag(v);
            if (motherHas || fatherHas)
            {
                double passChance = (motherHas && fatherHas) ? 0.55 : 0.25;
                if (rng.NextDouble() < passChance) child.Affinity.Variants |= v;
            }
        }
        if (rng.NextDouble() < 0.005)
        {
            var pool = new[]
            {
                SpecialVariant.Lightning, SpecialVariant.Ice, SpecialVariant.Void,
                SpecialVariant.Light, SpecialVariant.Dark, SpecialVariant.Wind,
            };
            child.Affinity.Variants |= pool[rng.Next(pool.Length)];
        }
    }

    private static void InheritTalent(Character child, Character mother, Character father, Random rng)
    {
        // BaseTalent: parental average + variance. A 1-100 number, not a tier — no ratchet risk.
        int baseTalent = (mother.BaseTalent + father.BaseTalent) / 2 + rng.Next(-8, 9);
        child.BaseTalent = Math.Clamp(baseTalent, 1, 100);

        // TalentTier — baseline roll matches WorldGenerator's distribution so steady-state pop
        // stays near the seed shape (Mortal 80%, Earth 15%, Heaven 3.5%, Imm 1.25%, Saint 0.2%,
        // Divine 0.05%). Each parent contributes a bloodline offer that's STRICTLY BELOW their
        // own tier — high-talent bloodlines pass down their gifts at one rank lower max, so
        // upward tier transitions only come from the baseline roll (which is the rare-talent
        // mechanic). Without this cap, Saint × Saint pairings produced ~12% Saint kids each
        // tick — and since Saints live forever and breed for centuries, Saint pop ballooned
        // way past Heaven/Immortal levels (33k Saint vs 22k Heaven in a 100y run was the
        // smoking gun). Child takes max(baseline, mother offer, father offer).
        double r = rng.NextDouble();
        int childTier = r switch
        {
            < 0.80   => (int)TalentTier.Mortal,    // 80%
            < 0.95   => (int)TalentTier.Earth,     // 15%
            < 0.985  => (int)TalentTier.Heaven,    // 3.5%
            < 0.9975 => (int)TalentTier.Immortal,  // 1.25%
            < 0.9995 => (int)TalentTier.Saint,     // 0.2%
            _        => (int)TalentTier.Divine,    // 0.05%
        };

        int motherOffer = RollParentOffer((int)mother.TalentTier, rng);
        int fatherOffer = RollParentOffer((int)father.TalentTier, rng);
        if (motherOffer > childTier) childTier = motherOffer;
        if (fatherOffer > childTier) childTier = fatherOffer;
        childTier = Math.Clamp(childTier, 0, (int)TalentTier.Divine);
        child.TalentTier = (TalentTier)childTier;
        child.TalentSubTier = (TalentSubTier)rng.Next(3);
    }

    /// <summary>Roll a bloodline "offer" for one parent. Returns the offered tier (>= 0) or -1
    /// if the bonus didn't fire. Bonus fires with probability 5% × parentTier; when it does,
    /// the offered tier is at most parent_tier - 1 — high-tier bloodlines pass down ONE step
    /// below themselves. Direct propagation of the parent's tier is intentionally blocked so
    /// upward transitions must come from the baseline roll, preventing Saint dynasties from
    /// perpetuating themselves indefinitely.</summary>
    private static int RollParentOffer(int parentTier, Random rng)
    {
        if (parentTier <= 0) return -1;                          // Mortal parents never contribute
        if (rng.NextDouble() >= 0.05 * parentTier) return -1;    // bonus didn't fire
        double r = rng.NextDouble();
        // Offset shifted by -1: was {0, -1, -2}, now {-1, -2, -3}. Eliminates direct tier copy.
        int offset = r < 0.60 ? -1 : (r < 0.90 ? -2 : -3);
        return Math.Max(0, parentTier + offset);
    }

    private static void Shuffle(List<Character> list, Random rng)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    /// <summary>Pick the clan's home region: first owned tile, falling back to first living
    /// member's tile. Same pattern as the redistribution logic in PlayerActions. Returns -1
    /// if nothing resolvable.</summary>
    private static int ResolveHomeRegion(GameWorld world, Clans.Clan clan)
    {
        if (clan.OwnedTileIds.Count > 0)
        {
            foreach (var tid in clan.OwnedTileIds)
                if (world.Tiles.TryGetValue(tid, out var t)) return t.RegionId;
        }
        foreach (var m in world.CharactersOf(clan.Id))
            if (m.IsAlive && world.Tiles.TryGetValue(m.LocationTileId, out var mt))
                return mt.RegionId;
        return -1;
    }

    private static int RegionOf(GameWorld world, Character c)
    {
        if (world.Tiles.TryGetValue(c.LocationTileId, out var tile)) return tile.RegionId;
        if (c.LocationSettlementId is int sid && world.Settlements.TryGetValue(sid, out var s)
            && world.Tiles.TryGetValue(s.TileId, out var stile))
            return stile.RegionId;
        return -1;
    }

    private static int MonthIndex(InGameDate d) => d.Year * InGameDate.MonthsPerYear + (d.Month - 1);

    /// <summary>How many months until the next scheduled health check for this character.
    /// Healthy adults get long intervals (12mo), at-risk groups get shorter ones, near-death
    /// chars get checked monthly. The interval is also capped so they always get checked
    /// before their NaturalDeathAge would trigger.</summary>
    private static int ScheduleInterval(Character c, int age)
    {
        int monthsToDeathAge = (c.NaturalDeathAge - age) * 12;
        if (monthsToDeathAge < 1) return 1; // already past — process immediately

        int interval;
        // Within 10 years of death age, or low vitality/hunger → monthly
        if (monthsToDeathAge <= 120) interval = 1;
        else if (age < 3) interval = 1;        // infant mortality is high
        else if (age < 13) interval = 6;       // children: low disease risk but real
        else if (age < 18) interval = 6;       // adolescents
        else if (age < 50) interval = 12;      // healthy adults — annual is plenty
        else if (age < 60) interval = 6;
        else interval = 3;                     // elders — quarterly

        // Cap so we don't blow past NaturalDeathAge
        return Math.Min(interval, monthsToDeathAge);
    }

    /// <summary>Annual scan that classifies every living clan as a regional hauler (owns a
    /// Caravan, can ship within their anchor region), or a cross-region hauler (owns a
    /// TradingPost, can ship between regions). The sell pipeline's PHASE-1.5 hauler-matching
    /// (PlayerActions.HaulShortfall) reads these cached pools to find spare caravan capacity for
    /// own-caravan overflow, instead of scanning all clans per shortfall.</summary>
    private static void RebuildHaulerCaches(GameWorld world)
    {
        world.RegionalHaulers.Clear();
        world.CrossRegionHaulers.Clear();
        foreach (var clan in world.Clans.Values)
        {
            bool hasCaravan = false;
            bool hasTradingPost = false;
            foreach (var b in world.BusinessesOf(clan.Id))
            {
                if (!b.Active) continue;
                if (b.Kind == EconomySim.Economy.BusinessKind.Caravan) hasCaravan = true;
                else if (b.Kind == EconomySim.Economy.BusinessKind.TradingPost) hasTradingPost = true;
                if (hasCaravan && hasTradingPost) break;
            }
            // Regional hauler: must have an actual caravan + a clan anchor in some region.
            if (hasCaravan)
            {
                int anchorRegion = -1;
                foreach (var m in world.CharactersOf(clan.Id))
                {
                    if (world.Tiles.TryGetValue(m.LocationTileId, out var t)) { anchorRegion = t.RegionId; break; }
                }
                if (anchorRegion >= 0)
                {
                    if (!world.RegionalHaulers.TryGetValue(anchorRegion, out var list))
                        world.RegionalHaulers[anchorRegion] = list = new List<int>();
                    list.Add(clan.Id);
                }
            }
            // Cross-region hauler: TradingPost is the qualifier for inter-region logistics.
            if (hasTradingPost) world.CrossRegionHaulers.Add(clan.Id);
        }
    }
}
