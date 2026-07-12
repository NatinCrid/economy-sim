using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Annual cultivation tick. Per clan: gathers cultivators (Mortal+ talent), distributes spirit
/// herbs, applies talent-scaled progress, advances substages, runs realm-breakthrough trib at
/// Peak (Core+ only), and fires a periodic "heavenly tribulation" every 100 years on every
/// Core+ cultivator. The two tribulation systems together cull the upper realms so cultivators
/// don't pile up indefinitely.
///
/// Realm breakthrough tribulation (at Peak, Core→Nascent and above):
///   roll outcome from (Success, Nothing, Death) table per realm transition. Below Core, breakthroughs
///   are automatic — Mortal/QR/Foundation don't have tribulations.
///
/// Periodic heavenly tribulation (every 100 years of age, Core+ only):
///   straight death roll based on talent tier — the higher your spiritual root, the more the
///   heavens spare you. Earth=40%, Heaven=30%, Imm=10%, Saint=5%, Divine=0.1%.
/// </summary>
public sealed class CultivationSystem : ISimulationSystem, ITimedSystem
{
    public string PerfPrefix => "cult";

    private readonly int _seed;
    private int _lastTickedYear = int.MinValue;

    /// <summary>Skip warmup so the pre-game world doesn't start with random cultivation advances
    /// before the player is even in the world.</summary>
    public bool RunDuringWarmup => false;

    /// <summary>Talent-tier threshold to participate in cultivation. Below this, the character
    /// has no spiritual root and progress is unattainable regardless of resources. Mundane is
    /// the only locked-out tier — Mortal and above can cultivate. There is NO hard tier
    /// ceiling: <see cref="RealmEffects.MaxRealmForTier"/> is the "natural" cap a tier reaches
    /// without overreaching, but any cultivator can attempt any breakthrough — the tribulation
    /// table's talent-tier shift handles the soft ceiling via skewed death/success odds.</summary>
    public const TalentTier MinCultivationTalent = TalentTier.Mortal;

    /// <summary>Spirit herbs aimed per cultivator per year. Each herb = +2 progress —
    /// spirit herbs are a modest catalyst, not a magnitude-shift. Talent should drive
    /// cultivation pace; herbs just help low-tier chars not stagnate completely. With
    /// 12 herbs/year × +2 = 24 progress/year contribution, compared to passive of
    /// effectiveTalent × 0.06 (range: ~2/year for Mortal up to 480/year for Divine),
    /// herbs dominate only for low-tier chars — high talent stays decisive.</summary>
    public const int HerbsPerCultivatorPerYear = 12;
    public const int ProgressPerHerb = 2;
    /// <summary>Mystical Herb progress rate — 5× Spirit Herb. Rare drop from idle cultivator
    /// foraging; ProgressPerMysticalHerb=10 makes them a serious cultivation boost when kept,
    /// AND a serious silver source when sold (BasePrice 1500 = 10× Spirit Herb price).</summary>
    public const int ProgressPerMysticalHerb = 10;
    /// <summary>Passive yearly progress multiplier on EffectiveTalent. Talent 150 (Earth) yields
    /// ~9 passive progress/year; talent 500 (Heaven) yields ~30/year.</summary>
    public const double PassiveProgressPerTalent = 0.06;
    /// <summary>Substage size in progress points — scales DRAMATICALLY by realm. Together with
    /// the per-realm tribulation difficulty table, this shapes the population pyramid: low
    /// realms are quick (most chars zip through Mortal/QR), the wall steepens at Core+, and
    /// Immortal/TI/DaoLord are an XP cliff. A 70/yr Earth-talent char takes 121y to clear Core;
    /// a 540/yr Divine takes 740k years to clear Immortal (vs 250k lifespan there). Combined
    /// with tribulation death rolls (Earth attempting NS→SS: 21%/29% success/death), this is
    /// what creates the SOFT talent ceiling — most low-tier chars die attempting overreach,
    /// the rare survivor is a legendary outlier ("trash who became a god").</summary>
    public static int SubstageSizeFor(CultivationRealm r) => r switch
    {
        // Tuned for steep funnel — target lifetime conversion rates per gate (per user spec):
        //   Mortal → QR: ~1 in 10 (10% pass)
        //   QR → FE: ~1 in 300 (0.33% pass)   — MAJOR bottleneck
        //   FE → CF: ~1 in 100 (1% pass)
        //   CF → NS: ~1 in 500 (0.2% pass)
        //   NS → SS: ~1 in 1000 (0.1% pass)
        // Substage size + tribulation odds work together: bigger substage = more time +
        // more attempts; harsher tribulation = more death per attempt. Combined, very few
        // chars pass each gate within their realm's lifespan.
        CultivationRealm.Mortal => 25,
        CultivationRealm.QiRefining => 4_000,
        CultivationRealm.FoundationEstablishment => 8_000,
        CultivationRealm.CoreFormation => 25_000,
        CultivationRealm.NascentSoul => 60_000,
        CultivationRealm.SpiritSevering => 200_000,
        CultivationRealm.DaoSeeking => 5_000_000,
        CultivationRealm.ImmortalAscension => 100_000_000,
        CultivationRealm.TrueImmortal => 2_000_000_000,
        CultivationRealm.DaoLord => int.MaxValue / 4,
        _ => 100,
    };

    /// <summary>Realm cap. Set to DaoLord (top realm) so advancement is open-ended for the
    /// extended sim. Cultivators with enough talent + herbs + time can climb the whole ladder.</summary>
    public const CultivationRealm SliceRealmCap = CultivationRealm.DaoLord;

    public Dictionary<string, double> PhaseTimingsMs { get; } = new();

    public CultivationSystem(int seed = 0)
    {
        _seed = seed == 0 ? Environment.TickCount : seed;
    }

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        if (to.Year <= _lastTickedYear) return;
        if (_lastTickedYear == int.MinValue) { _lastTickedYear = to.Year; return; }
        int yearsElapsed = to.Year - _lastTickedYear;
        _lastTickedYear = to.Year;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        // Buffer tribulation deaths instead of calling CharacterDeath.Process inline. Deaths
        // mutate world.Characters + per-clan IndexedLists, which a concurrently-running system
        // (e.g. BusinessSystem when grouped) would race on. Applying them sequentially after
        // the year tick keeps the parallel section read-only on those world indices.
        var pendingDeaths = new List<Character>();
        for (int y = 0; y < yearsElapsed; y++)
            TickYear(world, to, to.Year - yearsElapsed + 1 + y, pendingDeaths);
        // Apply queued deaths now (single-threaded — safe to mutate world.Characters).
        foreach (var c in pendingDeaths) CharacterDeath.Process(world, c);

        sw.Stop();
        PhaseTimingsMs["Cultivation annual tick"] =
            PhaseTimingsMs.GetValueOrDefault("Cultivation annual tick") + sw.Elapsed.TotalMilliseconds;
    }

    private void TickYear(GameWorld world, InGameDate today, int yearKey, List<Character> pendingDeaths)
    {
        // NOTE: tried parallelizing across clans, hit cross-clan mutation races in
        // PlayerActions.ClearJobAssignment (cultivator promoted to NS+ resigns from a business
        // potentially owned by ANOTHER clan — List<int>.Remove on a shared list). A clean
        // parallelization needs a deferred-mutation buffer for all the "cross-clan side effects"
        // of a breakthrough: job clear, region breakthrough set, etc. Left sequential for now.
        foreach (var clan in world.Clans.Values)
        {
            if (clan.DissolvedDay.HasValue) continue;

            // ── Build cultivator list + auto-assign Qi path to fresh eligibles ──
            List<Character>? cultivators = null;
            foreach (var c in world.CharactersOf(clan.Id))
            {
                // Cultivation starts at age 8 — kids with awakened spirit roots begin training
                // immediately. Used to gate on Adult (18+), but TalentDeadlineYear is set 10-20y
                // from materialization (age 4-8), so an Adult-only gate was voiding many Earth+
                // kids BEFORE they ever got a chance to cultivate. Age 8 matches typical xianxia
                // pacing (child prodigy disciples) and gives kids ~6-20y of cultivation window
                // before their deadline.
                if (c.Age < 8) continue;
                if (c.TalentTier < MinCultivationTalent) continue;
                if (c.PrimaryPath == CultivationPath.None) c.PrimaryPath = CultivationPath.Qi;
                (cultivators ??= new()).Add(c);
            }
            if (cultivators is null) continue;

            // ── Herb distribution: talent-priority ──
            // Total demand is still cultivators × HerbsPerCultivatorPerYear (so big clans
            // consume more herbs), but the DISTRIBUTION is by talent rank: the most
            // talented cultivators eat their full ration first; what's left trickles down
            // to lower-talent cultivators in order. When supply runs out, the rest get
            // nothing this year (their passive progress still applies — they just don't
            // get the herb burst). Concentrates limited herb supply on the bloodline's
            // best, which is how a clan with weak overall talent can still produce a
            // breakthrough by giving everything to their one promising youngster.
            // Two herb stockpiles: Mystical (rare, +10/herb) consumed FIRST by top talents,
            // Spirit Herb (common, +2/herb) backfills remainder. Each cultivator's per-year
            // ration is HerbsPerCultivatorPerYear units total — they prefer Mystical when
            // available, then Spirit.
            int mysticalAvail = clan.TotalOf(world.Core.MysticalHerb);
            int spiritAvail = clan.TotalOf(world.Core.SpiritHerb);
            int herbsDesired = cultivators.Count * HerbsPerCultivatorPerYear;
            int mysticalToUse = Math.Min(mysticalAvail, herbsDesired);
            int spiritToUse = Math.Min(spiritAvail, herbsDesired - mysticalToUse);
            if (mysticalToUse > 0) clan.TryConsumeAggregate(world.Core.MysticalHerb, mysticalToUse);
            if (spiritToUse > 0) clan.TryConsumeAggregate(world.Core.SpiritHerb, spiritToUse);
            int totalHerbsToUse = mysticalToUse + spiritToUse;

            // Only sort when there's actual scarcity. If the clan has enough herbs to give
            // every cultivator a full ration, distribution order is irrelevant and the
            // O(n·log n) sort would be wasted work. This is the common case for wealthy
            // clans sitting on huge herb stockpiles.
            if (totalHerbsToUse < herbsDesired)
                cultivators.Sort((a, b) => b.EffectiveTalent().CompareTo(a.EffectiveTalent()));

            int mysticalRemaining = mysticalToUse;
            int spiritRemaining = spiritToUse;

            var rng = new Random(HashCode.Combine(_seed, clan.Id, yearKey));

            for (int i = 0; i < cultivators.Count; i++)
            {
                var c = cultivators[i];
                // Each cultivator gets up to HerbsPerCultivatorPerYear units. Pull Mystical
                // first (top-talent priority — best herbs go to the best chars), then Spirit
                // for the rest. Each herb type contributes its own ProgressPerHerb rate.
                int ration = HerbsPerCultivatorPerYear;
                int mysticalShare = Math.Min(ration, mysticalRemaining);
                mysticalRemaining -= mysticalShare; ration -= mysticalShare;
                int spiritShare = Math.Min(ration, spiritRemaining);
                spiritRemaining -= spiritShare;
                double eff = c.EffectiveTalent();
                int passiveYearly = (int)(eff * PassiveProgressPerTalent);
                int herbBurst = mysticalShare * ProgressPerMysticalHerb + spiritShare * ProgressPerHerb;
                c.RealmProgress += passiveYearly + herbBurst;
                AdvanceSubstages(c, world, rng, today, pendingDeaths);
                // Death may be queued (concurrent-safe path). Stop processing this cultivator.
                if (c.DeathDate is not null) continue;

                // Periodic heavenly tribulation — fires the year a Core+ cultivator's age
                // crosses a multiple of 100 (age 100, 200, 300, ...). Pure death roll, no
                // benefit for surviving. Talent tier sets the survival odds.
                // First-3-tribs debuff: heavens go easy on young cultivators. The age-100/200/300
                // tribs hit at 25%/50%/75% strength; from age 400 onward they're full strength.
                // Without this every Heaven-tier NS dies before age 300 instead of growing into
                // a centuries-old elder.
                if (c.Realm >= CultivationRealm.CoreFormation && c.Age >= 100 && c.Age % 100 == 0)
                {
                    int tribIndex = c.Age / 100;
                    double earlyMult = tribIndex switch
                    {
                        1 => 0.25,
                        2 => 0.50,
                        3 => 0.75,
                        _ => 1.00,
                    };
                    if (rng.NextDouble() < HeavenlyTribDeathChance(c.TalentTier) * earlyMult)
                    {
                        c.DeathDate = today;
                        c.DeathCause = DeathCause.Tribulation;
                        world.LogEvent($"{c.FullName} ({c.Realm}) was struck down by the heavenly tribulation at age {c.Age}.");
                        pendingDeaths.Add(c);   // applied sequentially after parallel tick
                    }
                }

                // ── ASCENSION ── High-realm cultivators eventually TRANSCEND out of the mortal world.
                // This is the exit that bounds immortal accumulation — the root of the late-game count
                // crawl + heap growth (immortals otherwise never leave). Realm-scaled: the higher the
                // realm, the closer to transcendence. Reuses the removal path (they leave the sim); the
                // clan succeeds the vacated seat as with any death (ClanRoleSystem, next pass).
                // Independent of the tribulation roll above — guard against a double-remove.
                // TUNABLE: raise the rates / extend AscensionChance down to Core/Foundation to flatten
                // the count harder (that's a cultivation-balance dial — defaults stay conservative).
                if (c.DeathDate is null && c.Realm >= CultivationRealm.NascentSoul
                    && rng.NextDouble() < AscensionChance(c.Realm))
                {
                    c.DeathDate = today;
                    c.DeathCause = DeathCause.Ascension;
                    world.LogEvent($"{c.FullName} ({c.Realm}) ascended beyond the mortal world at age {c.Age}, leaving their clan behind.");
                    pendingDeaths.Add(c);
                    AscensionsThisRun++;
                }
            }
        }
    }

    /// <summary>Annual chance a cultivator transcends (ascends out of the sim), by realm. Higher realm
    /// = closer to transcendence. 0 below NascentSoul (those are bounded by mortal-ish lifespans + the
    /// Core+ heavenly tribulation). Conservative defaults — tune up / extend downward to flatten the
    /// tracked-cultivator count harder. (Balance dial: this reshapes the upper cultivation pyramid.)</summary>
    private static double AscensionChance(CultivationRealm r) => r switch
    {
        CultivationRealm.NascentSoul => 0.003,        // ~0.3%/yr — rare; centuries-old elders persist
        CultivationRealm.SpiritSevering => 0.006,
        CultivationRealm.DaoSeeking => 0.012,
        CultivationRealm.ImmortalAscension => 0.025,
        CultivationRealm.TrueImmortal => 0.05,
        CultivationRealm.DaoLord => 0.10,             // ~10%/yr — the peak rarely lingers long
        _ => 0.0,
    };

    /// <summary>Cumulative ascensions this run (diagnostic).</summary>
    public static int AscensionsThisRun;

    private static void AdvanceSubstages(Character c, GameWorld world, Random rng, InGameDate today, List<Character> pendingDeaths)
    {
        // Each iteration consumes one substage worth of progress. At Peak with full progress:
        //   - Below Core Formation: auto-advance, no tribulation.
        //   - Core Formation and above: roll the realm-breakthrough tribulation outcome table
        //     (Success / Nothing / Death) — see RealmTribulation().
        //
        // SOFT CEILING — there's no hard talent-tier cap. Any cultivator can theoretically
        // attempt any realm; the tribulation table (RealmTribulation) does the gatekeeping
        // via talent-tier success/death shifts. An Earth-talent attempting NS→SS has
        // 21%/29% success/death — they CAN succeed, but most die trying. That natural
        // attrition IS the soft ceiling. Removing the previous hard-cap restores the
        // "trash-who-became-god" xianxia trope.
        //
        // SliceRealmCap stays as a final safety stop (set to DaoLord = top realm, so it
        // never actually triggers in normal play — only there to prevent runaway loops if
        // someone adds a tier above DaoLord later).
        while (true)
        {
            int substageSize = SubstageSizeFor(c.Realm);
            if (c.RealmProgress < substageSize) break;
            if (c.SubStage < CultivationSubStage.Peak)
            {
                c.SubStage++;
                c.RealmProgress -= substageSize;
                continue;
            }
            // At Peak. Only stop here if we're at the absolute top realm.
            if (c.Realm >= SliceRealmCap)
            {
                c.RealmProgress = substageSize;
                break;
            }
            // Mortal → QR: still auto-advance. Awakening one's spiritual roots is the FIRST
            // step on the cultivation path — narratively a moment of inspiration, not a
            // life-or-death trial. Tribulations only begin once the cultivator is committing
            // to a realm transition with real stakes.
            if (c.Realm < CultivationRealm.QiRefining)
            {
                AdvanceRealm(c, world);
                break;
            }
            // QR/Foundation/Core+ → realm breakthrough tribulation with outcome table. Adding
            // tribulation at the lower realms (QR→Foundation, Foundation→Core) creates real
            // attrition at the early steps — was missing before, which is why the cultivation
            // pyramid was inverted (more Core/Nascent cultivators than QR/Foundation, since
            // QR was a leaky bucket with chars auto-advancing out and nothing replacing them).
            var outcome = RealmTribulation(c, rng);
            if (outcome == TribulationOutcome.Success)
            {
                AdvanceRealm(c, world);
            }
            else if (outcome == TribulationOutcome.Death)
            {
                c.DeathDate = today;
                c.DeathCause = DeathCause.Tribulation;
                world.LogEvent($"{c.FullName} perished attempting to break through from {c.Realm} Peak.");
                pendingDeaths.Add(c);   // applied sequentially after parallel tick
                // Virtue drift: heaven punished overreach. Clan's Lust gets humbled.
                if (c.AffiliationClanId is int tcid && world.Clans.TryGetValue(tcid, out var tclan))
                    SinDrift.OnTribulationFailure(tclan);
            }
            else // Nothing — failed attempt; qi disperses + heavens grow impatient.
                 // Char keeps Peak substage but loses all breakthrough qi (must re-accumulate)
                 // AND records the failed attempt — each retry at this realm adds +5% death
                 // chance to the next tribulation roll. By attempt 6+ even good talents face
                 // serious death odds; by attempt 12+ basically everyone dies.
            {
                c.RealmProgress = 0;
                c.FailedTribulationAttempts++;
            }
            break;
        }
    }

    private static void AdvanceRealm(Character c, GameWorld world)
    {
        // Diagnostic: record how long this char sat at the realm they're leaving. RealmEnteredYear
        // was set on materialization (Mortal) or at the last advance. With World.CurrentYear not
        // directly accessible here, we use the char's birthdate + age as a proxy for "now" —
        // current age - (RealmEnteredYear - BirthYear) = years spent at the realm.
        var prevRealm = c.Realm;
        int nowYear = c.BirthDate.Year + c.Age;
        int yearsAtRealm = nowYear - c.RealmEnteredYear;
        if (yearsAtRealm >= 0)
        {
            world.RealmDurationSumYears[prevRealm] = world.RealmDurationSumYears.GetValueOrDefault(prevRealm) + yearsAtRealm;
            world.RealmAdvancesFromCount[prevRealm] = world.RealmAdvancesFromCount.GetValueOrDefault(prevRealm) + 1;
        }

        var newRealm = (CultivationRealm)((int)c.Realm + 1);
        c.Realm = newRealm;
        c.RealmEnteredYear = nowYear;
        c.SubStage = CultivationSubStage.Early;
        c.RealmProgress = 0;
        // War-roster chokepoint: move this character between realm buckets (and into the roster
        // when crossing into Foundation). Safe because TickYear is single-threaded (see its note).
        world.OnCharacterRealmChanged(c, prevRealm);
        // New realm = new attempt gauge. The heavens forgive past overreach now that the
        // ascension succeeded — old failed attempts at the lower realm no longer count.
        c.FailedTribulationAttempts = 0;
        int newLifespan = RealmEffects.LifespanByRealm(newRealm);
        if (newLifespan > c.NaturalDeathAge) c.NaturalDeathAge = newLifespan;
        int newMaxVit = 100 + RealmEffects.MaxVitalityBonus(newRealm);
        int newMaxHp = 100 + RealmEffects.MaxHealthBonus(newRealm);
        c.MaxVitality = Math.Max(c.MaxVitality, newMaxVit);
        c.MaxHealth = Math.Max(c.MaxHealth, newMaxHp);
        c.Vitality = c.MaxVitality;
        c.Health = c.MaxHealth;
        // Crossing the Nascent Soul threshold = beyond mortal toil. Resign any worker/manager/
        // governor post — assignments are gated to < NascentSoul going forward, so we mirror
        // that for chars who advance INTO it while currently holding a position.
        if (newRealm >= CultivationRealm.NascentSoul && c.Job.Kind != JobKind.Idle)
            PlayerActions.ClearJobAssignment(world, c);
        // Sin drift: clan reinforces Lust (drive for power) + Pride (we're ascending).
        if (c.AffiliationClanId is int cid && world.Clans.TryGetValue(cid, out var clan))
        {
            SinDrift.OnRealmBreakthrough(clan, (int)newRealm);
            // Record FE/Core/NS breakthroughs per region so ClanDiplomacySystem can fire
            // the "neighbor breakthrough → +1 Envy" event on regional rivals at annual pass.
            // Above NS is too rare to be the "showy" envy-trigger band.
            if (newRealm >= CultivationRealm.FoundationEstablishment
                && newRealm <= CultivationRealm.NascentSoul
                && world.Tiles.TryGetValue(c.LocationTileId, out var btile))
            {
                int rid = btile.RegionId;
                // Lock-protected: CultivationSystem.TickYear now parallelizes across clans, so
                // two threads in the same region can race here. ClanDiplomacySystem reads this
                // map at year-end (single-threaded), so we only need to guard the write side.
                lock (world.BreakthroughRegionsThisYear)
                {
                    if (!world.BreakthroughRegionsThisYear.TryGetValue(rid, out var set))
                        world.BreakthroughRegionsThisYear[rid] = set = new HashSet<int>();
                    set.Add(cid);
                }
            }
        }
        world.LogEvent($"{c.FullName} broke through to {c.Realm} Early!");
    }

    private enum TribulationOutcome { Success, Nothing, Death }

    /// <summary>Realm-breakthrough tribulation outcome (Core→Nascent and above). Base
    /// probabilities are read from a per-realm table; talent tier shifts success up and death
    /// down. Whatever's left is "Nothing happened" — char stays at Peak and tries again next
    /// year.</summary>
    private static TribulationOutcome RealmTribulation(Character c, Random rng)
    {
        // Per-retry death penalty — each failed attempt at this realm adds +5% death chance.
        // Combined with the qi-reset on Nothing (cultivator must re-accumulate the substage
        // worth of progress before retrying), this caps real-world retry count: an Earth
        // attempting NS→SS gets ~20 attempts in their lifespan; by attempt 12 the death
        // rate hits 89%. Most Earth-talents in over-reach die at attempt 3-5, not 20.
        // Reset to 0 in AdvanceRealm when the breakthrough succeeds (new realm = new gauge).
        int retryDeathBonus = c.FailedTribulationAttempts * 5;

        // base (success %, death %) per realm transition (current realm → realm+1)
        // Tuned for ~1 in 300 QR→FE, 1 in 100 FE→CF, 1 in 500 CF→NS, 1 in 1000 NS→SS
        // lifetime conversion rates. Combined with bigger substages (re-accumulation after
        // Nothing) and the retry-death scaling (+5%/failed attempt), most cultivators die
        // at their natural ceiling realm without ever clearing the gate above.
        (int baseSuccess, int baseDeath) = c.Realm switch
        {
            // QR → Foundation: MAJOR bottleneck. Was 60/5 → 20/15 → 15/20. Even harsher
            // death rate to kill more at QR before they pass; targeting 10× more QR-stuck
            // chars than FE-stuck. With QR substage 2000, attempts come 27y+ apart, so
            // total attempts in 120y QR lifespan is ~3-4. At 15% success / 20% death per
            // attempt + retry-death scaling, most die at QR.
            CultivationRealm.QiRefining        => (15, 20),
            // Foundation → Core: was 40/10, now 30/15. Significant attrition.
            CultivationRealm.FoundationEstablishment => (30, 15),
            // Core → Nascent: was 20/20, now 12/25 (heavy death — overreaching mortals/Earth
            // attempting NS get crushed).
            CultivationRealm.CoreFormation     => (12, 25),
            // Nascent → Spirit Severing: was 20/30, now 10/40.
            CultivationRealm.NascentSoul       => (10, 40),
            // Higher realms — keep current values; nobody reaches them yet in test windows.
            CultivationRealm.SpiritSevering    => (10, 40),
            CultivationRealm.DaoSeeking        => (5,  45),
            CultivationRealm.ImmortalAscension => (3,  50),
            CultivationRealm.TrueImmortal      => (1,  55),
            _                                  => (100, 0),   // shouldn't fire below QR
        };

        // Talent buffs: shift base success UP, base death DOWN. Anything not success-or-death
        // ends up in the "Nothing" bucket, so high-talent chars get a much wider safety net.
        (int sBonus, int dPenalty) = c.TalentTier switch
        {
            TalentTier.Mortal   => (0,  0),
            TalentTier.Earth    => (1,  1),
            TalentTier.Heaven   => (3,  3),
            TalentTier.Immortal => (5,  5),
            TalentTier.Saint    => (10, 15),
            TalentTier.Divine   => (20, 25),
            _                   => (0,  0),
        };

        int success = Math.Clamp(baseSuccess + sBonus, 0, 100);
        int death = Math.Clamp(baseDeath - dPenalty + retryDeathBonus, 0, 100);
        if (success + death > 100) death = 100 - success;  // safety — should never trigger

        int roll = rng.Next(100);
        if (roll < success) return TribulationOutcome.Success;
        if (roll >= 100 - death) return TribulationOutcome.Death;
        return TribulationOutcome.Nothing;
    }

    /// <summary>Periodic heavenly tribulation death chance — fired every 100 years on every
    /// Core+ cultivator. Higher talent = more favored by the heavens.</summary>
    private static double HeavenlyTribDeathChance(TalentTier t) => t switch
    {
        // Mortal-tier reaching Core+ is now possible (soft ceiling) — most will die
        // here at the age-100 trib if they ever made it this far.
        TalentTier.Mortal   => 0.60,
        TalentTier.Earth    => 0.40,
        TalentTier.Heaven   => 0.30,
        TalentTier.Immortal => 0.10,
        TalentTier.Saint    => 0.05,
        TalentTier.Divine   => 0.001,
        _                   => 0.60,
    };
}
