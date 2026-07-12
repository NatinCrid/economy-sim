using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Economy;
using EconomySim.Sim;
using EconomySim.World;
using EconomySim.Worldgen;

namespace EconomySim.Test;

/// <summary>
/// Headless economic stress test. Generates a 1-region world (100 tiles), skips creating a player
/// clan, then runs the simulation forward for a long time printing snapshots every few years.
/// Reveals whether the NPC economy can survive without player intervention.
/// </summary>
public static class EconomyTest
{
    public static void Run(int seed = 42, int simulateYears = 50, int snapshotEveryYears = -1)
    {
        // Default snapshot cadence: ~10 console snapshots across the run for any duration.
        if (snapshotEveryYears <= 0)
            snapshotEveryYears = Math.Max(1, simulateYears / 10);
        Console.WriteLine("============================================================");
        Console.WriteLine($"  Economy stress test  (seed {seed}, {simulateYears} in-game years)");
        Console.WriteLine("============================================================");

        // Full-game world: 30 regions × bumped housing/food = target 1M+ peak pop. Matches the
        // live-game NewGame setup so perf observations transfer cleanly between bench and live.
        var generator = new WorldGenerator(seed) { RegionCount = 30, TilesPerRegionSide = 10 };
        var clock = new GameClock(new InGameDate(1, 1, 1));
        var world = generator.GenerateWorld(clock.Now);

        var sim = SimulationFactory.BuildStandard(world, clock, seed);
        world.PerfEnabled = true;   // headless stress test always profiles

        // Wire the event archive BEFORE warmup so events fired during the warmup pass also
        // get persisted. Per-sim folder: saves/{years}y_seed{seed}/events.bin.gz.
        string runFolderEarly = Path.Combine(AppContext.BaseDirectory, "saves", $"{simulateYears}y_seed{seed}");
        // Clean-room: wipe any prior run of this same {years}y_seed{seed} config so the new run's
        // cold saves don't mix with stale files. Scoped to exactly this folder.
        EconomySim.Sim.SaveSystem.PrepareRunFolder(runFolderEarly);
        var eventStorePath = Path.Combine(runFolderEarly, "events.bin.gz");
        Clan.GlobalEventStore = new EconomySim.Sim.EventStore(eventStorePath);
        // Cold archive for dissolved clans — keeps their permanent record (deceased roster) on disk
        // instead of forever in world.DissolvedClans (the long-run heap leak). Wired before warmup
        // so clans that die during warmup are archived too.
        world.DissolvedArchive = new EconomySim.Sim.DissolvedClanArchive(Path.Combine(runFolderEarly, "dissolved_clans.jsonl.gz"));

        sim.Warmup(days: InGameDate.DaysPerYear * 5);

        Console.WriteLine();
        Console.WriteLine($"World ready (seed {seed}, after 5y warmup). Year = {clock.Now.Year}");
        Console.WriteLine($"  Regions:     {world.Regions.Count,6}");
        Console.WriteLine($"  Tiles:       {world.Tiles.Count,6}");
        Console.WriteLine($"  Settlements: {world.Settlements.Count,6}");
        Console.WriteLine($"  Families:    {world.Clans.Count,6}");
        Console.WriteLine($"  Characters:  {world.Characters.Count,6} (all alive at warmup end)");
        int totalNodes = world.Tiles.Values.Sum(t => t.Nodes.Count);
        Console.WriteLine($"  Resource nodes: {totalNodes,3}");
        int totalForageCap = world.Settlements.Values.Sum(s => s.ForageCapacity);
        int totalForageRegen = world.Settlements.Values.Sum(s => s.ForageRegenPerMonth);
        Console.WriteLine($"  Forage capacity total: {totalForageCap}, regen: {totalForageRegen}/month");
        long totalSilver = world.Clans.Values.Sum(c => (long)c.TotalCash(world.Core.Silver, world.Core.Gold));
        long totalFood = world.Clans.Values.Sum(c => (long)c.TotalOf(world.Core.Food));
        Console.WriteLine($"  Total starting silver: {totalSilver:N0}   food: {totalFood:N0}");
        Console.WriteLine();

        // Regional audit: terrain types + spirit-herb node count + Earth+ talent population.
        // Shows the structural specialization — mountain regions are the spirit-herb source,
        // and where the talent-rich cultivator class clusters.
        int totalSpiritFields = world.Tiles.Values.Sum(t => t.Nodes.Count(n => n.Kind == EconomySim.Economy.ResourceNodeKind.SpiritHerbField));
        int earthPlus = world.Characters.Values.Count(c => c.IsAlive && c.TalentTier >= EconomySim.Cultivation.TalentTier.Earth);
        Console.WriteLine($"  World: {totalSpiritFields} SpiritHerbField nodes, {earthPlus} characters at Earth+ talent (potential cultivators)");
        Console.WriteLine("  Regional audit (farmable / forest / mtn / spirit-herb / setts / clans / cultivators):");
        foreach (var region in world.Regions.Values.OrderBy(r => r.Id))
        {
            var tilesInRegion = world.Tiles.Values.Where(t => t.RegionId == region.Id).ToList();
            int farmable = tilesInRegion.Count(t => t.Terrain == Terrain.Plains || t.Terrain == Terrain.River);
            int forest = tilesInRegion.Count(t => t.Terrain == Terrain.Forest);
            int mountain = tilesInRegion.Count(t => t.Terrain == Terrain.Mountain);
            int spiritFields = tilesInRegion.Sum(t => t.Nodes.Count(n => n.Kind == EconomySim.Economy.ResourceNodeKind.SpiritHerbField));
            int settlementsHere = world.Settlements.Values.Count(s =>
                world.Tiles.TryGetValue(s.TileId, out var st) && st.RegionId == region.Id);
            int clansAnchoredHere = world.Clans.Values.Count(c =>
            {
                var anchor = world.CharactersOf(c.Id).FirstOrDefault(m => m.IsAlive);
                if (anchor is null) return false;
                return world.Tiles.TryGetValue(anchor.LocationTileId, out var t) && t.RegionId == region.Id;
            });
            int cultivatorsHere = world.Characters.Values.Count(c =>
            {
                if (!c.IsAlive || c.TalentTier < EconomySim.Cultivation.TalentTier.Earth) return false;
                return world.Tiles.TryGetValue(c.LocationTileId, out var t) && t.RegionId == region.Id;
            });
            Console.WriteLine($"    {region.Name,-25} farm:{farmable,2}  forest:{forest,2}  mtn:{mountain,2}  herb:{spiritFields,2}  setts:{settlementsHere}  clans:{clansAnchoredHere}  cult:{cultivatorsHere}");
        }
        Console.WriteLine();

        var chart = new ChartReport();
        chart.SnapshotRegions(world);
        int startYear = clock.Now.Year;
        chart.ClockYearAtReportStart = startYear;   // shift house founded/dissolved onto the report's post-warmup axis
        int endYear = startYear + simulateYears;
        int nextSnap = startYear + snapshotEveryYears;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        chart.Record(0, world);
        Snapshot(world, clock, "INITIAL");

        Console.WriteLine();
        Console.WriteLine($"Simulating {simulateYears} years...");
        const int progressBarWidth = 40;
        long lastProgressMs = 0;
        int yearsDone = 0;

        // Per-window perf tracking — captures elapsed time at each snapshot so we can see
        // whether per-year cost grows with sim age (regression!) or stays flat (healthy).
        var periodTimings = new List<(int yearStart, int yearEnd, double seconds)>();
        double lastSnapElapsed = 0;
        int lastSnapYear = 0;
        // Per-window sub-phase deltas — track how each sub-phase scales window-to-window.
        var perWindowPhaseDeltas = new List<(int yearStart, int yearEnd, Dictionary<string, double> deltas)>();
        var lastPhaseCumulative = new Dictionary<string, double>();

        // Per-clan history (the expensive part of Record) only captures at a stride —
        // typically every 5 years — because iterating 1500+ clans + appending 50+ fields
        // each is O(N). Global metrics (population, conquests, sins, trade volumes) still
        // capture annually since they're cheap.
        int perClanStride = Math.Max(1, simulateYears / 100);

        // Non-system per-year costs that the system timers can't see — the single biggest blind spot
        // (report capture + event drain were ~11% of wall, invisible). Accumulated as ms so they can
        // be folded into the sub-phase view under the "report/" prefix.
        double recordMsTotal = 0;       // ChartReport.Record — the per-year report-snapshot cost
        double eventDrainMsTotal = 0;   // EventLog dequeue loop
        static double MsSince(long t0) => (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        while (clock.Now.Year < endYear)
        {
            sim.AdvanceHeadless(days: InGameDate.DaysPerYear);
            long tDrain = System.Diagnostics.Stopwatch.GetTimestamp();
            while (world.EventLog.Count > 0) world.EventLog.Dequeue();
            eventDrainMsTotal += MsSince(tDrain);

            int yearOffset = clock.Now.Year - startYear;
            yearsDone = yearOffset;
            bool capturePerClan = (yearOffset % perClanStride == 0) || (yearOffset == simulateYears - 1);
            long tRecord = System.Diagnostics.Stopwatch.GetTimestamp();
            chart.Record(yearOffset, world, includePerClan: capturePerClan);
            recordMsTotal += MsSince(tRecord);

            // Live progress bar: redraw on the same line every ~500ms (avoids slowing the sim
            // down with constant console flushes for long runs).
            long nowMs = sw.ElapsedMilliseconds;
            if (nowMs - lastProgressMs > 500 || yearsDone == simulateYears)
            {
                lastProgressMs = nowMs;
                double frac = (double)yearsDone / simulateYears;
                int fill = (int)(frac * progressBarWidth);
                string bar = new string('=', fill) + (fill < progressBarWidth ? ">" : "") + new string(' ', Math.Max(0, progressBarWidth - fill - 1));
                double secondsElapsed = sw.Elapsed.TotalSeconds;
                double secondsPerYear = yearsDone > 0 ? secondsElapsed / yearsDone : 0;
                double secondsRemaining = secondsPerYear * (simulateYears - yearsDone);
                int pop = world.LivingCharacters.Count();
                Console.Write($"\r  [{bar}] {frac * 100,5:0.0}%  Y{yearsDone}/{simulateYears}  pop {pop,5}  elapsed {FormatTime(secondsElapsed)}  eta {FormatTime(secondsRemaining)}    ");
            }

            if (clock.Now.Year >= nextSnap)
            {
                Console.WriteLine(); // commit progress line
                Snapshot(world, clock, $"Y{yearOffset}");
                double nowElapsed = sw.Elapsed.TotalSeconds;
                double windowSeconds = nowElapsed - lastSnapElapsed;
                int windowYears = yearOffset - lastSnapYear;
                double perYear = windowYears > 0 ? windowSeconds / windowYears : 0;
                periodTimings.Add((lastSnapYear, yearOffset, windowSeconds));

                // Capture sub-phase deltas for this window. Fold in the non-system report costs
                // (cumulative, so the window-diff below attributes them to the right window).
                var phaseSnapshot = CollectAllSubPhaseTimings(sim);
                phaseSnapshot["report/ChartReport.Record"] = recordMsTotal;
                phaseSnapshot["report/EventLog drain"] = eventDrainMsTotal;
                var windowDeltas = new Dictionary<string, double>();
                foreach (var (key, val) in phaseSnapshot)
                    windowDeltas[key] = val - lastPhaseCumulative.GetValueOrDefault(key);
                perWindowPhaseDeltas.Add((lastSnapYear, yearOffset, windowDeltas));
                foreach (var (key, val) in phaseSnapshot) lastPhaseCumulative[key] = val;

                Console.WriteLine($"  (sim elapsed real time: {nowElapsed:F1}s   |   this {windowYears}y window: {windowSeconds:F1}s = {perYear * 1000:F0} ms/yr)");
                lastSnapElapsed = nowElapsed;
                lastSnapYear = yearOffset;
                nextSnap += snapshotEveryYears;
                Console.WriteLine();
            }
        }
        Console.WriteLine(); // commit final progress line

        Console.WriteLine();
        Console.WriteLine("============================================================");
        Snapshot(world, clock, "FINAL");
        Console.WriteLine("============================================================");
        PrintVerdict(world);

        Console.WriteLine();
        Console.WriteLine("Final-state scale:");
        int aliveFinal = world.LivingCharacterCount;
        long deceasedFinal = world.Clans.Values.Sum(c => (long)c.DeceasedMembers.Count);
        int totalBizFinal = world.Businesses.Count;
        int totalListings = world.Settlements.Values.Sum(s => s.Market.TotalListingCount);
        int totalListedQty = world.Settlements.Values.Sum(s => s.Market.AllListings.Sum(l => l.Qty));
        long totalInvEntries = world.Clans.Values.Sum(c => (long)c.InventoriesByTile.Values.Sum(inv => inv.Counts.Count));
        long managedMem = GC.GetTotalMemory(forceFullCollection: false);
        Console.WriteLine($"  Living characters:    {aliveFinal,8:N0}  (active in world.Characters dict)");
        Console.WriteLine($"  Deceased (archived):  {deceasedFinal,8:N0}  (in per-clan ghost archives)");
        Console.WriteLine($"  Total lifetimes:      {aliveFinal + deceasedFinal,8:N0}");
        Console.WriteLine($"  Businesses:           {totalBizFinal,8:N0}");
        Console.WriteLine($"  Market listings:      {totalListings,8:N0}  ({totalListedQty:N0} units)");
        Console.WriteLine($"  Clan-inv item entries:{totalInvEntries,8:N0}");
        Console.WriteLine($"  Managed memory:       {managedMem / 1024 / 1024,8:N0} MB");

        // Cultivation summary at end of sim — shows whether the system actually moved anyone
        // to higher realms over 1000 years, and the tribulation outcome distribution.
        int totalCultivators = 0;
        var realmCount = new Dictionary<EconomySim.Cultivation.CultivationRealm, int>();
        foreach (var c in world.LivingCharacters)
        {
            if (c.PrimaryPath == EconomySim.Cultivation.CultivationPath.None) continue;
            totalCultivators++;
            realmCount[c.Realm] = realmCount.GetValueOrDefault(c.Realm) + 1;
        }
        Console.WriteLine();
        Console.WriteLine($"Cultivation: {totalCultivators} living cultivators (PrimaryPath != None)");
        foreach (var (realm, count) in realmCount.OrderBy(kv => (int)kv.Key))
            Console.WriteLine($"  {realm,-30} {count,5}");

        Console.WriteLine();
        Console.WriteLine("Per-window timing (does cost grow with sim age?):");
        Console.WriteLine("  Window           Seconds       ms/year");
        foreach (var (s, e, sec) in periodTimings)
        {
            int years = e - s;
            double perYear = years > 0 ? sec / years : 0;
            Console.WriteLine($"  Y{s,4}–Y{e,4}     {sec,7:F1} s     {perYear * 1000,6:F0} ms");
        }

        // Per-window matrix: shows which sub-phase grows / stays flat across sim age. Phases
        // with monotonically rising ms-per-year are the ones that scale poorly with world age.
        Console.WriteLine();
        Console.WriteLine("Per-window sub-phase ms/year (look for ones that climb across windows):");
        // Take the union of all phase keys, ordered by total time descending.
        var allPhases = new Dictionary<string, double>();
        foreach (var (_, _, deltas) in perWindowPhaseDeltas)
            foreach (var (k, v) in deltas) allPhases[k] = allPhases.GetValueOrDefault(k) + v;
        var orderedPhases = allPhases.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).ToList();

        // Header row
        Console.Write("  Phase".PadRight(48));
        foreach (var (s, e, _) in perWindowPhaseDeltas) Console.Write($" Y{e,4}");
        Console.WriteLine();

        foreach (var phase in orderedPhases)
        {
            Console.Write($"  {phase}".PadRight(48));
            foreach (var (s, e, deltas) in perWindowPhaseDeltas)
            {
                int years = e - s;
                double msPerYear = years > 0 ? deltas.GetValueOrDefault(phase) / years : 0;
                Console.Write($" {msPerYear,5:F0}");
            }
            Console.WriteLine();
        }

        Console.WriteLine();
        Console.WriteLine("Per-system wall-clock time (ms):");
        foreach (var (name, ms) in sim.SystemTimingsMs.OrderByDescending(kv => kv.Value))
            Console.WriteLine($"  {name,-26} {ms,10:N0} ms  ({ms / 1000:F1} s)");

        // Drill-down: per-phase times for the hot systems. FindSystem walks the system list and
        // descends into ConcurrentGroup inners (so Business/Cultivation resolve) — no reflection.
        var eventSys = sim.FindSystem<EconomySim.Sim.NpcEventSystem>();
        var familyAiSys = sim.FindSystem<EconomySim.Sim.NpcFamilyAiSystem>();
        var businessSys = sim.FindSystem<EconomySim.Sim.BusinessSystem>();
        var banditrySys = sim.FindSystem<EconomySim.Sim.BanditrySystem>();
        Dictionary<string, double>? eventPhases = eventSys?.PhaseTimingsMs;
        Dictionary<string, double>? familyAiPhases = familyAiSys?.PhaseTimingsMs;
        Dictionary<string, double>? businessPhases = businessSys?.PhaseTimingsMs;
        Dictionary<string, double>? banditryPhases = banditrySys?.PhaseTimingsMs;
        if (eventPhases is not null && eventPhases.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("NpcEventSystem sub-phases:");
            foreach (var (name, ms) in eventPhases.OrderByDescending(kv => kv.Value))
                Console.WriteLine($"    {name,-38} {ms,10:N0} ms  ({ms / 1000:F1} s)");
        }

        // B1+B2 deep dive — split the "per-char events" phase into setup / shuffle / loop and
        // print counters showing how often each branch fires.
        EconomySim.Sim.NpcEventSystem? eventSysRef = eventSys;   // already resolved above
        if (eventSysRef is not null)
        {
            var (hungerSetupT, sentimentT, starvSelectT, charLoopT, visited, fast, shortage, diseaseR, elderR, fySwaps) = eventSysRef.GetB12Profile();
            double tickToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            Console.WriteLine();
            Console.WriteLine("B1+B2 sub-phase CPU time (sum across all threads):");
            Console.WriteLine($"    HungerSetup (consume + cloth + pills)   {hungerSetupT * tickToMs,8:N0} ms");
            Console.WriteLine($"    Sentiment update                        {sentimentT * tickToMs,8:N0} ms");
            Console.WriteLine($"    StarvSelect (shortage sampling)         {starvSelectT * tickToMs,8:N0} ms");
            Console.WriteLine($"    CharLoop (old-age/disease/hunger/elder) {charLoopT * tickToMs,8:N0} ms");
            Console.WriteLine();
            Console.WriteLine("B1+B2 branch counters (across whole run):");
            Console.WriteLine($"    Total char visits:           {visited,12:N0}");
            Console.WriteLine($"      via fast path (all fed)    {fast,12:N0}  ({(visited > 0 ? 100.0 * fast / visited : 0):F1}%)");
            Console.WriteLine($"      via shortage path (shuffle){shortage,12:N0}  ({(visited > 0 ? 100.0 * shortage / visited : 0):F1}%)");
            Console.WriteLine($"    Disease rolls fired:         {diseaseR,12:N0}  ({(visited > 0 ? 100.0 * diseaseR / visited : 0):F1}% of visits)");
            Console.WriteLine($"    Elder vitality checks:       {elderR,12:N0}  ({(visited > 0 ? 100.0 * elderR / visited : 0):F1}% of visits)");
            Console.WriteLine($"    Fisher-Yates swaps total:    {fySwaps,12:N0}");
        }
        if (familyAiPhases is not null && familyAiPhases.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("NpcFamilyAiSystem sub-phases:");
            foreach (var (name, ms) in familyAiPhases.OrderByDescending(kv => kv.Value))
                Console.WriteLine($"    {name,-38} {ms,10:N0} ms  ({ms / 1000:F1} s)");
        }
        if (businessPhases is not null && businessPhases.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("BusinessSystem sub-phases:");
            foreach (var (name, ms) in businessPhases.OrderByDescending(kv => kv.Value))
                Console.WriteLine($"    {name,-38} {ms,10:N0} ms  ({ms / 1000:F1} s)");
        }
        if (banditryPhases is not null && banditryPhases.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("BanditrySystem sub-phases:");
            foreach (var (name, ms) in banditryPhases.OrderByDescending(kv => kv.Value))
                Console.WriteLine($"    {name,-38} {ms,10:N0} ms  ({ms / 1000:F1} s)");
        }

        // Feed perf data into the chart for the Performance tab — system totals + sub-phase
        // breakdown across all instrumented systems + per-window stats.
        // All systems' sub-phases (incl. biz/cult/diplomacy which the old manual build dropped),
        // harvested with group descent and no reflection, plus the non-system report costs.
        var allSubPhases = sim.CollectSubPhaseTimings();
        allSubPhases["report/ChartReport.Record"] = recordMsTotal;
        allSubPhases["report/EventLog drain"] = eventDrainMsTotal;
        chart.SetPerfData(sim.SystemTimingsMs, allSubPhases, periodTimings, perWindowPhaseDeltas);

        // ── COLD SAVES ON FINISH ──
        // Final world snapshot into the run folder (heavy history fields skipped by SaveSystem).
        // The dissolved-clan lore lives in dissolved_clans.jsonl.gz; events in events.bin.gz; this
        // is the live-state world save that completes the per-run cold-save set.
        try { EconomySim.Sim.SaveSystem.AppendSnapshot(world, clock.Now.Year, seed, runFolderEarly); }
        catch (Exception ex) { Console.WriteLine($"  [save] final world snapshot failed: {ex.Message}"); }
        // (The snapshot above IS the resume source — `--econ-resume` loads it. No separate .sav.json.)
        // Final flush of any pending store buffers so the on-disk archives are complete.
        if (Clan.GlobalEventStore is { } es) { es.Flush(); es.Dispose(); Clan.GlobalEventStore = null; }
        if (world.DissolvedArchive is { } dca) { dca.Flush(); dca.Dispose(); world.DissolvedArchive = null; }

        // Output is organized into per-sim folders: saves/{years}y_seed{seed}/. Each folder
        // holds the chart report, the event-archive binary, and (if SaveSystem is wired) the
        // periodic world snapshots. Keeps long-run output tidy and makes side-by-side seed/
        // length comparison trivial.
        string runFolder = Path.Combine(AppContext.BaseDirectory, "saves", $"{simulateYears}y_seed{seed}");
        Directory.CreateDirectory(runFolder);
        var reportPath = Path.Combine(runFolder, "report.html");
        var jsonPath = Path.Combine(runFolder, "report.json");
        // Resolve dissolved clans' event-log names from the (now-flushed) cold archive before writing.
        chart.FinalizeDissolvedClans(world, Path.Combine(runFolder, "dissolved_clans.jsonl.gz"));
        chart.WriteHtml(reportPath);
        chart.WriteJson(jsonPath);
        // Sell-listing outcome diagnostics. Helps explain why some items barely trade.
        if (EconomySim.Sim.PlayerActions.SellListingStats.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Sell-listing outcomes per item — UNITS attempted, comparable to buyer-side AnnualXxxTraded:");
            foreach (var (itemId, stats) in EconomySim.Sim.PlayerActions.SellListingStats
                .OrderBy(kv => world.ItemDefs.TryGetValue(kv.Key, out var d) ? d.Name : ""))
            {
                string name = world.ItemDefs.TryGetValue(itemId, out var def) ? def.Name : $"#{itemId}";
                long total = stats.Values.Sum();
                Console.Write($"  {name,-14} total={total,12:N0}  ");
                foreach (var (reason, count) in stats.OrderByDescending(kv => kv.Value))
                    Console.Write($"{reason}={count:N0}  ");
                Console.WriteLine();
            }
        }

        Console.WriteLine();
        Console.WriteLine("ClanMergeSystem diagnostics:");
        Console.WriteLine($"  Years run:            {EconomySim.Sim.ClanMergeSystem.YearsRun}");
        Console.WriteLine($"  Power absorbs:        {EconomySim.Sim.ClanMergeSystem.PowerAbsorbs}");
        Console.WriteLine($"  Dying-clan merges:    {EconomySim.Sim.ClanMergeSystem.DyingMerges}");
        Console.WriteLine($"  Extinction flags:     {EconomySim.Sim.ClanMergeSystem.ExtinctionFlagsThisRun}");
        Console.WriteLine($"  Dying but no host:    {EconomySim.Sim.ClanMergeSystem.DyingDetectedNoHost}");
        Console.WriteLine($"  Dissolved clan count: {world.DissolvedClans.Count}");
        Console.WriteLine($"  Living clan count:    {world.Clans.Count}");
        Console.WriteLine($"  Idle adults relocated:{EconomySim.Sim.NpcFamilyAiSystem.RelocationsTotal}");
        Console.WriteLine("  RETIREMENTS BY REASON (count | avg cultivators | avg mortals AT retirement):");
        foreach (var kv in EconomySim.Sim.ClanMergeSystem.RetireReasonStats.OrderByDescending(k => k.Value.count))
        {
            var (cnt, cult, mortal) = kv.Value;
            Console.WriteLine($"    {kv.Key,-32} {cnt,6}  | cult {(cnt > 0 ? cult / (double)cnt : 0),5:0.0}  | mortals {(cnt > 0 ? mortal / (double)cnt : 0),7:0.0}");
        }
        Console.WriteLine("  CULTIVATOR (Character) LIFECYCLE over run:");
        Console.WriteLine($"    living now: {world.Characters.Count:N0}  |  materialized: {world.CumulativeCultivatorsMaterialized:N0}  |  DROPPED at birth (no land): {world.CumulativeTalentsDroppedNoLand:N0}");
        var deathParts = world.CharDeathsByCause.OrderByDescending(k => k.Value).Select(k => $"{k.Key} {k.Value:N0}");
        Console.WriteLine($"    deaths by cause: {string.Join("  ", deathParts)}");

        Console.WriteLine();
        Console.WriteLine("Clan roles (patriarch + elders; disciples/stewards deferred):");
        Console.WriteLine($"  Patriarchs: {EconomySim.Sim.ClanRoleSystem.PatriarchsAssigned}   Elders: {EconomySim.Sim.ClanRoleSystem.EldersAssigned}   Successions over run: {EconomySim.Sim.ClanRoleSystem.SuccessionsThisRun}");
        Console.WriteLine($"  Ascensions over run (high-realm cultivators transcended out): {EconomySim.Sim.CultivationSystem.AscensionsThisRun}");
        int _muster = EconomySim.Sim.ClanRoleSystem.MusterCombatantsThisYear;
        int _fp = EconomySim.Sim.ClanRoleSystem.FoundationPlusTotalThisYear;
        Console.WriteLine($"  War-muster preview: {_muster:N0} would march (elders + FE+ disciples) vs {_fp:N0} total Foundation+ "
            + $"= {(_fp > 0 ? 100.0 * _muster / _fp : 0):F0}% of today's all-Foundation+ army (Phase 2 fields only the muster; combat UNCHANGED for now).");
        Console.WriteLine($"  NPC biz acquisitions: {world.CumulativeBusinessAcquisitions}  (clan empire-consolidation buyouts)");

        Console.WriteLine();
        Console.WriteLine("Cultivators by realm (living, at end of sim):");
        var realmCounts = new Dictionary<EconomySim.Cultivation.CultivationRealm, int>();
        foreach (var c in world.LivingCharacters)
        {
            realmCounts[c.Realm] = realmCounts.GetValueOrDefault(c.Realm) + 1;
        }
        var realmsAll = new[] {
            EconomySim.Cultivation.CultivationRealm.Mortal,
            EconomySim.Cultivation.CultivationRealm.QiRefining,
            EconomySim.Cultivation.CultivationRealm.FoundationEstablishment,
            EconomySim.Cultivation.CultivationRealm.CoreFormation,
            EconomySim.Cultivation.CultivationRealm.NascentSoul,
            EconomySim.Cultivation.CultivationRealm.SpiritSevering,
            EconomySim.Cultivation.CultivationRealm.DaoSeeking,
            EconomySim.Cultivation.CultivationRealm.ImmortalAscension,
            EconomySim.Cultivation.CultivationRealm.TrueImmortal,
            EconomySim.Cultivation.CultivationRealm.DaoLord,
        };
        int totalLiving = 0;
        foreach (var realm in realmsAll)
        {
            int n = realmCounts.GetValueOrDefault(realm);
            totalLiving += n;
            if (n > 0) Console.WriteLine($"  {realm,-26} {n,8:N0}");
        }
        Console.WriteLine($"  {"TOTAL",-26} {totalLiving,8:N0}");

        Console.WriteLine();
        Console.WriteLine("Realm progression — avg years spent BEFORE advancing to the next realm:");
        var realmsForReport = new[] {
            EconomySim.Cultivation.CultivationRealm.Mortal,
            EconomySim.Cultivation.CultivationRealm.QiRefining,
            EconomySim.Cultivation.CultivationRealm.FoundationEstablishment,
            EconomySim.Cultivation.CultivationRealm.CoreFormation,
            EconomySim.Cultivation.CultivationRealm.NascentSoul,
            EconomySim.Cultivation.CultivationRealm.SpiritSevering,
            EconomySim.Cultivation.CultivationRealm.DaoSeeking,
            EconomySim.Cultivation.CultivationRealm.ImmortalAscension,
            EconomySim.Cultivation.CultivationRealm.TrueImmortal,
        };
        foreach (var realm in realmsForReport)
        {
            long sum = world.RealmDurationSumYears.GetValueOrDefault(realm);
            int count = world.RealmAdvancesFromCount.GetValueOrDefault(realm);
            if (count == 0)
                Console.WriteLine($"  {realm,-26} (no successful advances tracked)");
            else
                Console.WriteLine($"  {realm,-26} avg {(double)sum / count,7:F1} yrs ({count,7:N0} advances out)");
        }

        Console.WriteLine();
        Console.WriteLine($"Chart report written to:");
        Console.WriteLine($"  HTML: {reportPath}");
        Console.WriteLine($"  JSON: {jsonPath}");
        Console.WriteLine($"Open the HTML in a browser, OR use the viewer (viewer/EconomyViewer.csproj) to load the JSON for big runs.");
    }

    /// <summary>Per-snapshot diagnostic: prints heap size + collection-size totals across the
    /// whole world. Used to find which collections grow without bound over a long sim, which
    /// would explain the time-per-year drift we see in 1000y runs. Printed at every Snapshot()
    /// call (10× per default 1000y run) so growth curves are visible by inspection.</summary>
    private static void EmitMemoryDiagnostic(GameWorld world)
    {
        // Force a GC so we get a clean reading — otherwise the recently-allocated garbage
        // skews the heap size estimate. Bool true means full collection (Gen0/1/2/LOH).
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        long heapBytes = GC.GetTotalMemory(forceFullCollection: false);
        var gcInfo = GC.GetGCMemoryInfo();
        long gcCount0 = GC.CollectionCount(0);
        long gcCount1 = GC.CollectionCount(1);
        long gcCount2 = GC.CollectionCount(2);

        int aliveClans = world.Clans.Count;
        int dissolvedClans = world.DissolvedClans.Count;
        int charsAlive = world.Characters.Count;   // dict size = living chars (dead removed)

        long opinionsTotal = 0;
        long interactionsTotal = 0;
        long settlementHistTotal = 0;
        long inventoriesTotal = 0;
        long deceasedTotal = 0;
        long pendingTalentsTotal = 0;
        long alliedClansTotal = 0;
        long enemyClansTotal = 0;
        int clansWithPendingTalents = 0;
        int maxPendingTalents = 0;
        foreach (var clan in world.Clans.Values.Concat(world.DissolvedClans.Values))
        {
            opinionsTotal += clan.OpinionOf.Count;
            interactionsTotal += clan.InteractionsWith.Count;
            settlementHistTotal += clan.SettlementHistory.Count;
            inventoriesTotal += clan.InventoriesByTile.Count;
            deceasedTotal += clan.DeceasedMembers.Count;
            int pt = clan.PendingTalents.Count;
            pendingTalentsTotal += pt;
            if (pt > 0) clansWithPendingTalents++;
            if (pt > maxPendingTalents) maxPendingTalents = pt;
            alliedClansTotal += clan.AlliedClans.Count;
            enemyClansTotal += clan.EnemyClans.Count;
        }

        long settMortalPopEntries = 0;
        long settMarketListings = 0;
        foreach (var s in world.Settlements.Values)
        {
            settMortalPopEntries += s.MortalPopByClan.Count;
            settMarketListings += s.Market.TotalListingCount;
        }

        // Per-Character sub-collection totals — these grow with each char's accumulated history
        // (children list, learned techniques, traits, etc.) and could be a hidden source of
        // heap growth even when the character count is "bounded."
        long childrenIdsTotal = 0;
        long learnedTechniquesTotal = 0;
        long traitsTotal = 0;
        long secondaryPathsTotal = 0;
        long techniqueMasteryTotal = 0;
        long workerCharacterIdsTotal = 0;   // on businesses but per-Character work
        foreach (var c in world.LivingCharacters)
        {
            childrenIdsTotal += c.ChildrenIds.Count;
            learnedTechniquesTotal += c.LearnedTechniqueIds.Count;
            traitsTotal += c.Traits.Count;
            secondaryPathsTotal += c.SecondaryPaths.Count;
            techniqueMasteryTotal += c.TechniqueMastery.Count;
        }
        foreach (var b in world.Businesses.Values)
            workerCharacterIdsTotal += b.WorkerCharacterIds.Count;

        Console.WriteLine($"  [diag] HEAP {heapBytes / 1_000_000.0:F1} MB | totalAllocBytes-since-start {gcInfo.TotalCommittedBytes / 1_000_000:F0} MB | gen0:{gcCount0} gen1:{gcCount1} gen2:{gcCount2} GCs");
        Console.WriteLine($"  [diag] world: clans alive {aliveClans} dissolved {dissolvedClans} | chars alive {charsAlive} | settlements {world.Settlements.Count} | businesses {world.Businesses.Count} | items {world.ItemInstances.Count}");
        Console.WriteLine($"  [diag] clan-sums: opinions {opinionsTotal:N0}  interactions {interactionsTotal:N0}  settEvts {settlementHistTotal:N0}  invTiles {inventoriesTotal:N0}  deceased {deceasedTotal:N0}  pendTalents {pendingTalentsTotal:N0} (in {clansWithPendingTalents} clans, max/clan {maxPendingTalents})");
        Console.WriteLine($"  [diag] clan-sums: allies {alliedClansTotal:N0}  enemies {enemyClansTotal:N0} | settlement-sums: mortalPopByClan {settMortalPopEntries:N0}  market listings {settMarketListings:N0}");
        Console.WriteLine($"  [diag] character-sub-collections: ChildrenIds {childrenIdsTotal:N0}  LearnedTech {learnedTechniquesTotal:N0}  Traits {traitsTotal:N0}  SecondaryPaths {secondaryPathsTotal:N0}  TechMastery {techniqueMasteryTotal:N0} | biz WorkerIds {workerCharacterIdsTotal:N0}");
    }

    private static void Snapshot(GameWorld world, GameClock clock, string tag)
    {
        Console.WriteLine($"--- {tag}  @  {clock.Now} ---");
        EmitMemoryDiagnostic(world);

        int pop = world.LivingCharacterCount;
        int deadHunger = world.CumulativeDeathsHunger;
        int deadOldAge = world.CumulativeDeathsOldAge;
        int deadDisease = world.CumulativeDeathsDisease;
        int dead = deadHunger + deadOldAge + deadDisease + world.CumulativeDeathsOther;
        int born = world.CumulativeBirths;
        int couples = world.LivingCharacters.Count(c => c.IsMarried) / 2;
        int families = world.Clans.Count;
        double avgHunger = pop == 0 ? 0 : world.LivingCharacters.Average(c => c.Hunger);
        int hungry = world.LivingCharacters.Count(c => c.Hunger > 50);
        int totalBiz = world.Businesses.Count;
        int totalListings = world.Settlements.Values.Sum(s => s.Market.TotalListingCount);
        int totalListedQty = world.Settlements.Values.Sum(s => s.Market.AllListings.Sum(l => l.Qty));
        int hiredWorkers = world.LivingCharacters.Count(c => c.Job.Kind == EconomySim.Sim.JobKind.BusinessWorker
            && c.Job.BusinessId is int bid && world.Businesses.TryGetValue(bid, out var b)
            && b.OwnerClanId != c.AffiliationClanId);

        int ownedSettlements = world.Settlements.Values.Count(s => s.OwnerClanId is not null);
        int totalSettlements = world.Settlements.Count;
        int settlementsWithGovernors = world.Settlements.Values.Count(s => s.GovernorCharacterId is not null);
        int totalSettlementWorkers = world.Settlements.Values.Sum(s => s.WorkerCharacterIds.Count);

        long totalMortalPop = world.Clans.Values.Sum(c => (long)c.MortalPop.Total);
        long totalWorldPop = totalMortalPop + pop;
        Console.WriteLine($"  pop {pop} (cultivators) | MORTAL POP {totalMortalPop:N0} | TOTAL WORLD POP {totalWorldPop:N0}  families {families}  couples {couples}  born {born}  dead {dead} (hunger {deadHunger}, old age {deadOldAge}, disease {deadDisease})  avgHunger {avgHunger:F1}  hungry>50: {hungry}");
        {
            // FERTILITY-GATE DIAGNOSTIC: is births capped by FOOD (low foodMonths) or HOUSING (crowding)?
            long totalHousing = world.Settlements.Values.Sum(s => (long)s.HousingCapacity);
            var regHousing = new Dictionary<int, double>();
            foreach (var s in world.Settlements.Values)
            {
                if (s.HousingCapacity <= 0) continue;
                if (world.Tiles.TryGetValue(s.TileId, out var st)) regHousing[st.RegionId] = regHousing.GetValueOrDefault(st.RegionId) + s.HousingCapacity;
            }
            var regPop = new Dictionary<int, long>();
            foreach (var c in world.Clans.Values) if (c.MortalPop.Total > 0) regPop[c.HomeRegionId] = regPop.GetValueOrDefault(c.HomeRegionId) + c.MortalPop.Total;
            double maxCrowd = 0; int overcrowded = 0;
            foreach (var (rid, p) in regPop) { double cr = p / Math.Max(1.0, regHousing.GetValueOrDefault(rid)); if (cr > maxCrowd) maxCrowd = cr; if (cr >= 0.84) overcrowded++; }
            var withPop = world.Clans.Values.Where(c => c.MortalPop.Total > 0).ToList();
            double avgSent = withPop.Count > 0 ? withPop.Average(c => c.Sentiment) : 0;
            double avgFoodMonths = withPop.Count > 0 ? withPop.Average(c => (double)c.TotalOf(world.Core.Food) / Math.Max(1, c.MortalPop.Total + world.CharactersOf(c.Id).Count)) : 0;
            Console.WriteLine($"  FERTILITY GATE: housing {totalHousing:N0} | global crowding {(totalHousing > 0 ? (double)totalMortalPop / totalHousing : 0):F2} | max region crowding {maxCrowd:F2} | overcrowded regions {overcrowded}/{regPop.Count} | avg Sentiment {avgSent:F1}/100 | avg foodMonths {avgFoodMonths:F1}");
        }
        Console.WriteLine($"  businesses {totalBiz}   live listings {totalListings} ({totalListedQty} units)   cross-clan hires {hiredWorkers}");
        Console.WriteLine($"  settlements owned {ownedSettlements}/{totalSettlements}   governors {settlementsWithGovernors}   settlement workers {totalSettlementWorkers}");

        // Per-family detail: businesses + hired workers
        var fams = world.Clans.Values.OrderBy(c => c.Id).ToList();
        Console.WriteLine($"  {"family",-10}  {"mem",3}  {"silver",6}  {"food",5}  {"cloth",5}  businesses & staffing");
        foreach (var clan in fams.Take(10))
        {
            int memberCount = world.CharactersOf(clan.Id).Count(c => c.IsAlive);
            int silver = clan.TotalCash(world.Core.Silver, world.Core.Gold);
            int food = clan.TotalOf(world.Core.Food);
            int cloth = clan.TotalOf(world.Core.Cloth);

            var ownedBiz = world.BusinessesOf(clan.Id).ToList();
            string bizStr;
            if (ownedBiz.Count == 0)
            {
                int hiredOut = world.CharactersOf(clan.Id).Count(c => c.IsAlive
                    && c.Job.Kind == EconomySim.Sim.JobKind.BusinessWorker
                    && c.Job.BusinessId is int bid && world.Businesses.TryGetValue(bid, out var b)
                    && b.OwnerClanId != clan.Id);
                bizStr = hiredOut > 0 ? $"(no biz; {hiredOut} working for others)" : "(no biz)";
            }
            else
            {
                var parts = new List<string>();
                foreach (var b in ownedBiz)
                {
                    int hired = b.WorkerCharacterIds.Count(wid => world.Characters.TryGetValue(wid, out var w)
                        && w.AffiliationClanId != clan.Id);
                    int family = b.WorkerCharacterIds.Count - hired;
                    string mgr = b.ManagerCharacterId is null ? "no-mgr" : "mgr";
                    parts.Add($"{EconomySim.Economy.BusinessKinds.Display(b.Kind)}({mgr},{family}f+{hired}h)");
                }
                bizStr = string.Join(", ", parts);
            }
            // Append owned settlements (if any) so the family detail line shows footprint.
            var ownedSetts = world.Settlements.Values.Where(st => st.OwnerClanId == clan.Id)
                .Select(st => $"{st.Name}({st.Kind.ToString()[0]})").ToList();
            string sStr = ownedSetts.Count > 0 ? $"  |  owns: {string.Join(",", ownedSetts)}" : "";
            Console.WriteLine($"  {clan.SurName,-10}  {memberCount,3}  {silver,6}  {food,5}  {cloth,5}  {bizStr}{sStr}");
        }
        if (fams.Count > 10) Console.WriteLine($"  ... and {fams.Count - 10} more families");

        // Settlement cashflow leaderboard — who's earning the most tax revenue, who's paying
        // the most tax as a tenant. Shows whether the system is producing real money flows.
        var topOwners = fams
            .Where(c => c.CumulativeTaxRevenueSilver > 0)
            .OrderByDescending(c => c.CumulativeTaxRevenueSilver)
            .Take(6).ToList();
        if (topOwners.Count > 0)
        {
            Console.WriteLine($"  Top settlement owners (cumulative cashflow):");
            Console.WriteLine($"    {"family",-10}  {"tax-in",10}  {"wages-out",10}  {"net",10}  settlements");
            foreach (var c in topOwners)
            {
                long net = c.CumulativeTaxRevenueSilver - c.CumulativeWagesPaidSilver;
                var owned = string.Join(",", world.Settlements.Values
                    .Where(st => st.OwnerClanId == c.Id).Select(st => st.Name));
                Console.WriteLine($"    {c.SurName,-10}  {c.CumulativeTaxRevenueSilver,10:N0}  {c.CumulativeWagesPaidSilver,10:N0}  {net,10:N0}  {owned}");
            }
        }
        var topTenants = fams
            .Where(c => c.CumulativeTaxPaidSilver > 0)
            .OrderByDescending(c => c.CumulativeTaxPaidSilver)
            .Take(4).ToList();
        if (topTenants.Count > 0)
        {
            Console.WriteLine($"  Top tax-paying tenants (cumulative):");
            foreach (var c in topTenants)
                Console.WriteLine($"    {c.SurName,-10}  {c.CumulativeTaxPaidSilver,10:N0} silver paid");
        }

        // ── Family stratification — winners vs working class ──
        // Compute per-clan rollups once, then pick the top 5 along each axis.
        var stats = fams.Select(c =>
        {
            int memberCount = world.CharactersOf(c.Id).Count(m => m.IsAlive);
            int silver = c.TotalCash(world.Core.Silver, world.Core.Gold);
            int bizCount = world.BusinessesOf(c.Id).Count();
            int sCount = world.Settlements.Values.Count(s => s.OwnerClanId == c.Id);
            // "Hired out" = family members working at OTHER clans' businesses or settlements.
            int hiredOut = world.CharactersOf(c.Id).Count(m => m.IsAlive
                && m.Job.Kind == EconomySim.Sim.JobKind.BusinessWorker
                && m.Job.BusinessId is int bid && world.Businesses.TryGetValue(bid, out var b)
                && b.OwnerClanId != c.Id);
            // Workers hired INTO this clan's businesses (from other clans).
            int hiredIn = world.BusinessesOf(c.Id).Sum(b => b.WorkerCharacterIds.Count(wid =>
                world.Characters.TryGetValue(wid, out var w) && w.AffiliationClanId != c.Id));
            return (c, memberCount, silver, bizCount, sCount, hiredOut, hiredIn);
        }).Where(t => t.memberCount > 0).ToList();

        Console.WriteLine();
        Console.WriteLine($"  ─── Family stratification ───");
        Console.WriteLine($"  Largest by population:");
        foreach (var t in stats.OrderByDescending(s => s.memberCount).Take(5))
            Console.WriteLine($"    {t.c.SurName,-10}  {t.memberCount,5} members   {t.bizCount} biz, {t.sCount} settlements   silver {t.silver,8:N0}");

        Console.WriteLine($"  Wealthiest (silver-on-hand):");
        foreach (var t in stats.OrderByDescending(s => s.silver).Take(5))
            Console.WriteLine($"    {t.c.SurName,-10}  silver {t.silver,8:N0}   {t.memberCount} members, {t.bizCount} biz, {t.sCount} settlements");

        Console.WriteLine($"  Most diversified (businesses × settlements):");
        foreach (var t in stats.OrderByDescending(s => s.bizCount * 10 + s.sCount * 50).Take(5))
            Console.WriteLine($"    {t.c.SurName,-10}  {t.bizCount} biz + {t.sCount} settlements   ({t.memberCount} members, silver {t.silver,8:N0})");

        // Silver-per-capita stratification — much sharper signal than absolute silver.
        // Elite = high silver/member (small wealthy clans). Working class = low silver/member
        // (large poor clans, often without owned businesses).
        var perCapita = stats
            .Where(t => t.memberCount >= 5)
            .Select(t => (t, ratio: (double)t.silver / t.memberCount))
            .ToList();
        Console.WriteLine($"  Elite class (highest silver-per-member):");
        foreach (var (t, ratio) in perCapita.OrderByDescending(x => x.ratio).Take(5))
            Console.WriteLine($"    {t.c.SurName,-10}  {ratio,10:N0} s/member  ({t.memberCount} members, {t.bizCount} biz, {t.sCount} sett)");

        Console.WriteLine($"  Working class (lowest silver-per-member, ≥30 members):");
        foreach (var (t, ratio) in perCapita.Where(x => x.t.memberCount >= 30).OrderBy(x => x.ratio).Take(5))
            Console.WriteLine($"    {t.c.SurName,-10}  {ratio,10:N1} s/member  ({t.memberCount} members, {t.bizCount} biz, {t.sCount} sett, total silver {t.silver,7:N0})");

        // Employers = clans with the most cross-clan hires INTO their businesses.
        var employers = stats.Where(t => t.hiredIn > 0).OrderByDescending(t => t.hiredIn).Take(5);
        if (employers.Any())
        {
            Console.WriteLine($"  Biggest employers (cross-clan hires):");
            foreach (var t in employers)
                Console.WriteLine($"    {t.c.SurName,-10}  {t.hiredIn} cross-clan workers   ({t.memberCount} members, {t.bizCount} biz)");
        }
        Console.WriteLine();

        // Market activity per settlement (just count listings)
        Console.WriteLine($"  Markets (settlements with active listings):");
        foreach (var s in world.Settlements.Values.OrderBy(s => s.Id).Take(6))
        {
            if (s.Market.TotalListingCount == 0) continue;
            // Already bucketed by ItemDefId — iterate the dict directly instead of re-grouping.
            var grouped = s.Market.SellListingsByItem
                .Where(kv => kv.Value.Count > 0)
                .Select(kv => (item: world.ItemDefs[kv.Key].Name, qty: kv.Value.Sum(l => l.Qty), bestAsk: kv.Value.Min(l => l.AskPrice)))
                .OrderBy(x => x.item);
            string line = string.Join("  ", grouped.Select(g => $"{g.item}:{g.qty}@{g.bestAsk}s"));
            Console.WriteLine($"    {s.Name,-12}  {line}");
        }

        long totFood = fams.Sum(c => (long)c.TotalOf(world.Core.Food));
        long totSilver = fams.Sum(c => (long)c.TotalCash(world.Core.Silver, world.Core.Gold));
        long totCloth = fams.Sum(c => (long)c.TotalOf(world.Core.Cloth));
        Console.WriteLine($"  TOTAL across families: food {totFood:N0}  cloth {totCloth:N0}  silver {totSilver:N0}");

        // Unmet-demand signal (recent failed buy attempts, decaying ~4-month memory) — proves the
        // latent demand the dead market hides. Nonzero food here = buyers wanted food and found none.
        if (world.UnmetDemandGlobalByItem.Count > 0)
        {
            var parts = world.UnmetDemandGlobalByItem
                .OrderByDescending(kv => kv.Value)
                .Select(kv => $"{(world.ItemDefs.TryGetValue(kv.Key, out var d) ? d.Name : kv.Key.ToString())} {kv.Value:N0}");
            Console.WriteLine($"  UNMET DEMAND (recent failed buys, global): {string.Join("  ", parts)}");
        }
        else Console.WriteLine("  UNMET DEMAND (recent failed buys, global): none");

        // Cumulative market units traded per item over the whole run — the definitive "did goods
        // circulate" metric (food was ~0 in the dead-market baseline).
        var tradedByItem = new Dictionary<int, long>();
        foreach (var s in world.Settlements.Values)
            foreach (var kv in s.CumulativeMarketQtyByItem)
            { tradedByItem.TryGetValue(kv.Key, out long p); tradedByItem[kv.Key] = p + kv.Value; }
        if (tradedByItem.Count > 0)
        {
            var parts = tradedByItem.OrderByDescending(kv => kv.Value)
                .Select(kv => $"{(world.ItemDefs.TryGetValue(kv.Key, out var d) ? d.Name : kv.Key.ToString())} {kv.Value:N0}");
            Console.WriteLine($"  MARKET TRADED (cumulative units): {string.Join("  ", parts)}");
        }

        // BENCHMARKS — our locked goals: survival %, silver distribution (median, not avg — avg is gamed
        // by concentration), and whether SELLERS actually earn silver.
        var living = world.Clans.Values.Where(c => !c.DissolvedDay.HasValue).ToList();
        int dissolved = world.DissolvedClans.Count;
        double survivalPct = (living.Count + dissolved) > 0 ? 100.0 * living.Count / (living.Count + dissolved) : 0;
        var silvers = living.Select(c => (long)c.TotalCash(world.Core.Silver, world.Core.Gold)).OrderBy(v => v).ToList();
        long medianSilver = silvers.Count > 0 ? silvers[silvers.Count / 2] : 0;
        long meanSilver = silvers.Count > 0 ? (long)silvers.Average() : 0;
        long totalSilver = silvers.Sum();
        long top10 = silvers.AsEnumerable().Reverse().Take(Math.Max(1, silvers.Count / 10)).Sum();
        double top10Share = totalSilver > 0 ? 100.0 * top10 / totalSilver : 0;
        int solvent = living.Count(c => c.TotalCash(world.Core.Silver, world.Core.Gold) >= 50000);
        long earnedSelling = living.Sum(c => c.CumulativeSilverEarnedSelling);
        long spentBuying = living.Sum(c => c.CumulativeSilverSpentBuying);
        Console.WriteLine($"  BENCHMARKS: clans living {living.Count} / dissolved {dissolved} = survival {survivalPct:F0}%");
        {
            // FARM/WEAVER density — verify multiple-per-tile + one-manager-per-tile is working.
            var farmsByTile = new Dictionary<int, int>();
            int totFarms = 0, totWeavers = 0, managedFarms = 0;
            foreach (var b in world.Businesses.Values)
            {
                if (b.Kind == EconomySim.Economy.BusinessKind.Farm)
                {
                    totFarms++;
                    if (b.ManagerCharacterId is not null) managedFarms++;
                    farmsByTile.TryGetValue(b.LocationTileId, out int c); farmsByTile[b.LocationTileId] = c + 1;
                }
                else if (b.Kind == EconomySim.Economy.BusinessKind.Weaver) totWeavers++;
            }
            int maxOnTile = farmsByTile.Count > 0 ? farmsByTile.Values.Max() : 0;
            int multiTiles = farmsByTile.Count(kv => kv.Value > 1);
            Console.WriteLine($"  FARMS: {totFarms:N0} on {farmsByTile.Count:N0} tiles (max {maxOnTile}/tile, {multiTiles:N0} tiles >1 farm, {managedFarms:N0} with own manager); weavers {totWeavers:N0}");

            // BIZ VALUES — avg market value by kind under the live earnings-based formula (uses this
            // run's actual market prices + flows). Answers "what's each biz worth on average?"
            var valByKind = new Dictionary<EconomySim.Economy.BusinessKind, (double sum, int n)>();
            foreach (var b in world.Businesses.Values)
            {
                long v = EconomySim.Sim.PlayerActions.BusinessMarketValue(world, b);
                valByKind.TryGetValue(b.Kind, out var acc);
                valByKind[b.Kind] = (acc.sum + v, acc.n + 1);
            }
            Console.WriteLine("  BIZ VALUES (avg market value by kind, live formula):");
            foreach (var kv in valByKind.OrderByDescending(k => k.Value.sum / k.Value.n))
                Console.WriteLine($"    {kv.Key,-12} avg {(long)(kv.Value.sum / kv.Value.n),13:N0}  (n={kv.Value.n:N0})");

            // Settlement market-flow + storefront/tradepost value SPREAD (not just the avg) — to see
            // whether big hubs are valued high while small settlements drag the average down.
            var setts = world.Settlements.Values.OrderByDescending(s => s.LastYearMarketSilverFlow).ToList();
            Console.WriteLine("  TOP SETTLEMENT FLOWS (annual | cumulative):");
            foreach (var s in setts.Take(3))
                Console.WriteLine($"    {s.Name,-16} annual {s.LastYearMarketSilverFlow,14:N0}   cumulative {s.CumulativeMarketSilverFlow,16:N0}");
            var sfVals = world.Businesses.Values.Where(b => b.Kind == EconomySim.Economy.BusinessKind.Storefront)
                .Select(b => EconomySim.Sim.PlayerActions.BusinessMarketValue(world, b)).OrderBy(v => v).ToList();
            var tpVals = world.Businesses.Values.Where(b => b.Kind == EconomySim.Economy.BusinessKind.TradingPost)
                .Select(b => EconomySim.Sim.PlayerActions.BusinessMarketValue(world, b)).OrderBy(v => v).ToList();
            if (sfVals.Count > 0)
                Console.WriteLine($"  STOREFRONT value: min {sfVals.First():N0}  median {sfVals[sfVals.Count / 2]:N0}  max {sfVals.Last():N0}");
            if (tpVals.Count > 0)
                Console.WriteLine($"  TRADINGPOST value: min {tpVals.First():N0}  median {tpVals[tpVals.Count / 2]:N0}  max {tpVals.Last():N0}");

            // TRADE GEOGRAPHY — why are some settlements dead? Split by flow vs storefront presence.
            int tradingSet = 0, flowSF = 0, deadSet = 0, deadSF = 0, deadNoSF = 0;
            foreach (var s in world.Settlements.Values)
            {
                bool hasSF = world.BusinessesAtSettlement(s.Id).Any(bz =>
                    bz.Kind == EconomySim.Economy.BusinessKind.Storefront || bz.Kind == EconomySim.Economy.BusinessKind.TradingPost);
                if (s.LastYearMarketSilverFlow > 0) { tradingSet++; if (hasSF) flowSF++; }
                else { deadSet++; if (hasSF) deadSF++; else deadNoSF++; }
            }
            Console.WriteLine($"  TRADE GEOGRAPHY: {tradingSet} settlements trading ({flowSF} have a shop) | {deadSet} dead = {deadSF} have a shop but 0 flow + {deadNoSF} have NO shop");
        }
        Console.WriteLine($"  WEALTH: median silver {medianSilver:N0}  mean {meanSilver:N0}  top10% holds {top10Share:F0}%  solvent(>=50k) {solvent}/{living.Count}");
        Console.WriteLine($"  SELLERS EARNED (cumulative): from selling {earnedSelling:N0}   spent buying {spentBuying:N0}");
        Console.WriteLine($"  BIZ TRANSFERS (cumulative): bought {world.CumulativeBusinessAcquisitions:N0}   seized by force {world.CumulativeBusinessSeizures:N0}");
        {
            // BIZ CHURN — is it from buying or fighting, and which businesses get passed around?
            long totXfer = world.BusinessTransferLog.Sum(kv => kv.Value.Count);
            long seizeXfer = world.BusinessTransferLog.Sum(kv => kv.Value.Count(e => e.seized));
            Console.WriteLine($"  BIZ CHURN: {world.BusinessTransferLog.Count:N0} distinct biz transferred; {totXfer:N0} transfers total = {totXfer - seizeXfer:N0} bought / {seizeXfer:N0} seized");
            string CName(int cid) => world.GetAnyClan(cid)?.SurName ?? $"#{cid}";
            var churned = world.BusinessTransferLog.Where(kv => kv.Value.Count >= 3)
                .OrderByDescending(kv => kv.Value.Count).Take(12).ToList();
            Console.WriteLine($"  most-churned businesses ({churned.Count} shown, of {world.BusinessTransferLog.Count(kv => kv.Value.Count >= 3):N0} transferred ≥3×):");
            foreach (var kv in churned)
            {
                var es = kv.Value;
                var sb = new System.Text.StringBuilder(CName(es[0].from));
                foreach (var e in es) { sb.Append(e.seized ? " =S=> " : " -b-> ").Append(CName(e.to)); if (sb.Length > 170) { sb.Append(" …"); break; } }
                Console.WriteLine($"    biz #{kv.Key} ({es.Count}×): {sb}");
            }
        }

        // WEALTH SOURCES — where silver actually comes FROM (cumulative income by faucet), for ALL
        // living clans and for the richest 10%. Reveals the dominant wealth faucet and how the rich got rich.
        var incomeSources = new (string name, Func<EconomySim.Clans.Clan, long> sel)[]
        {
            ("selling goods",        c => c.CumulativeSilverEarnedSelling),
            ("settlement tax",       c => c.CumulativeTaxRevenueSilver),
            ("wages earned",         c => c.CumulativeWageIncomeSilver),
            ("mined silver",         c => c.CumulativeSilverMinedSilver),
            ("rent received",        c => c.CumulativeRentReceived),
            ("market tax (owner)",   c => c.CumulativeSilverFromMarketTax),
            ("fee share",            c => c.CumulativeSilverFromFeeShare),
            ("consign fee",          c => c.CumulativeSilverFromConsignFee),
            ("hauler fee",           c => c.CumulativeSilverFromHaulerFee),
            ("banditry/raid",        c => c.CumulativeSilverFromBanditry),
            ("inherited (dissolve)", c => c.CumulativeSilverInherited),
            ("merge (absorbed)",     c => c.CumulativeSilverFromMerge),
            ("asset sale",           c => c.CumulativeSilverFromAssetSale),
            ("tribute received",     c => c.CumulativeTributeReceived),
        };
        var byCash = living.OrderByDescending(c => c.TotalCash(world.Core.Silver, world.Core.Gold)).ToList();
        var rich = byCash.Take(Math.Max(1, byCash.Count / 10)).ToList();
        var srcTotals = incomeSources
            .Select(s => (s.name, all: living.Sum(s.sel), r: rich.Sum(s.sel)))
            .Where(t => t.all != 0)
            .OrderByDescending(t => t.all)
            .ToList();
        long totIncomeAll = srcTotals.Sum(t => t.all);
        long totIncomeRich = srcTotals.Sum(t => t.r);
        Console.WriteLine($"  WEALTH SOURCES (cumulative silver IN — all {living.Count} clans | top-10% richest {rich.Count}):");
        foreach (var t in srcTotals)
            Console.WriteLine($"    {t.name,-22} all {t.all,15:N0} ({(totIncomeAll > 0 ? 100.0 * t.all / totIncomeAll : 0),4:0.0}%)  |  rich {t.r,15:N0} ({(totIncomeRich > 0 ? 100.0 * t.r / totIncomeRich : 0),4:0.0}%)");
        Console.WriteLine();
    }

    private static string FormatTime(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds)) return "??";
        if (seconds < 60) return $"{seconds:0}s";
        int m = (int)(seconds / 60);
        int s = (int)(seconds % 60);
        if (m < 60) return $"{m}m{s:00}s";
        int h = m / 60;
        m = m % 60;
        return $"{h}h{m:00}m";
    }

    /// <summary>Pulls the PhaseTimingsMs dict off every system that exposes one, returning a
    /// single merged snapshot {phaseName -> ms-so-far}.</summary>
    /// <summary>Per-window sub-phase snapshot. Delegates to <see cref="Simulation.CollectSubPhaseTimings"/>
    /// (no reflection; descends into ConcurrentGroup inners so Business/Cultivation are included —
    /// the old hand-rolled version silently dropped grouped systems).</summary>
    private static Dictionary<string, double> CollectAllSubPhaseTimings(Simulation sim)
        => sim.CollectSubPhaseTimings();

    private static void PrintVerdict(GameWorld world)
    {
        int pop = world.LivingCharacterCount;
        int families = world.Clans.Count;
        int liveFamilies = world.Clans.Values.Count(c => world.CharactersOf(c.Id).Count > 0);
        int deadHunger = world.CumulativeDeathsHunger;
        int deadOldAge = world.CumulativeDeathsOldAge;
        int deadDisease = world.CumulativeDeathsDisease;

        Console.WriteLine($"VERDICT");
        Console.WriteLine($"  alive characters:  {pop}");
        Console.WriteLine($"  surviving families: {liveFamilies} / {families}");
        Console.WriteLine($"  starvation deaths:  {deadHunger}");
        Console.WriteLine($"  disease deaths:     {deadDisease}");
        Console.WriteLine($"  old-age deaths:     {deadOldAge}");
        Console.WriteLine();
        Console.WriteLine(pop > 0 ? "POPULATION SURVIVED." : "POPULATION COLLAPSED.");
    }
}
