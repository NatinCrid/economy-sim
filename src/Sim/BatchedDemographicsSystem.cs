using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.World;
using EconomySim.Worldgen;

namespace EconomySim.Sim;

/// <summary>
/// Annual demographic engine for abstracted mortals (Clan.MortalPop / Settlement.MortalPopByClan).
///
/// What it does each year, per clan:
///   1. AGE — shift each bracket forward by its 1/width attrition rate.
///   2. ELDER ATTRITION — Elder bracket loses ~1/10 to natural death each year
///      (mortal lifespan ~70; Elder bracket spans 60+, average 10 years before death).
///   3. BIRTHS — fertile women × annual birth rate × sentiment × housing crowding factor.
///      For each birth, roll talent tier. Mortal-tier children join MortalPop.Child.
///      Earth+ talents are queued in Clan.PendingTalents for materialization as
///      individual Character objects at age 4-8.
///   4. TALENT MATERIALIZATION — pending talents that have reached their materialization
///      age this year spawn as real Character objects (joining LivingCharacters).
///
/// What it does NOT do:
///   • Track individual mortals — they're just counts.
///   • Marriages between mortals — births happen statistically off fertile-women estimate.
///   • Plague — that's still in PlagueSystem (which now operates on MortalPop directly).
///   • Hunger deaths from food shortage — handled in NpcEventSystem's hunger pass against
///     MortalPop, not here.
///
/// Determinism: per-clan-per-year seeded RNG, same as the rest of the sim.
/// </summary>
public sealed class BatchedDemographicsSystem : ISimulationSystem, ITimedSystem
{
    public bool RunDuringWarmup => false;
    public string PerfPrefix => "demo";
    public Dictionary<string, double> PhaseTimingsMs { get; } = new();

    private readonly int _seed;
    private readonly NameGenerator _names;
    private int _lastYearProcessed = int.MinValue;

    // ── Demographic constants ──

    /// <summary>Base births per fertile woman per year. Calibrated to roughly match the old
    /// per-character pregnancy rate (BasePregnancyChance 0.30 × ~10 fertile years per woman ≈
    /// 3 children expected over fertile lifetime). Annualized: 3 / 27y fertile span ≈ 0.11/yr.</summary>
    public const double BaseBirthsPerFertileWomanPerYear = 0.11;

    /// <summary>Elder bracket annual death rate. Mortal lifespan averages ~70; Elder bracket
    /// is 60+, so mean Elder-bracket lifespan is ~10y → 1/10 die each year. This is the
    /// "old age" mortality on the abstract pop, replacing per-character NaturalDeathAge checks.</summary>
    public const double ElderAnnualDeathRate = 0.10;

    /// <summary>House branches with this many or fewer living cultivators enter aggressive
    /// "ghost-clan" recruitment (accept any Earth+ birth) EARLY — before the line hits zero — so
    /// replacements are queued in time to materialize (4–8y lead) and the cadet line survives.</summary>
    public const int BranchRebuildCultivatorFloor = 5;

    /// <summary>Talent tier baseline probabilities for new births. These match the existing
    /// worldgen/birth talent distribution (NpcEventSystem.InheritTalent baseline roll).
    /// Earth+ births materialize as Character objects at age 4-8; Mortal stays in the pop.</summary>
    private static readonly (TalentTier tier, double cumulative)[] TalentRollTable = new[]
    {
        (TalentTier.Mortal,   0.80),
        (TalentTier.Earth,    0.80 + 0.15),
        (TalentTier.Heaven,   0.80 + 0.15 + 0.035),
        (TalentTier.Immortal, 0.80 + 0.15 + 0.035 + 0.0125),
        (TalentTier.Saint,    0.80 + 0.15 + 0.035 + 0.0125 + 0.002),
        (TalentTier.Divine,   1.00),
    };

    public BatchedDemographicsSystem(int seed = 0)
    {
        _seed = seed;
        _names = new NameGenerator(new Random(HashCode.Combine(seed, 0xBA70E)));
    }

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        if (to.Year == _lastYearProcessed) return;
        _lastYearProcessed = to.Year;

        // Snapshot per-clan + world talent means into 50-year ring buffers BEFORE births run.
        // Each year we recompute the "young generation" mean — average effective talent across
        // QR + Foundation cultivators only. Excluding long-lived Core+ elders matters because
        // they'd otherwise dominate the mean forever (Heaven-tier NS cultivator lives 5000y+
        // and drags clan avg up regardless of what the clan is currently producing).
        //
        // O(N living chars) per year. With the overlay filter keeping the Character pool small
        // (a few thousand), this is cheap. If the filter ever becomes more permissive, this
        // walk would scale with char count, so the system is self-balancing.
        using (PhaseTimingsMs.Measure("talent-mean snapshot", world.PerfEnabled))
        {
            double worldYoungSum = 0;
            int worldYoungCount = 0;
            foreach (var clan in world.Clans.Values)
            {
                if (clan.DissolvedDay.HasValue) continue;
                double clanYoungSum = 0;
                int clanYoungCount = 0;
                foreach (var c in world.CharactersOf(clan.Id))
                {
                    // Young generation = QR or FE — actively cultivating, not yet elite elder.
                    if (c.Realm != EconomySim.Cultivation.CultivationRealm.QiRefining
                        && c.Realm != EconomySim.Cultivation.CultivationRealm.FoundationEstablishment) continue;
                    double et = c.EffectiveTalent();
                    clanYoungSum += et;
                    clanYoungCount++;
                }
                // Push the clan's CURRENT young-gen mean (0 if no young cultivators) into the ring.
                double clanYoungMean = clanYoungCount > 0 ? clanYoungSum / clanYoungCount : 0;
                clan.TalentMeanHistory.Add(clanYoungMean);
                if (clan.TalentMeanHistory.Count > EconomySim.Clans.Clan.TalentHistoryYears)
                    clan.TalentMeanHistory.RemoveAt(0);
                worldYoungSum += clanYoungSum;
                worldYoungCount += clanYoungCount;
            }
            double worldYoungMean = worldYoungCount > 0 ? worldYoungSum / worldYoungCount : 0;
            world.WorldTalentMeanHistory.Add(worldYoungMean);
            if (world.WorldTalentMeanHistory.Count > EconomySim.Clans.Clan.TalentHistoryYears)
                world.WorldTalentMeanHistory.RemoveAt(0);
        }

        using (PhaseTimingsMs.Measure("per-clan tick (age/birth/death/materialize)", world.PerfEnabled))
        {
            foreach (var clan in world.Clans.Values)
            {
                if (clan.DissolvedDay.HasValue) continue;
                var clanRng = new Random(HashCode.Combine(_seed, clan.Id, to.Year, 0xD0EFA1));
                TickClan(world, clan, to, clanRng);
            }
        }
    }

    private void TickClan(GameWorld world, Clan clan, InGameDate today, Random rng)
    {
        // ── PHASE 1: Materialize any pending talents who've reached their spawn age ──
        // Done first so this year's births can later add new entries to PendingTalents without
        // immediately materializing them.
        MaterializePendingTalents(world, clan, today, rng);

        // ── PHASE 2: Age the existing pop forward ──
        clan.MortalPop.AgeOneYear();

        // ── PHASE 3: Elder attrition (old-age deaths) ──
        int elderDeaths = SampleBinomial(clan.MortalPop.Elder, ElderAnnualDeathRate, rng);
        clan.MortalPop.Remove(MortalAgeBracket.Elder, elderDeaths);
        world.CumulativeDeathsOldAge += elderDeaths;
        clan.MortalDeathsOldAge += elderDeaths;

        // ── PHASE 4: Births ──
        int fertileWomen = clan.MortalPop.FertileWomenEstimate;
        if (fertileWomen <= 0) return;

        double sentimentFactor = System.Math.Clamp(clan.Sentiment / 100.0, 0, 1);
        double annualBirthRate = BaseBirthsPerFertileWomanPerYear * sentimentFactor;
        double expectedBirths = fertileWomen * annualBirthRate;
        int actualBirths = SamplePoisson(expectedBirths, rng);

        // Birth-time materialization filter — overlay of clan + world 50y rolling avg talent.
        //
        // Threshold = min(clan 50y avg, world 50y avg × WorldCap)
        //   • Mediocre clan: threshold = its own 50y avg (e.g. ~80). Earth-mid kids pass.
        //   • Average clan: threshold ≈ world avg (~270). Earth-high+ pass.
        //   • Elite clan (avg ~2000+): threshold caps at world × WorldCap, NOT the clan's
        //     own avg — so an elite clan can still recruit Heaven-level kids and doesn't
        //     filter itself to extinction when its high-tier elders die off.
        //
        // The world avg is the stable anchor — single clans' churn barely moves it. The 50y
        // smoothing handles year-to-year noise. Bootstrap (history empty) falls back to the
        // current means; as history accumulates it transitions to the smoothed average.
        const double WorldCapMultiplier = 1.5;
        double worldAvg = world.WorldTalentMean50YearAverage;
        double clanAvg  = clan.TalentMean50YearAverage;
        // Ghost-clan recruitment flag — when set, the loop below accepts ANY Earth+ tier kid
        // regardless of effective-talent value (Mortal-tier still goes to MortalPop). Used for
        // clans trying to rebuild their cultivator line from MortalPop births.
        // ANY clan running low on cultivators (≤ BranchRebuildCultivatorFloor living) rebuilds
        // aggressively — branches, vassals, and independents alike. The head start matters because
        // cultivators take 4–8 years to materialize from a birth, so a clan must queue replacements
        // BEFORE its line hits zero or it dies in the gap. Without this, a clan's 50y talent average
        // stays elevated for ~50y after its last cultivator dies, so the normal threshold would reject
        // its commoners' births during exactly the window it needs to recover.
        bool ghostClanRecruit = clanAvg <= 0;
        if (!ghostClanRecruit)
        {
            int livingCultivators = 0;
            foreach (var m in world.CharactersOf(clan.Id)) if (m.IsAlive) livingCultivators++;
            if (livingCultivators <= BranchRebuildCultivatorFloor) ghostClanRecruit = true;
        }
        double threshold;
        if (ghostClanRecruit)
        {
            threshold = 0;   // unused — Earth+ tier check below short-circuits the comparison
        }
        else
        {
            double cap = worldAvg * WorldCapMultiplier;
            threshold = System.Math.Min(clanAvg, cap);
        }

        // Resolve where this clan's people live NOW — stamped onto each queued talent as its birth
        // location, so it can still materialize there if the clan later loses all its land/members.
        var (homeTile, homeSett) = ResolveClanHome(world, clan);

        for (int i = 0; i < actualBirths; i++)
        {
            world.CumulativeBirths++;

            var tier = RollTalentTier(rng);
            // Roll baseTalent + subTier UP FRONT so we have the full talent picture before
            // the filter check. Cultivation uses EffectiveTalent = baseTalent × TierMultiplier,
            // not raw base — that's what the threshold is measured against.
            int baseTalent = tier == TalentTier.Mortal ? rng.Next(5, 20) : rng.Next(20, 81);
            var subTier = (TalentSubTier)rng.Next(0, 3);
            double effectiveTalent = EconomySim.Cultivation.Talents.Effective(baseTalent, tier, subTier);

            // Ghost-clan recruit path: accept any Earth+ tier kid (Mortal-tier still rejected,
            // they go to MortalPop). Bypasses the threshold check entirely so a clan rebuilding
            // from zero cultivators can recruit every Earth+ birth without being held back by
            // their nonexistent talent stats.
            bool passes = ghostClanRecruit
                ? tier >= TalentTier.Earth
                : effectiveTalent >= threshold;

            if (!passes)
            {
                // Kid's talent is below threshold (or they're Mortal-tier in a ghost clan).
                // They live and die as a mortal; never tracked individually.
                clan.MortalPop.Child += 1;
                continue;
            }

            // Kid is within the clan's normal talent band. Queue as PendingTalent — actual
            // spawn age + deadline are rolled now so the materialization timing is determined.
            int spawnAge = rng.Next(4, 9);  // [4, 8] inclusive
            clan.PendingTalents.Add(new PendingTalent(
                BirthYear: today.Year,
                SpawnAge: spawnAge,
                Tier: tier,
                SubTier: subTier,
                BaseTalent: baseTalent,
                BirthTileId: homeTile,
                BirthSettlementId: homeSett));
        }
    }


    private void MaterializePendingTalents(GameWorld world, Clan clan, InGameDate today, Random rng)
    {
        if (clan.PendingTalents.Count == 0) return;

        // Materialize all pending talents whose (birth + spawn age) <= current year. Removes
        // them from the queue as they spawn. Iterate backward so removals don't invalidate.
        for (int i = clan.PendingTalents.Count - 1; i >= 0; i--)
        {
            var t = clan.PendingTalents[i];
            if (today.Year - t.BirthYear < t.SpawnAge) continue;

            MaterializeTalent(world, clan, t, today, rng);
            clan.PendingTalents.RemoveAt(i);
        }
    }

    /// <summary>
    /// Where this clan's people currently live: owned settlement → owned tile → a settlement where it
    /// has mortal residents (landless clans live in other clans' settlements) → a living member's tile.
    /// Returns (-1, null) only if the clan has no land, no resident mortals anywhere, and no members.
    /// </summary>
    private static (int tileId, int? settlementId) ResolveClanHome(GameWorld world, Clan clan)
    {
        int mortalTileId = -1; int? mortalSettId = null;
        int regionTileId = -1; int? regionSettId = null;   // any settlement in the clan's remembered home region
        foreach (var (settId, sett) in world.Settlements)
        {
            if (sett.OwnerClanId == clan.Id)
                return (sett.TileId, settId);                 // owned settlement wins
            if (mortalTileId < 0 && sett.MortalPopByClan.TryGetValue(clan.Id, out var mp) && mp.Total > 0)
            {
                mortalTileId = sett.TileId;
                mortalSettId = settId;
            }
            if (regionTileId < 0 && clan.HomeRegionId >= 0
                && world.Tiles.TryGetValue(sett.TileId, out var st) && st.RegionId == clan.HomeRegionId)
            {
                regionTileId = sett.TileId;
                regionSettId = settId;
            }
        }
        if (clan.OwnedTileIds.Count > 0)
            return (clan.OwnedTileIds.First(), null);
        if (mortalTileId >= 0)
            return (mortalTileId, mortalSettId);
        foreach (var m in world.CharactersOf(clan.Id))
            if (m.IsAlive && m.LocationTileId >= 0) return (m.LocationTileId, m.LocationSettlementId);
        // Pure abstract-mortal line (no land, no resident settlement, no living member): anchor it to a
        // settlement in its remembered home region so it can still raise cultivators instead of dying off.
        if (regionTileId >= 0)
            return (regionTileId, regionSettId);
        return (-1, null);
    }

    private void MaterializeTalent(GameWorld world, Clan clan, PendingTalent t, InGameDate today, Random rng)
    {
        // Find a location for the new cultivator. Prefer where the clan's people live NOW (owned
        // settlement → owned tile → a settlement where it has mortal residents → a living member) so
        // the new cultivator STAYS with the clan. If the clan has since lost everything, fall back to
        // the talent's stamped BIRTH location so a collapsing line can still raise its last cultivator
        // at its birthplace instead of being thrown away.
        var (tileId, settlementId) = ResolveClanHome(world, clan);
        if (tileId < 0 && t.BirthTileId >= 0 && world.Tiles.ContainsKey(t.BirthTileId))
        {
            tileId = t.BirthTileId;
            settlementId = t.BirthSettlementId;
        }
        if (tileId < 0)
        {
            // Truly nowhere — no current home and no valid birthplace. Drop (should be rare now).
            world.CumulativeTalentsDroppedNoLand++;
            var b = MortalPop.BracketForAge(t.SpawnAge);
            clan.MortalPop.Add(b);
            return;
        }

        var gender = rng.Next(2) == 0 ? Gender.Male : Gender.Female;
        // Compute precise birth date: SpawnAge years before today (with the birth-day
        // tracker zeroing out month/day fluctuation — talent kids share a sim-birthday).
        var birthDate = new InGameDate(today.Year - t.SpawnAge, today.Month, today.Day);

        var c = new Character(world.NewCharacterId(), _names.Given(gender), clan.SurName, gender, birthDate)
        {
            AffiliationClanId = clan.Id,
            LocationTileId = tileId,
            LocationSettlementId = settlementId,
            Age = t.SpawnAge,
            Role = "Talent",
            TalentTier = t.Tier,
            TalentSubTier = t.SubTier,
            BaseTalent = t.BaseTalent,
            // Random affinity at materialization (no individual parents to inherit from in the
            // abstract-mortals model). Future: pull from clan's average affinity if we track it.
        };
        world.CumulativeCultivatorsMaterialized++;   // DIAGNOSTIC: a talent that BECAME a cultivator

        // Stat baselines — same as BirthChild's defaults.
        int baseMaxVitality = rng.Next(90, 111);
        int baseMaxHealth = rng.Next(90, 111);
        c.RecomputeMaxStats(baseMaxVitality, baseMaxHealth, baseMaxMood: 100);
        c.Vitality = c.MaxVitality;
        c.Health = c.MaxHealth;
        c.Mood = c.MaxMood;
        c.NaturalDeathAge = rng.Next(50, 71);
        c.NextMarriageCheckDay = today.TotalDays + InGameDate.DaysPerYear * (18 - t.SpawnAge) + rng.Next(0, 360);
        // Voiding deadline: they spawn at age 4-8 already, so give them 10-20y from NOW to
        // break through to Qi Refining. Otherwise they revert to MortalPop as adults.
        c.TalentDeadlineYear = today.Year + rng.Next(10, 21);
        // Anchor realm-duration tracking from materialization year — they enter Mortal realm
        // here and any future advance OUT will compute duration from this point.
        c.RealmEnteredYear = today.Year;

        world.RegisterLiving(c);

        // Talent-discovery narrative events MUTED — with hundreds of thousands of materializations
        // per long sim (especially in talent-factory clans like Zhou at Shangrao producing
        // multiple Saint+ kids per year), these flooded the world_map narrative log + bloated
        // events.bin.gz without adding meaningful story value. Per-clan talent history is still
        // available in report.json. If we want a richer narrative log later, throttle by:
        //   • Tier (only Heaven+ or only Divine)
        //   • Frequency (one per clan per N years max)
        //   • Significance (first-ever of a tier, dynasty firsts, etc.)
    }

    // ── Helpers ──

    private static TalentTier RollTalentTier(Random rng)
    {
        double roll = rng.NextDouble();
        foreach (var (tier, cum) in TalentRollTable)
        {
            if (roll < cum) return tier;
        }
        return TalentTier.Mortal;
    }

    /// <summary>Poisson sample by inverse-transform. For expectations under ~10 this is fast
    /// enough; for larger values we'd want a normal approximation but at clan-level we expect
    /// 0-5 births/year for most clans.</summary>
    private static int SamplePoisson(double lambda, Random rng)
    {
        if (lambda <= 0) return 0;
        if (lambda > 20)
        {
            // Normal approximation for large lambda.
            double u1 = rng.NextDouble();
            double u2 = rng.NextDouble();
            double z = System.Math.Sqrt(-2 * System.Math.Log(System.Math.Max(1e-12, u1))) * System.Math.Cos(2 * System.Math.PI * u2);
            double sample = lambda + System.Math.Sqrt(lambda) * z;
            return System.Math.Max(0, (int)System.Math.Round(sample));
        }
        double L = System.Math.Exp(-lambda);
        int k = 0;
        double p = 1.0;
        do
        {
            k++;
            p *= rng.NextDouble();
        } while (p > L);
        return k - 1;
    }

    /// <summary>Binomial sample for "N draws, each succeeds with probability p". Fast enough
    /// for small N (used for elder attrition where N is the elder bracket size, often &lt;1000).</summary>
    private static int SampleBinomial(int n, double p, Random rng)
    {
        if (n <= 0 || p <= 0) return 0;
        if (p >= 1) return n;
        // For small n: direct N independent rolls. For large n: normal approximation.
        if (n < 50)
        {
            int hits = 0;
            for (int i = 0; i < n; i++)
            {
                if (rng.NextDouble() < p) hits++;
            }
            return hits;
        }
        double mean = n * p;
        double variance = n * p * (1 - p);
        double u1 = rng.NextDouble();
        double u2 = rng.NextDouble();
        double z = System.Math.Sqrt(-2 * System.Math.Log(System.Math.Max(1e-12, u1))) * System.Math.Cos(2 * System.Math.PI * u2);
        double sample = mean + System.Math.Sqrt(variance) * z;
        return System.Math.Clamp((int)System.Math.Round(sample), 0, n);
    }
}

/// <summary>
/// A talent child rolled at a batched birth, waiting to materialize as a Character object
/// when they reach their spawn age (4-8). Stored on the parent clan in
/// Clan.PendingTalents — processed annually by BatchedDemographicsSystem.
/// </summary>
public readonly record struct PendingTalent(
    int BirthYear,
    int SpawnAge,
    TalentTier Tier,
    TalentSubTier SubTier,
    int BaseTalent,
    // Where the clan's people lived at this talent's BIRTH. Used as the materialization location
    // fallback if the clan has since lost all land/members — so a collapsing line can still raise
    // its last cultivator at its birthplace instead of throwing the talent away. (-1 = unknown.)
    int BirthTileId = -1,
    int? BirthSettlementId = null);
