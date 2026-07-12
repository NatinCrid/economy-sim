using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.Sim;
using EconomySim.World;
using EconomySim.Worldgen;
using EconomySim.Characters;

namespace EconomySim.UI.Screens;

/// <summary>
/// Live progress published by the background sim thread. The UI thread reads this every frame
/// to render the loading screen. Volatile/Interlocked usage keeps reads cheap and tear-free.
/// </summary>
public sealed class SimProgress
{
    public volatile bool Finished;
    public volatile bool Failed;
    public string? FailMessage;
    public string? ReportHtmlPath;
    public string? ReportJsonPath;

    /// <summary>Wall-clock start of the sim run. Set by SimRunner.Start before launching the
    /// task. The loading screen subtracts this from "now" each frame to show elapsed time.</summary>
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Captured once when the sim finishes so the elapsed display freezes on the
    /// final value (instead of ticking up forever).</summary>
    public DateTime? FinishedAtUtc { get; set; }

    /// <summary>Elapsed wall time since the sim started. Stops climbing once the sim finishes.</summary>
    public TimeSpan Elapsed => (FinishedAtUtc ?? DateTime.UtcNow) - StartedAtUtc;

    private long _yearsDoneL;
    public int YearsDone => (int)System.Threading.Interlocked.Read(ref _yearsDoneL);
    public void SetYearsDone(int v) => System.Threading.Interlocked.Exchange(ref _yearsDoneL, v);

    public int TotalYears;

    // Snapshot stats — set occasionally from the sim thread, read freely from UI thread.
    // Chars  = tracked Character objects (Earth+ talent kids + cultivators)
    // Mortals = abstracted MortalPop (the 100M+ pop, never individually tracked)
    private long _chars, _clans, _bizes, _mortals;
    public int Chars     => (int)System.Threading.Interlocked.Read(ref _chars);
    public int Clans     => (int)System.Threading.Interlocked.Read(ref _clans);
    public int Bizes     => (int)System.Threading.Interlocked.Read(ref _bizes);
    public long Mortals  => System.Threading.Interlocked.Read(ref _mortals);
    public void SetWorldStats(int chars, int clans, int bizes, long mortals)
    {
        System.Threading.Interlocked.Exchange(ref _chars, chars);
        System.Threading.Interlocked.Exchange(ref _clans, clans);
        System.Threading.Interlocked.Exchange(ref _bizes, bizes);
        System.Threading.Interlocked.Exchange(ref _mortals, mortals);
    }

    // Per-realm counts for cultivation breakdown panel. Locked update because we replace the
    // whole dict — UI reads the reference, then iterates the snapshot.
    private readonly object _realmLock = new();
    private Dictionary<CultivationRealm, int> _realmCounts = new();
    public Dictionary<CultivationRealm, int> RealmCountsSnapshot()
    {
        lock (_realmLock) return new Dictionary<CultivationRealm, int>(_realmCounts);
    }
    public void SetRealmCounts(Dictionary<CultivationRealm, int> counts)
    {
        lock (_realmLock) _realmCounts = counts;
    }

    // Per-talent-tier counts (Mortal/Earth/Heaven/Immortal/Saint/Divine). Same snapshot-replace
    // pattern as realm counts so the UI thread reads a stable dict reference each frame.
    private readonly object _talentLock = new();
    private Dictionary<TalentTier, int> _talentCounts = new();
    public Dictionary<TalentTier, int> TalentCountsSnapshot()
    {
        lock (_talentLock) return new Dictionary<TalentTier, int>(_talentCounts);
    }
    public void SetTalentCounts(Dictionary<TalentTier, int> counts)
    {
        lock (_talentLock) _talentCounts = counts;
    }

    // Per-region populations. Key is region name (already user-facing in the world tab).
    // Sorted by descending population when read so the UI shows the biggest regions first.
    private readonly object _regionLock = new();
    private List<(string Name, int Pop)> _regionPops = new();
    public List<(string Name, int Pop)> RegionPopsSnapshot()
    {
        lock (_regionLock) return new List<(string, int)>(_regionPops);
    }
    public void SetRegionPops(List<(string, int)> pops)
    {
        lock (_regionLock) _regionPops = pops;
    }
}

/// <summary>
/// Runs a headless simulation on a background thread, publishing progress for the UI.
/// Replicates EconomyTest.Run's core loop but skips the heavy console output and writes the
/// HTML + JSON report via ChartReport at the end.
/// </summary>
public static class SimRunner
{
    /// <summary>Kicks off a background task. The returned Task completes when the sim finishes
    /// or fails; UI polls `progress.Finished` and reads stats during the run.</summary>
    public static System.Threading.Tasks.Task Start(AppConfig cfg, SimProgress progress)
    {
        progress.TotalYears = cfg.ResumeFromSave ? cfg.ResumeAddYears : cfg.SimYears;
        progress.StartedAtUtc = DateTime.UtcNow;
        return System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                if (cfg.ResumeFromSave) ResumeInternal(cfg, progress);
                else RunInternal(cfg, progress);
            }
            catch (Exception ex)
            {
                progress.Failed = true;
                progress.FailMessage = ex.Message;
            }
            finally
            {
                progress.FinishedAtUtc = DateTime.UtcNow;
                progress.Finished = true;
            }
        });
    }

    /// <summary>Run folders under saves/ that can be resumed — i.e. that hold a world snapshot
    /// (econ_save_seed*.jsonl.gz, which EVERY run writes). Newest first. Cheap directory scan —
    /// fine to call from the menu each frame. (Resume loads the snapshot, not a separate save.)</summary>
    public static List<string> ListResumableSaves()
    {
        var result = new List<string>();
        var dir = System.IO.Path.Combine(AppContext.BaseDirectory, "saves");
        if (!System.IO.Directory.Exists(dir)) return result;
        foreach (var folder in System.IO.Directory.GetDirectories(dir))
        {
            if (System.IO.Directory.GetFiles(folder, "econ_save_seed*.jsonl.gz").Length > 0)
                result.Add(System.IO.Path.GetFileName(folder));
        }
        result.Sort((a, b) => string.CompareOrdinal(b, a));   // rough newest-first by name
        return result;
    }

    /// <summary>Parse the trailing seed from a run-folder name like "2000y_seed42" → 42 (fallback 42).</summary>
    private static int SeedFromFolderName(string folder)
    {
        int i = folder.LastIndexOf("seed", StringComparison.Ordinal);
        if (i >= 0 && int.TryParse(folder.AsSpan(i + 4), out var s)) return s;
        return 42;
    }

    /// <summary>RESUME a prior run: load the latest world SNAPSHOT (econ_save_seed*.jsonl.gz — every
    /// run writes it; ~15MB gzipped, skips lore that isn't needed to continue), rebuild derived state,
    /// wire the cold archives in APPEND mode (no folder-clean — that would erase the pre-checkpoint
    /// history), run the extra years, append a fresh snapshot + report in place. Self-contained
    /// (mirrors EconomyResume) so it doesn't touch the fresh-run RunInternal. Report covers the
    /// resumed segment. Loading the snapshot (vs a 400MB full save) is what makes EXISTING runs
    /// resumable without a re-run.</summary>
    private static void ResumeInternal(AppConfig cfg, SimProgress progress)
    {
        string folderName = cfg.ResumeSaveFolder ?? "";
        string runFolder = System.IO.Path.Combine(AppContext.BaseDirectory, "saves", folderName);
        var snaps = System.IO.Directory.Exists(runFolder)
            ? System.IO.Directory.GetFiles(runFolder, "econ_save_seed*.jsonl.gz")
            : System.Array.Empty<string>();
        if (snaps.Length == 0)
        {
            progress.Failed = true;
            progress.FailMessage = $"No world snapshot to resume in {folderName}.";
            return;
        }
        int seed = SeedFromFolderName(folderName);

        var loaded = EconomySim.Sim.SaveSystem.LoadLatestSnapshot(snaps[0]);
        if (loaded is null)
        {
            progress.Failed = true;
            progress.FailMessage = $"Failed to load snapshot in {folderName}.";
            return;
        }
        var (world, loadedYear) = loaded.Value;
        var clock = new GameClock(new InGameDate(loadedYear, 1, 1));
        EconomySim.Economy.RecipeLibrary.Populate(world);   // static recipe catalog
        world.RebuildIndices();                             // derived indices aren't persisted
        var sim = SimulationFactory.BuildStandard(world, clock, seed);
        world.PerfEnabled = cfg.CaptureSystemPerf;

        // APPEND to the existing cold archives — continue the history, don't wipe it.
        EconomySim.Clans.Clan.GlobalEventStore = new EconomySim.Sim.EventStore(System.IO.Path.Combine(runFolder, "events.bin.gz"), append: true);
        world.DissolvedArchive = new EconomySim.Sim.DissolvedClanArchive(System.IO.Path.Combine(runFolder, "dissolved_clans.jsonl.gz"), append: true);

        int startYear = clock.Now.Year;
        int endYear = startYear + cfg.ResumeAddYears;
        // Windowed report: span-named segments, capped length. Resume's segments sit alongside the
        // prior run's (different absolute spans) — never overwriting them. Tick on the ABSOLUTE year.
        // isContinuation: this extends an earlier run, so no segment is history's first window —
        // houses must not re-dump their pre-resume log (would "re-found" them at the resume boundary).
        var report = new EconomySim.Test.ReportWindower(runFolder, isContinuation: true);
        report.Tick(clock.Now.Year, world);
        PushStats(progress, world);

        while (clock.Now.Year < endYear)
        {
            sim.AdvanceHeadless(days: InGameDate.DaysPerYear);
            while (world.EventLog.Count > 0) world.EventLog.Dequeue();
            report.Tick(clock.Now.Year, world);
            int off = clock.Now.Year - startYear;
            progress.SetYearsDone(off);
            if (off % 5 == 0) PushStats(progress, world);
        }
        progress.SetYearsDone(cfg.ResumeAddYears);
        PushStats(progress, world);

        // Cold saves on finish — append a fresh snapshot (the resume source for next time) + flush
        // the appended archives BEFORE finishing the report (its dissolved-name pass reads the archive).
        try { EconomySim.Sim.SaveSystem.AppendSnapshot(world, clock.Now.Year, seed, runFolder); }
        catch (Exception ex) { progress.FailMessage = $"Snapshot at year {clock.Now.Year} failed: {ex.Message}"; }
        if (EconomySim.Clans.Clan.GlobalEventStore is { } es) { es.Flush(); es.Dispose(); EconomySim.Clans.Clan.GlobalEventStore = null; }
        if (world.DissolvedArchive is { } dca) { dca.Flush(); dca.Dispose(); world.DissolvedArchive = null; }

        report.Finish(world);
        progress.ReportHtmlPath = report.LastHtmlPath;
        progress.ReportJsonPath = report.LastJsonPath;
    }

    private static void RunInternal(AppConfig cfg, SimProgress progress)
    {
        int seed = cfg.ResolveSeed();
        var generator = new WorldGenerator(seed)
        {
            RegionCount = cfg.RegionCount,
            TilesPerRegionSide = 10,
            FamiliesPerSettlementMin = cfg.FamiliesMin,
            FamiliesPerSettlementMax = cfg.FamiliesMax,
            MembersPerFamilyMin = cfg.MembersMin,
            MembersPerFamilyMax = cfg.MembersMax,
            EliteFamilyCount = cfg.EliteFamilies,
            EliteFamilyMemberCount = cfg.EliteFamilySize,
        };
        var clock = new GameClock(new InGameDate(1, 1, 1));
        var world = generator.GenerateWorld(clock.Now);

        // Per-run cold-save folder, cleaned before we write anything so this run can't mix with a
        // stale prior run of the same {years}y_seed{seed} config. Then wire the cold archives INTO
        // it, BEFORE warmup, so clans that die during warmup are archived too. Mirrors EconomyTest
        // so GUI and CLI runs produce the identical cold-save set (world snapshot + dissolved-clan
        // archive + event store + report).
        var runFolder = System.IO.Path.Combine(AppContext.BaseDirectory, "saves", $"{cfg.SimYears}y_seed{seed}");
        EconomySim.Sim.SaveSystem.PrepareRunFolder(runFolder);
        EconomySim.Clans.Clan.GlobalEventStore = new EconomySim.Sim.EventStore(System.IO.Path.Combine(runFolder, "events.bin.gz"));
        world.DissolvedArchive = new EconomySim.Sim.DissolvedClanArchive(System.IO.Path.Combine(runFolder, "dissolved_clans.jsonl.gz"));

        var sim = SimulationFactory.BuildStandard(world, clock, seed);
        // Drive the instrumentation master switch off the menu's "Capture per-system perf" toggle.
        // When off, Simulation skips its per-system Stopwatch entirely (genuinely zero overhead).
        world.PerfEnabled = cfg.CaptureSystemPerf;
        sim.Warmup(days: InGameDate.DaysPerYear * cfg.WarmupYears);

        // Push an initial stats snapshot so the loading screen has something to show
        // before the first year completes.
        PushStats(progress, world);

        int startYear = clock.Now.Year;
        int endYear = startYear + cfg.SimYears;

        // Windowed report — span-named segments capped at ReportWindower.WindowYears, so a long run
        // splits into several openable reports instead of one giant file. The windower owns the
        // snapshot stride + segment rollover; Tick it on the ABSOLUTE clock year each year.
        var report = new EconomySim.Test.ReportWindower(runFolder);

        // Perf accumulators — only populated when the menu's "Capture per-system perf" toggle
        // is on. Off by default to avoid the small reflection cost per period boundary.
        bool capturePerf = cfg.CaptureSystemPerf;
        var perfSw = capturePerf ? System.Diagnostics.Stopwatch.StartNew() : null;
        var periodTimings = new List<(int yearStart, int yearEnd, double seconds)>();
        var perWindowPhaseDeltas = new List<(int yearStart, int yearEnd, Dictionary<string, double> deltas)>();
        var lastPhaseCumulative = new Dictionary<string, double>();
        double lastSnapElapsed = 0;
        int lastSnapYear = 0;
        // Bucket size: ~10% of run length, min 10y. Gives ~10 windows so per-window deltas
        // are visible in the per-window matrix without being too granular.
        int periodWindowYears = Math.Max(10, cfg.SimYears / 10);
        // Per-1000y snapshots + the final world save go into the per-run cold-save folder (cleaned
        // at start), alongside the dissolved-clan archive, event store, and report.
        var saveOutDir = runFolder;
        const int SaveSnapshotInterval = 1000;

        while (clock.Now.Year < endYear)
        {
            sim.AdvanceHeadless(days: InGameDate.DaysPerYear);
            while (world.EventLog.Count > 0) world.EventLog.Dequeue();
            int yearOffset = clock.Now.Year - startYear;
            report.Tick(clock.Now.Year, world);   // windower handles stride + segment rollover
            progress.SetYearsDone(yearOffset);

            // Append a full-world snapshot to the shared save file every SaveSnapshotInterval
            // years. Acts as crash backup + historical archive. See EconomySim.Sim.SaveSystem
            // for format details. Skipped on year 0 (worldgen state is rarely interesting) but
            // always fired on the final year so the closing state is captured.
            bool isSaveYear = (yearOffset > 0 && yearOffset % SaveSnapshotInterval == 0)
                              || yearOffset == cfg.SimYears;
            if (isSaveYear)
            {
                try { SaveSystem.AppendSnapshot(world, clock.Now.Year, seed, saveOutDir); }
                catch (Exception ex) { progress.FailMessage = $"Save snapshot at year {clock.Now.Year} failed: {ex.Message}"; }
            }

            // Period & per-window phase delta capture — only when the toggle is on. Fires
            // every `periodWindowYears` years and on the final year. Snapshot all systems'
            // PhaseTimingsMs, compute the delta vs last snapshot, file it as one window.
            if (capturePerf)
            {
                bool isPeriodBoundary = (yearOffset > 0 && yearOffset % periodWindowYears == 0)
                                        || yearOffset == cfg.SimYears;
                if (isPeriodBoundary)
                {
                    double nowElapsed = perfSw!.Elapsed.TotalSeconds;
                    double windowSeconds = nowElapsed - lastSnapElapsed;
                    periodTimings.Add((lastSnapYear, yearOffset, windowSeconds));
                    var phaseSnapshot = CollectAllSubPhaseTimings(sim);
                    var windowDeltas = new Dictionary<string, double>();
                    foreach (var (k, v) in phaseSnapshot)
                        windowDeltas[k] = v - lastPhaseCumulative.GetValueOrDefault(k);
                    perWindowPhaseDeltas.Add((lastSnapYear, yearOffset, windowDeltas));
                    foreach (var (k, v) in phaseSnapshot) lastPhaseCumulative[k] = v;
                    lastSnapElapsed = nowElapsed;
                    lastSnapYear = yearOffset;
                }
            }

            // Throttle stat updates to every ~5 years — keeps the loading screen lively
            // without spamming Interlocked + dict allocations every single year.
            if (yearOffset % 5 == 0) PushStats(progress, world);
        }
        // Final stat snapshot so the Done screen has accurate numbers.
        progress.SetYearsDone(cfg.SimYears);
        PushStats(progress, world);

        // (No separate resume save — every run already writes the econ_save snapshot, which resume
        // loads. That snapshot IS the resume source, so GUI runs are resumable for free.)

        // Finalize the cold archives FIRST (flush trailing buffers) so the report's dissolved-name
        // pass can read a complete dissolved-clan archive.
        if (EconomySim.Clans.Clan.GlobalEventStore is { } es) { es.Flush(); es.Dispose(); EconomySim.Clans.Clan.GlobalEventStore = null; }
        if (world.DissolvedArchive is { } dca) { dca.Flush(); dca.Dispose(); world.DissolvedArchive = null; }

        // Finish the windowed report. Perf (if captured) attaches to the FINAL segment.
        var allSubPhases = capturePerf ? CollectAllSubPhaseTimings(sim) : null;
        report.Finish(world, capturePerf
            ? (c => c.SetPerfData(sim.SystemTimingsMs, allSubPhases!, periodTimings, perWindowPhaseDeltas))
            : null);
        progress.ReportHtmlPath = report.LastHtmlPath;
        progress.ReportJsonPath = report.LastJsonPath;
    }

    /// <summary>Pulls PhaseTimingsMs off every instrumented system into one merged dict.
    /// Mirrors EconomyTest.CollectAllSubPhaseTimings so the UI run's chart Performance tab
    /// shows the same data the headless test does.</summary>
    /// <summary>Harvests every instrumented system's sub-phase timings. Delegates to
    /// <see cref="Simulation.CollectSubPhaseTimings"/>, which walks the system list directly (no
    /// reflection) and descends into ConcurrentGroup inners — so Business/Cultivation are included.</summary>
    private static Dictionary<string, double> CollectAllSubPhaseTimings(Simulation sim)
        => sim.CollectSubPhaseTimings();

    private static void PushStats(SimProgress progress, GameWorld world)
    {
        int chars = world.LivingCharacterCount;
        int clans = 0;
        long mortals = 0;
        foreach (var c in world.Clans.Values)
        {
            if (!c.DissolvedDay.HasValue) clans++;
            mortals += c.MortalPop.Total;
        }
        int bizes = world.Businesses.Count;
        progress.SetWorldStats(chars, clans, bizes, mortals);

        // Aggregate realm + talent in ONE traversal — both are derived from c.Realm / c.TalentTier
        // per character and there's no reason to walk LivingCharacters twice every snapshot.
        var realm = new Dictionary<CultivationRealm, int>();
        var talent = new Dictionary<TalentTier, int>();
        foreach (var c in world.LivingCharacters)
        {
            realm[c.Realm] = realm.GetValueOrDefault(c.Realm) + 1;
            talent[c.TalentTier] = talent.GetValueOrDefault(c.TalentTier) + 1;
        }
        progress.SetRealmCounts(realm);
        progress.SetTalentCounts(talent);

        // Region populations: count living chars per region via the existing per-region index.
        // Sorted by descending count so the biggest regions show first in the UI list.
        var pops = new List<(string, int)>(world.Regions.Count);
        foreach (var region in world.Regions.Values)
        {
            int n = world.CharactersInRegion(region.Id).Count;
            pops.Add((region.Name, n));
        }
        pops.Sort((a, b) => b.Item2.CompareTo(a.Item2));
        progress.SetRegionPops(pops);
    }
}
