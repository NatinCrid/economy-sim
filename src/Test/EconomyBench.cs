using EconomySim.Core;
using EconomySim.Sim;
using EconomySim.Worldgen;

namespace EconomySim.Test;

/// <summary>
/// Multi-run benchmark harness. Runs the same headless sim N times with the same seed and
/// reports statistics (median, min, max, IQR, mean, stdev, coefficient of variation) for the
/// top-level wall time and every per-system / per-phase timing.
///
/// Why we need this: at 28-region scale, parallel-execution scheduling varies enough run-to-run
/// to make single-run measurements unreliable (~15-20% spread between identical runs). A change
/// that genuinely saves 10% is invisible in single-run data. Stats across N runs separates real
/// signal from scheduling noise.
///
/// Stays in-process to avoid dotnet startup overhead per run. Forces GC between runs so heap
/// state from the previous world doesn't bias the next.
/// </summary>
public static class EconomyBench
{
    public static void Run(int seed, int runs, int years)
    {
        Console.WriteLine("============================================================");
        Console.WriteLine($"  Economy benchmark  (seed {seed}, {runs} runs × {years}y)");
        Console.WriteLine("============================================================");
        Console.WriteLine();

        var perRunTotalSec = new List<double>();
        // Stores per-run metric → seconds. Keys come from sim.SystemTimingsMs and each hot
        // system's PhaseTimingsMs. We collect into a flat dict per run, then aggregate.
        var perRunMetrics = new List<Dictionary<string, double>>();
        var perRunWorldStats = new List<(int chars, int clans, int bizes, int memMB)>();

        for (int i = 1; i <= runs; i++)
        {
            Console.WriteLine($"--- Run {i}/{runs} ---");

            var generator = new WorldGenerator(seed) { RegionCount = 30, TilesPerRegionSide = 10 };
            var clock = new GameClock(new InGameDate(1, 1, 1));
            var world = generator.GenerateWorld(clock.Now);
            var sim = SimulationFactory.BuildStandard(world, clock, seed);
            world.PerfEnabled = true;   // headless bench always profiles
            sim.Warmup(days: InGameDate.DaysPerYear * 5);

            int startYear = clock.Now.Year;
            int endYear = startYear + years;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Now.Year < endYear)
            {
                sim.AdvanceHeadless(days: InGameDate.DaysPerYear);
                while (world.EventLog.Count > 0) world.EventLog.Dequeue();
            }
            sw.Stop();
            double totalSec = sw.Elapsed.TotalSeconds;
            perRunTotalSec.Add(totalSec);

            // Pull per-system + per-phase timings (in seconds for readability).
            var metrics = new Dictionary<string, double>();
            foreach (var (name, ms) in sim.SystemTimingsMs)
                metrics[$"sys/{name}"] = ms / 1000.0;
            CollectPhases(sim, metrics);
            perRunMetrics.Add(metrics);

            int charsAlive = world.LivingCharacters.Count();
            int clansAlive = world.Clans.Values.Count(c => !c.DissolvedDay.HasValue);
            int bizes = world.Businesses.Count;
            int memMB = (int)(GC.GetTotalMemory(forceFullCollection: false) / (1024 * 1024));
            perRunWorldStats.Add((charsAlive, clansAlive, bizes, memMB));

            Console.WriteLine($"  Wall: {totalSec:F1}s | chars: {charsAlive:N0} | clans: {clansAlive} | bizes: {bizes:N0} | mem: {memMB} MB");
            Console.WriteLine();

            // Force release of this run's world before starting the next, otherwise peak heap
            // doubles and Gen2 GC pauses bias the later runs.
            sim = null!;
            world = null!;
            clock = null!;
            generator = null!;
            metrics = null!;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        PrintStats(seed, runs, years, perRunTotalSec, perRunMetrics, perRunWorldStats);
    }

    private static void CollectPhases(Simulation sim, Dictionary<string, double> metrics)
    {
        // No reflection / type-switch: Simulation harvests every ITimedSystem itself (including
        // those nested in a ConcurrentGroup). Phase timings come back in ms; bench works in seconds.
        foreach (var (k, v) in sim.CollectSubPhaseTimings())
            metrics[k] = v / 1000.0;
    }

    private static void PrintStats(int seed, int runs, int years,
        List<double> totalSec, List<Dictionary<string, double>> perRunMetrics,
        List<(int chars, int clans, int bizes, int memMB)> worldStats)
    {
        Console.WriteLine("============================================================");
        Console.WriteLine($"  Statistics  (seed {seed}, {runs} runs × {years}y)");
        Console.WriteLine("============================================================");
        Console.WriteLine();

        // Per-run summary.
        Console.WriteLine("Per-run summary:");
        for (int i = 0; i < runs; i++)
        {
            var (chars, clans, bizes, mem) = worldStats[i];
            Console.WriteLine($"  Run {i + 1}:  wall {totalSec[i],7:F1}s   chars {chars,7:N0}   clans {clans,4}   bizes {bizes,5:N0}   mem {mem,5} MB");
        }
        Console.WriteLine();

        // Total wall stats.
        Console.WriteLine("Wall-clock statistics:");
        PrintStatLine("Total wall", totalSec);
        Console.WriteLine();

        // Per-metric stats — collect every key that appeared in any run.
        var allKeys = new HashSet<string>();
        foreach (var m in perRunMetrics) foreach (var k in m.Keys) allKeys.Add(k);

        // For each metric build the per-run vector (filling 0 for absent runs — unlikely but
        // would happen if a phase only fired in some runs due to RNG drift).
        var metricVectors = new Dictionary<string, List<double>>();
        foreach (var k in allKeys)
        {
            var vec = new List<double>();
            foreach (var m in perRunMetrics) vec.Add(m.GetValueOrDefault(k));
            metricVectors[k] = vec;
        }

        // Sort by mean descending (biggest cost first) — that's what you want to optimize.
        var sorted = metricVectors
            .Select(kv => (key: kv.Key, vec: kv.Value, mean: kv.Value.Average()))
            .OrderByDescending(t => t.mean)
            .ToList();

        Console.WriteLine($"Per-metric statistics  (sorted by mean cost, CoV = coefficient of variation = stdev/mean):");
        Console.WriteLine($"  {"Metric",-50}  {"median",8}  {"min",8}  {"max",8}  {"mean",8}  {"stdev",8}  {"CoV",6}");
        Console.WriteLine($"  {new string('-', 50)}  {new string('-', 8)}  {new string('-', 8)}  {new string('-', 8)}  {new string('-', 8)}  {new string('-', 8)}  {new string('-', 6)}");
        foreach (var (key, vec, mean) in sorted)
        {
            if (mean < 0.5) continue;  // skip metrics under 0.5s mean — not worth showing
            double median = Median(vec);
            double min = vec.Min();
            double max = vec.Max();
            double stdev = Stdev(vec, mean);
            double cov = mean > 0 ? stdev / mean * 100.0 : 0;
            Console.WriteLine($"  {Trunc(key, 50),-50}  {median,7:F1}s  {min,7:F1}s  {max,7:F1}s  {mean,7:F1}s  {stdev,7:F1}s  {cov,5:F1}%");
        }
        Console.WriteLine();

        // Stability ranking — lowest CoV metrics are the most reliable for measuring code changes.
        Console.WriteLine("Stability ranking  (low CoV = reliable signal, high CoV = noisy):");
        var stability = sorted
            .Where(t => t.mean >= 1.0)  // ignore tiny metrics where stdev is meaningless
            .Select(t => (t.key, mean: t.mean, cov: Stdev(t.vec, t.mean) / t.mean * 100.0))
            .OrderBy(t => t.cov)
            .Take(20)
            .ToList();
        foreach (var (key, mean, cov) in stability)
            Console.WriteLine($"  {Trunc(key, 50),-50}  mean {mean,6:F1}s   CoV {cov,5:F1}%");
        Console.WriteLine();

        // Headline numbers.
        double totalMedian = Median(totalSec);
        double totalMean = totalSec.Average();
        double totalStdev = Stdev(totalSec, totalMean);
        double totalCoV = totalMean > 0 ? totalStdev / totalMean * 100.0 : 0;
        Console.WriteLine($"HEADLINE: total wall median {totalMedian:F1}s  ±  CoV {totalCoV:F1}%");
        Console.WriteLine();
        Console.WriteLine("Tip: compare median + CoV against a saved baseline. A real improvement");
        Console.WriteLine("     shows up as median dropping by more than ~CoV percentage points.");
    }

    private static void PrintStatLine(string label, IReadOnlyList<double> values)
    {
        if (values.Count == 0) return;
        double median = Median(values);
        double min = values.Min();
        double max = values.Max();
        double mean = values.Average();
        double stdev = Stdev(values, mean);
        double cov = mean > 0 ? stdev / mean * 100.0 : 0;
        Console.WriteLine($"  {label,-20} median {median,7:F1}s   min {min,7:F1}s   max {max,7:F1}s   mean {mean,7:F1}s   stdev {stdev,6:F1}s   CoV {cov,5:F1}%");
    }

    private static double Median(IReadOnlyList<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        int n = sorted.Count;
        if (n == 0) return 0;
        if (n % 2 == 1) return sorted[n / 2];
        return (sorted[n / 2 - 1] + sorted[n / 2]) / 2.0;
    }

    private static double Stdev(IReadOnlyList<double> values, double mean)
    {
        if (values.Count < 2) return 0;
        double sumSq = 0;
        foreach (var v in values) { double d = v - mean; sumSq += d * d; }
        return Math.Sqrt(sumSq / (values.Count - 1));  // sample stdev
    }

    private static string Trunc(string s, int max) => s.Length <= max ? s : s.Substring(0, max - 1) + "…";
}
