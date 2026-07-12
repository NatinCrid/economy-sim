using System;
using System.IO;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Economy;
using EconomySim.Persistence;
using EconomySim.Sim;

namespace EconomySim.Test;

/// <summary>
/// RESUME a previously-saved batch sim and continue it for more years. Loads the round-trippable
/// <c>resume.sav.json</c> that EconomyTest/SimRunner write on finish, rebuilds derived state, wires
/// the cold archives in APPEND mode (so dissolved-clan + event history CONTINUES rather than being
/// truncated), runs the extra years, and rewrites the save + snapshot IN PLACE.
///
/// Distinct from a fresh run: it does NOT clean the run folder (that would erase the pre-checkpoint
/// archives) and opens the archives append=true. CLI: <c>--econ-resume &lt;fromYears&gt; &lt;addYears&gt; [seed]</c>.
/// Mirrors GameSession.QuickLoad's proven load path (Load → Populate → RebuildIndices → BuildStandard).
/// </summary>
public static class EconomyResume
{
    public static void Run(int fromYears, int addYears, int seed)
    {
        string runFolder = Path.Combine(AppContext.BaseDirectory, "saves", $"{fromYears}y_seed{seed}");
        var snaps = Directory.Exists(runFolder)
            ? Directory.GetFiles(runFolder, "econ_save_seed*.jsonl.gz")
            : System.Array.Empty<string>();
        if (snaps.Length == 0)
        {
            Console.WriteLine($"No world snapshot (econ_save_seed*.jsonl.gz) in {runFolder}. Run a sim there first.");
            return;
        }
        if (addYears <= 0) { Console.WriteLine("Nothing to do: addYears must be > 0."); return; }

        Console.WriteLine($"Loading latest snapshot from {snaps[0]} ...");
        var loaded = SaveSystem.LoadLatestSnapshot(snaps[0]);
        if (loaded is null) { Console.WriteLine("Failed to load snapshot."); return; }
        var (world, loadedYear) = loaded.Value;
        var clock = new GameClock(new InGameDate(loadedYear, 1, 1));
        RecipeLibrary.Populate(world);   // static recipe catalog — rebuild from saved core item ids
        world.RebuildIndices();          // derived indices aren't persisted — rebuild from loaded dicts
        int startYear = clock.Now.Year;
        Console.WriteLine($"Resumed at year {startYear}: clans {world.Clans.Count}, dissolved {world.DissolvedClans.Count}, "
            + $"chars {world.Characters.Count}, itemInstances {world.ItemInstances.Count}");

        var sim = SimulationFactory.BuildStandard(world, clock, seed);
        world.PerfEnabled = true;

        // APPEND to the existing cold archives so the continued run EXTENDS the same history rather
        // than wiping it (the opposite of a fresh run's truncate-and-clean).
        Clan.GlobalEventStore = new EventStore(Path.Combine(runFolder, "events.bin.gz"), append: true);
        world.DissolvedArchive = new DissolvedClanArchive(Path.Combine(runFolder, "dissolved_clans.jsonl.gz"), append: true);

        int targetYear = startYear + addYears;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Now.Year < targetYear)
        {
            sim.AdvanceHeadless(days: InGameDate.DaysPerYear);
            while (world.EventLog.Count > 0) world.EventLog.Dequeue();
        }
        sw.Stop();

        // Append a fresh world snapshot (the resume source for next time); flush + close the archives.
        try { SaveSystem.AppendSnapshot(world, clock.Now.Year, seed, runFolder); } catch { }
        if (Clan.GlobalEventStore is { } es) { es.Flush(); es.Dispose(); Clan.GlobalEventStore = null; }
        if (world.DissolvedArchive is { } dca) { dca.Flush(); dca.Dispose(); world.DissolvedArchive = null; }

        long pop = 0;
        foreach (var c in world.Clans.Values) pop += c.MortalPop.Total;
        Console.WriteLine($"Ran {startYear} -> {clock.Now.Year} (+{addYears}y) in {sw.Elapsed.TotalSeconds:F1}s.");
        Console.WriteLine($"Now: clans {world.Clans.Count}, dissolved {world.DissolvedClans.Count}, "
            + $"chars {world.Characters.Count}, itemInstances {world.ItemInstances.Count}, mortalPop {pop:N0}.");
        Console.WriteLine($"Resume save + archives updated in {runFolder}.");
    }
}
