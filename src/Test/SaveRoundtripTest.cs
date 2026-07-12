using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.Persistence;
using EconomySim.Sim;
using EconomySim.World;
using EconomySim.Worldgen;

namespace EconomySim.Test;

/// <summary>
/// Phase-1 save round-trip verification. Runs a short sim, normalizes derived state via
/// RebuildIndices, snapshots it, saves to disk, reloads + RebuildIndices, snapshots again, and
/// asserts the two snapshots match. Proves (a) State-2 data round-trips intact and (b)
/// RebuildIndices reconstructs all derived (State-3) state identically — so the [JsonIgnore]'d
/// fields are safe to drop from the save. Also confirms the save file no longer contains the
/// excluded derived field names. Invoke: `EconomySim.exe --save-roundtrip [years] [seed]`.
/// </summary>
public static class SaveRoundtripTest
{
    public static void Run(int seed = 42, int simulateYears = 150)
    {
        Console.WriteLine("============================================================");
        Console.WriteLine($"  Save round-trip verification (seed {seed}, {simulateYears}y)");
        Console.WriteLine("============================================================");

        var generator = new WorldGenerator(seed) { RegionCount = 30, TilesPerRegionSide = 10 };
        var clock = new GameClock(new InGameDate(1, 1, 1));
        var world = generator.GenerateWorld(clock.Now);
        var sim = SimulationFactory.BuildStandard(world, clock, seed);

        string folder = Path.Combine(AppContext.BaseDirectory, "saves", "_roundtrip");
        Directory.CreateDirectory(folder);
        Clan.GlobalEventStore = new EventStore(Path.Combine(folder, "events.bin.gz"));

        sim.Warmup(days: InGameDate.DaysPerYear * 5);
        int startYear = clock.Now.Year;
        int endYear = startYear + simulateYears;
        while (clock.Now.Year < endYear)
        {
            sim.AdvanceHeadless(days: InGameDate.DaysPerYear);
            while (world.EventLog.Count > 0) world.EventLog.Dequeue();
        }
        Console.WriteLine($"Ran to year {clock.Now.Year}. Living chars: {world.LivingCharacters.Count()}, clans: {world.Clans.Count}");

        // War-roster INCREMENTAL-maintenance check: the roster, built only via births/deaths/
        // breakthroughs/clan-moves across the whole run, must match a brute-force recompute.
        int warMismatch = ValidateWarRoster(world);
        Console.WriteLine(warMismatch == 0
            ? "  [OK] war roster matches brute-force (incremental maintenance correct)"
            : $"  [!!] war roster: {warMismatch} clan(s) mismatch (incremental vs brute-force)");

        // Capital-region index INCREMENTAL-maintenance check: the per-clan per-region Foundation+
        // tally, maintained only via births/deaths/breakthroughs/clan-moves/MIGRATIONS across the
        // whole run, must yield the same capital as a brute-force recompute.
        int capMismatch = ValidateCapitalRegion(world);
        Console.WriteLine(capMismatch == 0
            ? "  [OK] capital-region index matches brute-force (incremental maintenance correct)"
            : $"  [!!] capital-region: {capMismatch} clan(s) mismatch (incremental vs brute-force)");

        // Normalize derived state to a fresh rebuild, then snapshot.
        world.RebuildIndices();
        var before = Snapshot(world);

        var mgr = new SaveManager(new JsonSaveSerializer());
        string path = Path.Combine(folder, "roundtrip" + new JsonSaveSerializer().FileExtension);
        mgr.Save(world, clock, path);
        long bytes = new FileInfo(path).Length;
        Console.WriteLine($"Saved {bytes:N0} bytes -> {path}");

        // Confirm the [JsonIgnore]'d derived fields are ABSENT from the save.
        string json = File.ReadAllText(path);
        string[] excluded =
        {
            // HomeRegionId is intentionally T2 (saved) — a remembered home, not purely derivable.
            "\"CombatStrength\"", "\"FoundationPlusCount\"", "\"AdultCultivatorCount\"",
            "\"AvgVitality\"", "\"TalentSum\"", "\"TalentSampleCount\"",
            "\"WorldTalentSum\"", "\"WorldTalentSampleCount\"",
        };
        int leaks = 0;
        foreach (var e in excluded)
            if (json.Contains(e)) { Console.WriteLine($"  LEAK: derived field {e} present in save"); leaks++; }
        Console.WriteLine(leaks == 0
            ? "  [OK] no derived (State-3) fields found in the save file"
            : $"  [!!] {leaks} derived field(s) leaked into the save");

        // Reload + rebuild, then re-snapshot.
        var (world2, _) = mgr.Load(path);
        EconomySim.Economy.RecipeLibrary.Populate(world2);
        world2.RebuildIndices();
        var after = Snapshot(world2);

        int mismatches = Compare(before, after);
        Console.WriteLine();
        Console.WriteLine(mismatches == 0 && leaks == 0 && warMismatch == 0 && capMismatch == 0
            ? "RESULT: PASS — round-trips, derived state identical, war roster + capital index correct."
            : $"RESULT: FAIL — {mismatches} field mismatch(es), {leaks} save leak(s), {warMismatch} war-roster mismatch(es), {capMismatch} capital-region mismatch(es).");
    }

    // Derived + key T2 totals captured for comparison. Doubles scaled to integers to dodge
    // float-format noise (AvgVitality ×100, talent means ×1000).
    private sealed record Snap(
        int Chars, int Clans, int Setts, int Biz, long Silver, long Food, long Mortal,
        long WorldTalentMean1000,
        Dictionary<int, (long combat, int fnd, int cult, int home, int living, long vit100, long talent1000)> Per);

    private static Snap Snapshot(GameWorld w)
    {
        var per = new Dictionary<int, (long, int, int, int, int, long, long)>();
        long silver = 0, food = 0, mortal = 0;
        foreach (var c in w.Clans.Values)
        {
            silver += c.TotalCash(w.Core.Silver, w.Core.Gold);
            food += c.TotalOf(w.Core.Food);
            mortal += c.MortalPop.Total;
            per[c.Id] = (c.CombatStrength, c.FoundationPlusCount, c.AdultCultivatorCount, c.HomeRegionId,
                w.CharactersOf(c.Id).Count, (long)Math.Round(c.AvgVitality * 100), (long)Math.Round(c.TalentMean * 1000));
        }
        return new Snap(w.LivingCharacters.Count(), w.Clans.Count, w.Settlements.Count, w.Businesses.Count,
            silver, food, mortal, (long)Math.Round(w.WorldTalentMean * 1000), per);
    }

    private static int Compare(Snap a, Snap b)
    {
        int m = 0;
        void Chk(string name, object x, object y)
        {
            if (!x.Equals(y)) { Console.WriteLine($"  MISMATCH {name}: {x} != {y}"); m++; }
        }
        Chk("LivingChars", a.Chars, b.Chars);
        Chk("Clans", a.Clans, b.Clans);
        Chk("Settlements", a.Setts, b.Setts);
        Chk("Businesses", a.Biz, b.Biz);
        Chk("TotalSilver", a.Silver, b.Silver);
        Chk("TotalFood", a.Food, b.Food);
        Chk("TotalMortalPop", a.Mortal, b.Mortal);
        Chk("WorldTalentMean", a.WorldTalentMean1000, b.WorldTalentMean1000);

        int combat = 0, fnd = 0, cult = 0, home = 0, living = 0, vit = 0, talent = 0, missing = 0;
        foreach (var (id, va) in a.Per)
        {
            if (!b.Per.TryGetValue(id, out var vb)) { missing++; continue; }
            if (va.combat != vb.combat) combat++;
            if (va.fnd != vb.fnd) fnd++;
            if (va.cult != vb.cult) cult++;
            if (va.home != vb.home) home++;
            if (va.living != vb.living) living++;
            if (va.vit100 != vb.vit100) vit++;
            if (va.talent1000 != vb.talent1000) talent++;
        }
        int perFieldTotal = combat + fnd + cult + home + living + vit + talent + missing;
        if (perFieldTotal > 0)
        {
            Console.WriteLine($"  per-clan mismatches by field (of {a.Per.Count} clans): " +
                $"combat={combat} foundation={fnd} cultivators={cult} home={home} living={living} vit={vit} talent={talent} missingClan={missing}");
            m += perFieldTotal;
        }
        return m;
    }

    /// <summary>Brute-force check that the incrementally-maintained war roster equals the set of
    /// living Foundation+ members per clan. Catches any missed maintenance point (drift).</summary>
    private static int ValidateWarRoster(GameWorld w)
    {
        int mismatches = 0, shown = 0;
        foreach (var clan in w.Clans.Values)
        {
            var expected = new HashSet<int>();
            foreach (var m in w.CharactersOf(clan.Id))
                if (m.IsAlive && m.Realm >= CultivationRealm.FoundationEstablishment)
                    expected.Add(m.Id);
            var actual = new HashSet<int>();
            foreach (var m in w.LowestRealmWarMembers(clan.Id, int.MaxValue))
                actual.Add(m.Id);
            if (!expected.SetEquals(actual))
            {
                mismatches++;
                if (shown++ < 5)
                    Console.WriteLine($"    war-roster mismatch clan {clan.Id}: brute-force {expected.Count} Foundation+, roster {actual.Count}");
            }
        }
        return mismatches;
    }

    /// <summary>Brute-force check that the incrementally-maintained capital-region index yields the
    /// same capital (region with the most living Foundation+ cultivators, tiebreak lowest region id)
    /// as a from-scratch per-member recompute. Catches any missed migration/birth/death/breakthrough/
    /// clan-move maintenance point.</summary>
    private static int ValidateCapitalRegion(GameWorld w)
    {
        int mismatches = 0, shown = 0;
        foreach (var clan in w.Clans.Values)
        {
            var byRegion = new Dictionary<int, int>();
            foreach (var m in w.CharactersOf(clan.Id))
            {
                if (!m.IsAlive || m.Realm < CultivationRealm.FoundationEstablishment) continue;
                if (!w.Tiles.TryGetValue(m.LocationTileId, out var t)) continue;
                byRegion[t.RegionId] = byRegion.GetValueOrDefault(t.RegionId) + 1;
            }
            int bestCount = 0, bestRegion = -1;
            foreach (var (region, count) in byRegion)
                if (count > bestCount || (count == bestCount && region < bestRegion))
                { bestCount = count; bestRegion = region; }
            int? expected = bestRegion >= 0 ? bestRegion : (int?)null;

            int? actual = w.CapitalRegionByFoundation(clan.Id);
            if (expected != actual)
            {
                mismatches++;
                if (shown++ < 5)
                    Console.WriteLine($"    capital-region mismatch clan {clan.Id}: brute-force {expected}, index {actual}");
            }
        }
        return mismatches;
    }
}
