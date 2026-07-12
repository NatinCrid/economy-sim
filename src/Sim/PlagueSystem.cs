using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Annual tick. Settlement-level plague outbreaks driven by housing density. Replaces the old
/// per-character monthly disease roll (which was the dominant hot-path RNG cost and didn't
/// model real plague dynamics — diseases historically spread in crowded settlements, not
/// uniformly across the world). Outbreaks log on the world event stream + every affected
/// clan's settlement event log, and kill specific named characters (age-weighted) so deaths
/// remain individually meaningful, not just stat decrements.
/// </summary>
public sealed class PlagueSystem : ISimulationSystem
{
    public bool RunDuringWarmup => false;

    /// <summary>Cooldown — settlements don't get back-to-back plagues every year even when
    /// crowded. Realistic: it takes ~decade for next big outbreak under same conditions.</summary>
    private const int PlagueCooldownYears = 10;

    /// <summary>Years of grace at world start before any plagues fire. Lets the world settle
    /// into reasonable density before mortality events start.</summary>
    private const int PlagueGracePeriodYears = 20;

    private readonly int _seed;
    private int _lastYear = int.MinValue;

    public PlagueSystem(int seed) { _seed = seed; }

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        if (to.Year == _lastYear) return;
        _lastYear = to.Year;
        if (to.Year < PlagueGracePeriodYears) return;

        var rng = new Random(HashCode.Combine(_seed, 0xBEEF_DEAD, to.Year));

        foreach (var sett in world.Settlements.Values)
        {
            // Cooldown
            if (to.Year - sett.LastPlagueYear < PlagueCooldownYears) continue;

            // Compute crowding ratio across the whole settlement (not per-clan — disease
            // doesn't care about clan boundaries; everyone breathes the same air).
            int residents = world.CharactersIn(sett.Id).Count;
            if (residents < 20) continue; // tiny settlement — not enough host density
            int housing = sett.HousingCapacity;
            if (housing <= 0) continue;
            double ratio = (double)residents / housing;

            // Plague probability scales with crowding. Bumped up so plague is a real population
            // brake — at moderate crowding, expect a plague every ~25 years per settlement.
            double yearProb = ratio switch
            {
                < 1.0  => 0.005,   // 0.5% baseline — sporadic outbreaks even in good times
                < 1.5  => 0.04,    // 4% — overcrowded (~once per 25y per settlement)
                < 2.0  => 0.12,    // 12% — severe crowding (every 8-10y)
                _      => 0.25,    // 25% — slum conditions (every 4y)
            };
            if (rng.NextDouble() >= yearProb) continue;

            // Severity scales with crowding at the time of outbreak.
            PlagueSeverity severity = ratio switch
            {
                < 1.2  => PlagueSeverity.Mild,
                < 1.7  => PlagueSeverity.Severe,
                _      => PlagueSeverity.Cataclysmic,
            };
            FireOutbreak(world, sett, severity, to, rng);
        }
    }

    private static void FireOutbreak(GameWorld world, Settlement sett, PlagueSeverity severity, InGameDate today, Random rng)
    {
        sett.LastPlagueYear = today.Year;
        var residents = world.CharactersIn(sett.Id).ToList(); // snapshot — we'll mutate the index via deaths

        // ── Abstracted-mortal pop deaths (per clan with mortals in this settlement) ──
        // Plague hits the abstract pool with the SAME per-age-bracket death rates used for
        // individual characters. Bracket math runs on counts so we don't need RNG per mortal.
        var deathsByClan = new Dictionary<int, int>();
        foreach (var (clanId, settPop) in sett.MortalPopByClan)
        {
            if (settPop.Total == 0) continue;
            int killedChild = SamplePopDeaths(settPop.Child, MortalPopDeathChance(MortalAgeBracket.Child, severity), rng);
            int killedAdol  = SamplePopDeaths(settPop.Adolescent, MortalPopDeathChance(MortalAgeBracket.Adolescent, severity), rng);
            int killedAdult = SamplePopDeaths(settPop.Adult, MortalPopDeathChance(MortalAgeBracket.Adult, severity), rng);
            int killedElder = SamplePopDeaths(settPop.Elder, MortalPopDeathChance(MortalAgeBracket.Elder, severity), rng);
            settPop.Remove(MortalAgeBracket.Child, killedChild);
            settPop.Remove(MortalAgeBracket.Adolescent, killedAdol);
            settPop.Remove(MortalAgeBracket.Adult, killedAdult);
            settPop.Remove(MortalAgeBracket.Elder, killedElder);
            int totalKilled = killedChild + killedAdol + killedAdult + killedElder;
            if (totalKilled > 0)
            {
                // Also subtract from the clan's overall MortalPop counter so the totals stay
                // consistent across all settlements the clan holds.
                if (world.Clans.TryGetValue(clanId, out var clan))
                {
                    clan.MortalPop.Remove(MortalAgeBracket.Child, killedChild);
                    clan.MortalPop.Remove(MortalAgeBracket.Adolescent, killedAdol);
                    clan.MortalPop.Remove(MortalAgeBracket.Adult, killedAdult);
                    clan.MortalPop.Remove(MortalAgeBracket.Elder, killedElder);
                    clan.MortalDeathsDisease += totalKilled;
                }
                deathsByClan[clanId] = deathsByClan.GetValueOrDefault(clanId) + totalKilled;
            }
        }

        if (residents.Count == 0 && deathsByClan.Count == 0) return;

        // Per-character deaths (only Earth+ talents that haven't broken through to Foundation
        // can still die from plague — fully cultivated characters are immune). With mortals
        // abstracted to MortalPop, this loop only catches individually-tracked pre-cultivators.
        var deaths = new List<Character>();
        foreach (var c in residents)
        {
            if (!c.IsAlive) continue;
            if (c.Realm >= CultivationRealm.FoundationEstablishment) continue;
            if (c.Job.Kind != JobKind.Idle) continue;
            double chance = DeathChance(c.Age, severity);
            if (chance > 0 && rng.NextDouble() < chance)
            {
                c.DeathDate = today;
                c.DeathCause = DeathCause.Disease;
                deaths.Add(c);
                if (c.AffiliationClanId is int cid)
                    deathsByClan[cid] = deathsByClan.GetValueOrDefault(cid) + 1;
            }
        }

        // Apply per-char deaths (mutates world indices).
        foreach (var c in deaths) CharacterDeath.Process(world, c);

        // World event log + per-clan settlement events.
        string severityLabel = severity switch
        {
            PlagueSeverity.Mild => "plague",
            PlagueSeverity.Severe => "severe plague",
            PlagueSeverity.Cataclysmic => "cataclysmic plague",
            _ => "plague",
        };
        int totalDeaths = 0;
        foreach (var v in deathsByClan.Values) totalDeaths += v;
        world.LogEvent($"A {severityLabel} struck {sett.Name} in Y{today.Year} — {totalDeaths} died.");
        foreach (var (clanId, count) in deathsByClan)
        {
            if (world.Clans.TryGetValue(clanId, out var clan))
            {
                clan.LogSettlementEvent(new SettlementEvent(today.Year, sett.Id,
                    SettlementEventKind.PlagueOutbreak, CounterpartyClanId: null,
                    Amount: count, CultivatorsLost: 0));
            }
        }
    }

    /// <summary>Death chance per mortal-pop bracket. Mirrors the per-character DeathChance
    /// curve, just bucketed by bracket. Children and elders get hit hardest.</summary>
    private static double MortalPopDeathChance(MortalAgeBracket bracket, PlagueSeverity sev) => bracket switch
    {
        MortalAgeBracket.Child      => sev switch { PlagueSeverity.Mild => 0.25, PlagueSeverity.Severe => 0.45, _ => 0.70 },
        MortalAgeBracket.Adolescent => sev switch { PlagueSeverity.Mild => 0.05, PlagueSeverity.Severe => 0.12, _ => 0.25 },
        MortalAgeBracket.Adult      => sev switch { PlagueSeverity.Mild => 0.05, PlagueSeverity.Severe => 0.12, _ => 0.25 },
        MortalAgeBracket.Elder      => sev switch { PlagueSeverity.Mild => 0.30, PlagueSeverity.Severe => 0.55, _ => 0.75 },
        _ => 0.0,
    };

    /// <summary>Sample the binomial outcome: "out of N mortals at this rate, how many died?"
    /// Direct N-roll for small N, normal approximation for larger pools to avoid per-mortal
    /// RNG cost (the whole point of abstracting them).</summary>
    private static int SamplePopDeaths(int n, double p, Random rng)
    {
        if (n <= 0 || p <= 0) return 0;
        if (p >= 1) return n;
        if (n < 50)
        {
            int hits = 0;
            for (int i = 0; i < n; i++) if (rng.NextDouble() < p) hits++;
            return hits;
        }
        double mean = n * p;
        double variance = n * p * (1 - p);
        double u1 = rng.NextDouble();
        double u2 = rng.NextDouble();
        double z = System.Math.Sqrt(-2 * System.Math.Log(System.Math.Max(1e-12, u1)))
                 * System.Math.Cos(2 * System.Math.PI * u2);
        double sample = mean + System.Math.Sqrt(variance) * z;
        return System.Math.Clamp((int)System.Math.Round(sample), 0, n);
    }

    private static double DeathChance(int age, PlagueSeverity sev)
    {
        // Bumped from earlier values — plague is now a real brake. Children/elders die heavily,
        // adults still survive mostly. Cultivators-with-jobs are filtered out before this; pure
        // idle mortals + adolescents fall into these brackets.
        return age switch
        {
            < 3  => sev switch { PlagueSeverity.Mild => 0.40, PlagueSeverity.Severe => 0.60, _ => 0.85 },
            < 13 => sev switch { PlagueSeverity.Mild => 0.20, PlagueSeverity.Severe => 0.40, _ => 0.65 },
            < 18 => sev switch { PlagueSeverity.Mild => 0.05, PlagueSeverity.Severe => 0.12, _ => 0.25 },
            < 60 => sev switch { PlagueSeverity.Mild => 0.05, PlagueSeverity.Severe => 0.12, _ => 0.25 },
            _    => sev switch { PlagueSeverity.Mild => 0.30, PlagueSeverity.Severe => 0.55, _ => 0.75 },
        };
    }

    private enum PlagueSeverity { Mild, Severe, Cataclysmic }
}
