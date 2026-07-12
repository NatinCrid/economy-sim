using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.Economy;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Cultivator banditry. Once per month, aggressive cultivator clans that are short on silver
/// or food may launch a raid against another clan — either intercepting a caravan or storming
/// a settlement. Combat resolves by comparing the realm-weighted strength of attackers vs the
/// owner clan's total strength (defender's advantage). The winner takes loot + leaves bodies.
///
/// Trigger gates (a clan raids in a given month iff all four hold):
///   • RiskTolerance > 1.2 (aggressive personality)
///   • At least one Foundation Establishment or higher cultivator (raiding force)
///   • EITHER silver &lt; 50,000 OR food reserve &lt; 6 months
///   • 30% monthly trigger roll (so even eligible clans don't raid every month)
///
/// Combat: raid_strength &gt; defense_strength → raider wins. No defender threshold — the
/// defender's home-turf advantage is already baked into their location multiplier below.
///
/// Defense formula: defenseStrength = ownerClanStrength × (1 + locationMultiplier).
/// Walls/escorts are a FORCE MULTIPLIER on the owner's own cultivators, not free strength —
/// a defenseless landlord in a max city still gets crushed; a strong cultivator clan
/// defending their fortress fights at multiples of normal effectiveness.
///   • Caravan: +20% per level (max +60% at lv 3)
///   • Village: +20% per level (max +60% at lv 3)
///   • Town:    +50% per level (max +150% at lv 3, i.e. ×2.5)
///   • City:   +100% per level (max +300% at lv 3, i.e. ×4)
///
/// Strength is realm × sub-stage. Within a realm, Mid is 3×, Late is 8×, Peak is 10× the
/// Early baseline. Between realms, each rung is ~30× the previous Peak. See
/// RealmCombatStrength for the full table; max is DaoLord-Peak at 300B, far below long.MaxValue.
/// </summary>
public sealed class BanditrySystem : ISimulationSystem, ITimedSystem
{
    public string PerfPrefix => "banditry";

    private readonly int _seed;
    private int _lastTickedMonthIndex = int.MinValue;
    private readonly Dictionary<int, HashSet<int>> _reachCache = new();

    public bool RunDuringWarmup => false;

    public Dictionary<string, double> PhaseTimingsMs { get; } = new();

    /// <summary>Sum of (Pride + Greed + Wrath) needed to motivate a raid even without
    /// material desperation. Default-sin clans sit at 150 (50+50+50); 180 = ~10 above
    /// baseline per sin, meaning even moderately-aggressive clans pass. Tunable.</summary>
    private const int RaidSinThreshold = 180;

    // ── War-commit recklessness (how bad a fight a clan will still walk into) ──
    // A calm clan needs ~OddsFloorBase perceived parity to attack; rage/pride/envy and a blood
    // grudge lower that floor toward OddsFloorMin, so emotional clans fight wars they know they'll
    // lose (vengeance/honor). This is what creates failed conquests and lets hegemons be challenged.
    /// <summary>Default minimum perceived strength ratio (attacker/defender) needed to commit.</summary>
    private const double OddsFloorBase = 0.90;
    /// <summary>Hard floor — even the most furious clan won't attack below this perceived ratio
    /// (prevents 1-vs-10 absurdities). Tunable.</summary>
    private const double OddsFloorMin = 0.15;
    /// <summary>How far normalized recklessness (Wrath+Pride+Envy)/300 lowers the floor when the
    /// target is not specifically hated (general aggression).</summary>
    private const double AggressionRecklessness = 0.20;
    /// <summary>How far recklessness lowers the floor against a HATED foe — vengeance accepts far
    /// worse odds than mere aggression.</summary>
    private const double VengeanceRecklessness = 0.45;
    /// <summary>Extra floor reduction when this attack's motivating sin is Wrath or Pride (fury/honor).</summary>
    private const double FuryGoalBonus = 0.15;
    /// <summary>Opinion at/below which the raider treats the target as a hated foe for war-commit.</summary>
    private const int GrudgeOpinion = -50;

    /// <summary>Higher bar for conquest — same sum but well above baseline. 240 = avg 80
    /// across the three sins, meaning a clan with serious Wrath/Pride/Greed accumulation.
    /// Pairs with the RT > 1.4 check via OR (either path unlocks conquest desire).</summary>
    private const int ConquestSinThreshold = 240;

    public BanditrySystem(int seed = 0)
    {
        _seed = seed == 0 ? Environment.TickCount : seed;
    }

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        int month = MonthIndex(to);
        if (month == _lastTickedMonthIndex) return;
        if (_lastTickedMonthIndex == int.MinValue) { _lastTickedMonthIndex = month; return; }
        _lastTickedMonthIndex = month;

        // Runs MONTHLY but each clan only attempts once every 3 months — staggered per-clan
        // by clan ID so the world doesn't see a sudden burst of attacks every quarter, while
        // still cutting ~2/3 of the eligibility-scan cost. The per-clan 3-month stagger is
        // applied inside TickOnce (`(raider.Id + monthKey) % 3 == 0`); the trigger rate is
        // tripled to preserve annual attack volume.

        var sw = System.Diagnostics.Stopwatch.StartNew();
        TickOnce(world, to, month);
        sw.Stop();
        PhaseTimingsMs["Banditry monthly tick"] =
            PhaseTimingsMs.GetValueOrDefault("Banditry monthly tick") + sw.Elapsed.TotalMilliseconds;
    }

    private void TickOnce(GameWorld world, InGameDate today, int monthKey)
    {
        var subSw = System.Diagnostics.Stopwatch.StartNew();

        // Battle strength = the clan's WAR MUSTER (elders + Foundation+ disciples), cached on the
        // clan by ClanRoleSystem — NOT every member (clan.CombatStrength). This is the selective-war
        // change (CLAN_STRUCTURE_DESIGN.md Phase 2): the leadership marches, not the whole clan.
        // The defender additionally gets its PATRIARCH on home defense (added in DefenseStrengthCombined).
        var strengthByClan = new Dictionary<int, long>(world.Clans.Count);
        foreach (var clan in world.Clans.Values)
            strengthByClan[clan.Id] = clan.MusterStrength;

        // Cache settlement target list once — settlements owned by SOME clan.
        var ownedSettlements = world.Settlements.Values
            .Where(s => s.OwnerClanId.HasValue)
            .ToList();

        // Cache caravan businesses grouped BY REGION once per tick. AttemptCaravanRaid used to scan
        // ALL world.Businesses (~9k late-game) on EVERY caravan raid to find targets — O(businesses)
        // × (caravan raids), the dominant raidResolution cost. Now each raid iterates only caravans
        // in its reachable regions. Mirrors the ownedSettlements precompute above; built once/tick.
        // Caravans go in caravansByRegion (robbed for cargo); every OTHER business goes in
        // seizableBizByRegion (seized outright by AttemptBusinessSeizure). Built in one pass.
        var caravansByRegion = new Dictionary<int, List<Business>>();
        var seizableBizByRegion = new Dictionary<int, List<Business>>();
        foreach (var b in world.Businesses.Values)
        {
            if (!world.Tiles.TryGetValue(b.LocationTileId, out var bt)) continue;
            var bucket = b.Kind == BusinessKind.Caravan ? caravansByRegion : seizableBizByRegion;
            if (!bucket.TryGetValue(bt.RegionId, out var list))
                bucket[bt.RegionId] = list = new List<Business>();
            list.Add(b);
        }

        // Per-tick memoization of ComputeClanReach: reach is stable within a tick (settlements
        // don't change owner and cultivators don't migrate mid-tick). ComputeClanReach →
        // ComputeCapitalRegion is now O(regions) via the maintained per-clan capital index (no
        // member walk), so this per-tick recompute is cheap AND always fresh.
        _reachCache.Clear();

        PhaseTimingsMs["  Banditry.strengthPrecompute"] = PhaseTimingsMs.GetValueOrDefault("  Banditry.strengthPrecompute") + subSw.Elapsed.TotalMilliseconds;
        subSw.Restart();

        double eligibilityMs = 0;
        double raidMs = 0;
        var stepSw = new System.Diagnostics.Stopwatch();

        foreach (var raider in world.Clans.Values)
        {
            stepSw.Restart();
            if (raider.DissolvedDay.HasValue) { eligibilityMs += stepSw.Elapsed.TotalMilliseconds; continue; }
            // Per-clan 3-month stagger FIRST — cheapest check, kills 2/3 of clans immediately.
            if ((raider.Id + monthKey) % 3 != 0) { eligibilityMs += stepSw.Elapsed.TotalMilliseconds; continue; }

            // CACHED Foundation+ check — was iterating clan members every tick (~180M char
            // reads over a 500y sim). Now O(1) via FoundationPlusCount, refreshed annually.
            if (raider.FoundationPlusCount == 0) { eligibilityMs += stepSw.Elapsed.TotalMilliseconds; continue; }

            // Computed ONCE — was being computed twice (lines 118 + 141 in old code).
            int sinCombo = raider.Pride + raider.Greed + raider.Wrath;
            // Worldgen RT was the only personality gate before sins existed. With sins driving
            // aggression, high sin combo overrides a timid RT roll. Skip only when BOTH say no.
            if (raider.RiskTolerance <= 1.2 && sinCombo < RaidSinThreshold)
            { eligibilityMs += stepSw.Elapsed.TotalMilliseconds; continue; }

            int memberCount = world.CharactersOf(raider.Id).Count;
            if (memberCount == 0) { eligibilityMs += stepSw.Elapsed.TotalMilliseconds; continue; }
            int silver = raider.TotalCash(world.Core.Silver, world.Core.Gold);
            int foodReserve = raider.TotalOf(world.Core.Food);
            int monthlyFood = memberCount;
            // DESPERATION (need silver/food) OR AGGRESSION (sin combo) gates raid.
            bool desperate = silver < 50_000 || foodReserve < monthlyFood * 6;
            bool aggressive = sinCombo >= RaidSinThreshold;
            if (!desperate && !aggressive) { eligibilityMs += stepSw.Elapsed.TotalMilliseconds; continue; }

            var rng = new Random(HashCode.Combine(_seed, raider.Id, monthKey));
            // Monthly attack trigger — sin + RiskTolerance driven, not flat. Old behavior was
            // 30% flat regardless of personality, which made even peaceful clans attack ~3.6×/yr
            // (clans with high Sloth + low Wrath were still trying constantly). New formula:
            //   • Base: 5% (everyone has some baseline temptation)
            //   • Aggressive sins (Wrath + Greed + Envy + Pride) push it UP
            //   • Passive sins (Sloth + Lust + Gluttony) push it DOWN
            //   • RiskTolerance scales the result (timid clans rarely act; bold ones often)
            // Range clamped to [1%, 50%]. Typical average clan ≈ 8-12%; warmonger ≈ 40%;
            // peaceful clan ≈ 1-3%. Total attack volume drops while the variance between
            // personality types becomes a real driver of who attacks whom.
            double aggressiveSinSum = raider.Wrath + raider.Greed + raider.Envy + raider.Pride;
            double passiveSinSum    = raider.Sloth + raider.Lust  + raider.Gluttony;
            double sinDelta = (aggressiveSinSum - passiveSinSum) / 700.0;
            // Now triggered QUARTERLY (4×/year instead of 12×), so the base rate is 3× the
            // original monthly equivalent to preserve attack volume per year. Same overall
            // raid frequency, fewer eligibility scans.
            double quarterlyRate = (0.15 + sinDelta * 3) * raider.RiskTolerance;
            quarterlyRate = Math.Max(0.03, Math.Min(0.75, quarterlyRate));
            if (rng.NextDouble() > quarterlyRate) { eligibilityMs += stepSw.Elapsed.TotalMilliseconds; continue; }

            // Pick the motivating sin for THIS attack, weighted by current aggressive-sin
            // values. A clan with Greed=80, Wrath=20 mostly attacks for loot; a Wrath=80
            // clan mostly attacks in rage. The goal threads through to SinDrift handlers
            // so the discharge targets the actual motivating drive (Greed attack → Greed
            // drains, etc.) instead of generically draining Wrath for every attack.
            SinDrift.AttackGoal goal = SinDrift.PickAttackGoal(raider, rng);

            // Find a destination tile for loot. Prefer owned tile (tile-business clans have one)
            // but fall back to any living member's location tile — merchant-house clans that
            // only run settlement-leased businesses don't own raw land, but their members live
            // somewhere and the clan can stash silver in that tile's inventory.
            int dropTileId = -1;
            if (raider.OwnedTileIds.Count > 0)
            {
                dropTileId = raider.OwnedTileIds.First();
            }
            else
            {
                foreach (var m in world.CharactersOf(raider.Id))
                {
                    if (!m.IsAlive) continue;
                    dropTileId = m.LocationTileId;
                    break;
                }
            }
            if (dropTileId < 0) { eligibilityMs += stepSw.Elapsed.TotalMilliseconds; continue; }

            long raidStrength = strengthByClan.GetValueOrDefault(raider.Id);
            if (raidStrength <= 0) { eligibilityMs += stepSw.Elapsed.TotalMilliseconds; continue; }

            eligibilityMs += stepSw.Elapsed.TotalMilliseconds;
            stepSw.Restart();

            // Three targets: raid/conquer a settlement, SEIZE a non-caravan business outright, or
            // rob a caravan's cargo. Roughly even split (settlement only when reachable ones exist).
            double pick = rng.NextDouble();
            if (ownedSettlements.Count > 0 && pick < 0.34)
                AttemptSettlementRaid(world, raider, raidStrength, strengthByClan, ownedSettlements, dropTileId, rng, today, goal);
            else if (pick < 0.67)
                AttemptBusinessSeizure(world, raider, raidStrength, strengthByClan, seizableBizByRegion, dropTileId, rng, today, goal);
            else
                AttemptCaravanRaid(world, raider, raidStrength, strengthByClan, caravansByRegion, dropTileId, rng, today, goal);

            raidMs += stepSw.Elapsed.TotalMilliseconds;
        }

        PhaseTimingsMs["  Banditry.eligibilityChecks"] = PhaseTimingsMs.GetValueOrDefault("  Banditry.eligibilityChecks") + eligibilityMs;
        PhaseTimingsMs["  Banditry.raidResolution"] = PhaseTimingsMs.GetValueOrDefault("  Banditry.raidResolution") + raidMs;
    }

    /// <summary>Decide between RAID (low-stakes loot grab) and CONQUEST (ownership-changing
    /// siege). Conquest requires both RiskTolerance &gt; 1.4 (extra aggressive) AND raider
    /// strength ≥ 2.5× the siege-weighted defense (with allies at 40%). Otherwise the raider
    /// commits to a regular raid (allies at 10%).</summary>
    private void AttemptSettlementRaid(GameWorld world, Clan raider, long raidStrength,
        Dictionary<int, long> strengthByClan, List<Settlement> ownedSettlements,
        int dropTileId, Random rng, InGameDate today, SinDrift.AttackGoal goal)
    {
        // Bump attempt counter regardless of outcome — diagnostic to distinguish "never tried"
        // from "tried and aborted at target selection" from "tried and lost the fight".
        raider.CumulativeRaidAttempts++;

        // PROXIMITY GATE: raider can only attack settlements in regions where they already
        // hold something, or in regions adjacent to those. Cached per-clan per-tick — reach
        // is stable within a tick (settlements don't change owner, cultivators don't move).
        if (!_reachCache.TryGetValue(raider.Id, out var reach))
        {
            reach = ComputeClanReach(world, raider);
            _reachCache[raider.Id] = reach;
        }
        if (reach.Count == 0) return;   // homeless clan — no reach, no raid

        // Priority-tier target selection (sin-influenced):
        //   1. Enemies — always preferred when available
        //   2. If raider's Envy or Greed is high (>=65), wealthy non-allies are next priority
        //   3. Rivals — clans with opinion <= -25 but not formal enemy
        //   4. Anyone else (non-ally, non-self)
        // Walks ownedSettlements once and buckets by tier; random within highest non-empty bucket.
        // Wealth proxy = settlement's LastYearMarketSilverFlow (already computed for valuations).
        bool prefersWealth = raider.Envy >= 65 || raider.Greed >= 65;
        long wealthThreshold = 0;
        if (prefersWealth)
        {
            // Compute median market flow so "wealthy" means top half of settlements this year.
            var flows = ownedSettlements.Where(s => s.OwnerClanId is int o && o != raider.Id
                                                     && !raider.AlliedClans.Contains(o))
                                         .Select(s => s.LastYearMarketSilverFlow).ToList();
            flows.Sort();
            wealthThreshold = flows.Count > 0 ? flows[flows.Count / 2] : 0;
        }
        List<Settlement>? enemyTargets = null;
        List<Settlement>? wealthyTargets = null;
        List<Settlement>? rivalTargets = null;
        List<Settlement>? otherTargets = null;
        foreach (var cand in ownedSettlements)
        {
            if (cand.OwnerClanId is not int oid || oid == raider.Id) continue;
            if (raider.AlliedClans.Contains(oid)) continue;   // hard ally block
            if (SameHouse(world, raider, oid)) continue;      // intra-house non-aggression
            // Proximity gate: target must be in a region the raider can reach.
            int candRegionId = world.Tiles.TryGetValue(cand.TileId, out var ct) ? ct.RegionId : -1;
            if (candRegionId < 0 || !reach.Contains(candRegionId)) continue;
            if (raider.EnemyClans.Contains(oid))
                (enemyTargets ??= new()).Add(cand);
            else if (prefersWealth && cand.LastYearMarketSilverFlow > wealthThreshold)
                (wealthyTargets ??= new()).Add(cand);
            else if (raider.OpinionFor(oid) <= -25)
                (rivalTargets ??= new()).Add(cand);
            else
                (otherTargets ??= new()).Add(cand);
        }
        Settlement? target =
            enemyTargets is not null   ? enemyTargets[rng.Next(enemyTargets.Count)]   :
            wealthyTargets is not null ? wealthyTargets[rng.Next(wealthyTargets.Count)] :
            rivalTargets is not null   ? rivalTargets[rng.Next(rivalTargets.Count)]   :
            otherTargets is not null   ? otherTargets[rng.Next(otherTargets.Count)]   : null;
        if (target is null) return;

        int ownerId = target.OwnerClanId!.Value;
        if (!world.Clans.TryGetValue(ownerId, out var owner)) return;

        // ── PHASE A COALITION ──
        // Attacker contacts allies → sin/opinion gate decides who joins. Refusers are tracked
        // so we can drop the raider's opinion of them (they snubbed the call to arms).
        // Flat 50% troop contribution on both sides for Phase A.
        long attackStrength = AttackStrengthWithAllies(world, raider, ownerId, strengthByClan,
            allyContribPct: 0.50, out var attackingAllies, out var attackRefusers);
        // Single walk over the defender's allies returns BOTH real strength (with WillJoinBattle
        // filter applied) and worst-case strength (every formal ally counted, used by raider's
        // fog-of-war estimate below). Previously this required two separate walks of the same
        // ally list — DefenseStrengthWithAllies + PerceivedDefenseStrength — late game with
        // 10k+ ally pairs that was duplicated work on every battle.
        long siegeDefense = DefenseStrengthCombined(world, target, ownerId, strengthByClan,
            raider.Id, allyContribPct: 0.50, out var siegeAllies, out var siegeRefusers,
            out long worstCaseDefenseStrength);

        // Apply attacker-side refusal grudge (raider resents allies who said no to the war call).
        ApplyRefusalGrudge(raider, attackRefusers, isDefendCall: false);

        // ── DECISION GATE — fog of war + worst-case defender estimate ──
        // The raider sees:
        //   • Their own coalition strength biased by their Pride/Sloth (sin distortion).
        //   • The defender's strength estimated as WORST CASE — every formal ally of the
        //     defender showing up with wall bonus. The raider has no way to know in advance
        //     which allies will actually march and which will betray (Sloth/Lust-driven
        //     refusals are invisible). Their estimate is then sin-biased by their own
        //     Envy/Pride/Wrath and familiarity.
        //
        // This means: high-Pride clans walk into wars they shouldn't (inflated self). Allies
        // refusing to defend creates dramatic surprise battles ("we expected Sun's coalition
        // but no one came"). Real battle uses true allies — outcome may differ from estimate.
        long perceivedAttack         = PerceivedStrength(raider, raider, attackStrength);
        long perceivedDefense        = PerceivedStrength(raider, owner, worstCaseDefenseStrength);

        // ── COMMIT vs BACK OFF — how bad a fight will this clan still walk into? ──
        // A calm, content clan backs off below ~OddsFloorBase perceived parity (saves its
        // cultivators). But rage, pride and envy breed defiance, and a blood grudge against THIS
        // owner turns it suicidal: clans march into wars they know they'll lose, out of vengeance
        // or honor. That produces failed conquests and lets entrenched hegemons be challenged.
        // (Perception is already sin-biased upstream; this lowers the bar to even attempt.)
        double recklessness = (raider.Wrath + raider.Pride + raider.Envy) / 300.0;   // 0..1
        bool hatesTarget = raider.EnemyClans.Contains(ownerId) || raider.OpinionFor(ownerId) <= GrudgeOpinion;
        double oddsFloor = OddsFloorBase
            - (hatesTarget ? VengeanceRecklessness : AggressionRecklessness) * recklessness
            - (goal == SinDrift.AttackGoal.Wrath || goal == SinDrift.AttackGoal.Pride ? FuryGoalBonus : 0.0);
        oddsFloor = System.Math.Clamp(oddsFloor, OddsFloorMin, OddsFloorBase);
        if (perceivedAttack < perceivedDefense * oddsFloor) return;

        ApplyRefusalGrudge(owner, siegeRefusers, isDefendCall: true);

        // ── BATTLE RESOLUTION — outcome decides raid vs conquest ──
        // Battle plays out with REAL coalition strengths. Conquest happens only if the
        // attacker wins by a decisive margin (≥20% over defense). Otherwise it's a raid
        // (looting, no territory transfer). Defeat = nothing transferred, raider takes losses.
        ResolveBattle(world, raider, owner, target, attackStrength, siegeDefense,
            attackingAllies, siegeAllies, dropTileId, rng, today, goal);
    }

    /// <summary>Battle resolution. Real strengths matter here; the AI's perceived estimate
    /// was used only for the decision to commit. Outcome categories:
    ///   • Win by ≥20% strength margin → CONQUEST (ownership transfers + heavy loot + casualties)
    ///   • Win by less than 20% → RAID (loot only, no transfer, lighter casualties)
    ///   • Loss → failed attack, raider takes the biggest hit
    /// Replaces the old upfront "wantsConquest" gate where the AI decided ahead of time
    /// what scale to commit at.</summary>
    private void ResolveBattle(GameWorld world, Clan raider, Clan owner, Settlement target,
        long attackStrength, long siegeDefense, List<int> attackingAllies, List<int> defendingAllies,
        int dropTileId, Random rng, InGameDate today, SinDrift.AttackGoal goal)
    {
        // Battle outcome — three buckets. Conquest requires a decisive blowout, not just
        // a narrow win. With 80% margin, attacker must field 1.8× the defender's effective
        // strength to actually take territory; otherwise it's a raid (loot only). This
        // keeps wars frequent but conquests rare — most attacks are wealth transfers,
        // not territorial conquests. Real-history pattern: most "wars" don't end in
        // annexation; the loser just pays tribute.
        const double ConquestMarginThreshold = 1.80;  // 80% over defense = conquest territory
        bool attackerWins = attackStrength > siegeDefense;
        bool decisiveWin = attackerWins && siegeDefense > 0
                          && (double)attackStrength / siegeDefense >= ConquestMarginThreshold;

        if (decisiveWin)
        {
            // ── SURRENDER CHECK ──
            // Before the conquest fires, check if the defender wants to surrender — humility
            // gated by sin profile + strength deficit. If they do AND the raider already has
            // a House, defender joins that House as a vassal. If raider HAS NO House but
            // independently qualifies to found one, they form it inline ("this great victory
            // founds my dynasty") and accept the surrender as first vassal. If raider can't
            // form a House, surrender fails — defender realizes raider can't actually offer
            // House protection and fights on instead.
            if (!owner.HouseId.HasValue
                && raider.Id != owner.Id
                && owner.Pride < 80
                && owner.Wrath < 80)
            {
                int humility = (100 - owner.Pride) + owner.Sloth - owner.Wrath;
                double strengthRatio = siegeDefense > 0 ? (double)siegeDefense / attackStrength : 0;
                double deficitFactor = System.Math.Clamp(1.0 - strengthRatio, 0, 1);
                double surrenderChance = System.Math.Clamp(humility / 200.0 * deficitFactor * 0.60, 0, 0.40);
                if (rng.NextDouble() < surrenderChance)
                {
                    House? raiderHouse = null;
                    if (raider.HouseId is int raiderHouseId
                        && world.Houses.TryGetValue(raiderHouseId, out var existingHouse))
                    {
                        raiderHouse = existingHouse;
                    }
                    else
                    {
                        // Raider has no House — try to spontaneously found one. Requires same
                        // criteria as annual founding (Core Formation+ member, region top
                        // ranking, region not at House cap).
                        raiderHouse = HousePoliticsSystem.TryFoundHouseInline(world, raider, today);
                    }

                    if (raiderHouse is not null)
                    {
                        AcceptSurrender(world, raider, raiderHouse, owner, target, today);
                        return;
                    }
                    // Else: surrender refused (raider can't offer political shelter) — fall
                    // through to normal conquest.
                }
            }

            // Conquest path — territory transfers. Karma -100 (world-shaking demonic act).
            AttemptConquest(world, raider, attackStrength, target, owner, siegeDefense,
                defendingAllies, attackingAllies, dropTileId, rng, today, goal);
            return;
        }
        // Raid path — loot only. Karma -10. ExecuteRaid handles both win-by-loot and loss paths.
        raider.Karma -= 10;
        // Defense strength for the raid resolution is treated the same as siege defense (already
        // computed); ExecuteRaid uses it to determine win/loss + casualty scale.
        ExecuteRaid(world, raider, attackStrength, target, owner, siegeDefense,
            defendingAllies, attackingAllies, dropTileId, rng, today, goal);
    }

    /// <summary>Fraction of a surrendering Clan's settlements the victorious House seizes. The
    /// vassal keeps the rest (at least its seat), so it survives as a diminished subordinate rather
    /// than withering landless and getting absorbed — giving the loyalty/defection arc time to play
    /// out. Tunable. (Voluntary vassals, by contrast, keep everything.)</summary>
    private const double WarVassalCedeFraction = 0.75;

    /// <summary>Defender surrendered to a stronger House during a siege — a WAR vassalage. The
    /// owner Clan survives (keeps its identity, MortalPop, businesses, cultivators) and cedes MOST
    /// of its settlements (the besieged one first) to the House's ruling Clan, keeping a remnant —
    /// at least its seat. They owe tribute + the war levy henceforth. Loyalty starts moderate (50).
    /// No karma hit on the raider (peaceful resolution is not demonic). Contrast voluntary vassalage,
    /// where the joining Clan keeps everything.</summary>
    private static void AcceptSurrender(GameWorld world, Clan raider, House raiderHouse,
        Clan owner, Settlement target, InGameDate today)
    {
        // Structural binding (shared with the voluntary path) — marks this a WAR vassal.
        HousePoliticsSystem.MakeVassal(world, raiderHouse, owner, Clans.VassalOrigin.War, today);

        // WAR VASSAL: the ruling Clan seizes EVERY settlement the surrendering Clan owned, not
        // just the besieged one. Peaceful handover — governor + workers stay in place (unlike
        // AttemptConquest, which kills them).
        var ruler = world.Clans.TryGetValue(raiderHouse.RulingClanId, out var rc) ? rc : raider;
        // Cede a FRACTION (the besieged settlement first); the vassal keeps the remnant (≥ its seat)
        // so it stays viable. Bigger clans keep a bigger tail. Peaceful handover — governor + workers
        // stay in place (unlike AttemptConquest, which kills them).
        var owned = world.Settlements.Values.Where(s => s.OwnerClanId == owner.Id).ToList();
        int total = owned.Count;
        int keep = System.Math.Max(1, (int)System.Math.Round(total * (1.0 - WarVassalCedeFraction)));
        int toCede = System.Math.Max(0, total - keep);
        owned.Sort((a, b) => (a.Id == target.Id ? 0 : 1) - (b.Id == target.Id ? 0 : 1));
        int seized = 0;
        foreach (var s in owned)
        {
            if (seized >= toCede) break;
            s.OwnerClanId = ruler.Id;
            s.DefenderAllyClanIds.Clear();
            seized++;
        }

        // The act of surrender shifts both sides' sins. Owner takes a Pride hit (had to bow);
        // raider's Pride climbs (expanded their House peacefully). Wrath drops on both sides
        // — the threatened war was averted.
        owner.Pride = System.Math.Max(0, owner.Pride - 8);
        owner.Wrath = System.Math.Max(0, owner.Wrath - 4);
        raider.Pride = System.Math.Min(100, raider.Pride + 4);
        raider.Wrath = System.Math.Max(0, raider.Wrath - 4);

        // Diplomatic effects: owner's opinion of raider drops moderately (resentment from
        // the surrender), but they're now politically bound — interaction count up.
        owner.AdjustOpinionOf(raider.Id, -20);
        raider.BumpInteractionsWith(owner.Id);
        owner.BumpInteractionsWith(raider.Id);

        // Settlement event logs on both sides. World event log captures the political beat.
        owner.LogSettlementEvent(new Clans.SettlementEvent(today.Year, target.Id,
            Clans.SettlementEventKind.MergedAway, raider.Id, owner.MortalPop.Total, 0));
        raider.LogSettlementEvent(new Clans.SettlementEvent(today.Year, target.Id,
            Clans.SettlementEventKind.AbsorbedClan, owner.Id, owner.MortalPop.Total, 0));
        world.LogEvent($"{owner.SurName} clan surrendered to {raider.SurName} of House {raiderHouse.Name} (Y{today.Year}) — became a war-vassal; House seized {seized} of {total} settlement(s), clan kept {total - seized}.");
    }

    /// <summary>Apply opinion penalty to an ally that refused a call to arms. Base penalty is
    /// larger for refusing to defend (abandonment in crisis) than for refusing to join an
    /// attack (war of choice). Sin-modulated by the grudge-holder's personality — vengeful
    /// clans (Wrath/Pride/Envy) hold the grudge much harder than peaceful (Sloth) ones.</summary>
    private static void ApplyRefusalGrudge(Clan grudgeHolder, List<int> refusers, bool isDefendCall)
    {
        if (refusers.Count == 0) return;
        int basePen = isDefendCall ? 25 : 10;
        double mult = GrudgeMultiplier(grudgeHolder);
        int penalty = -(int)Math.Round(basePen * mult);
        foreach (var refuserId in refusers)
            grudgeHolder.AdjustOpinionOf(refuserId, penalty);
    }

    private void ExecuteRaid(GameWorld world, Clan raider, long raidStrength,
        Settlement target, Clan owner, long defenseStrength, List<int> participatingAllies,
        List<int> attackingAllies,
        int dropTileId, Random rng, InGameDate today, SinDrift.AttackGoal goal)
    {
        int regionId = world.Tiles.TryGetValue(target.TileId, out var tt) ? tt.RegionId : -1;
        // Attacking allies share the Karma cost of the raid (a quarter of the leader's hit).
        foreach (var allyId in attackingAllies)
            if (world.Clans.TryGetValue(allyId, out var attacker)) attacker.Karma -= 3;

        if (raidStrength > defenseStrength)
        {
            // Raider wins. Loot is what's PHYSICALLY at the settlement — silver in the city's
            // coffers, food in the granaries. Bandits never reach the owner's distant capital,
            // so we only touch the owner's inventory at this settlement's tile.
            double margin = DefeatMargin(raidStrength, defenseStrength);
            // Diplomatic fallout: the victim's view of the raider craters. Asymmetric — raider
            // doesn't lose opinion of themselves; only the victim's perspective shifts.
            // Alliance-solidarity: all of victim's allies also dislike the raider (smaller hit).
            owner.AdjustOpinionOf(raider.Id, -30);
            foreach (var allyId in owner.AlliedClans)
            {
                if (allyId == raider.Id) continue;
                if (world.Clans.TryGetValue(allyId, out var ally) && !ally.DissolvedDay.HasValue)
                    ally.AdjustOpinionOf(raider.Id, -10);
            }
            // Sin drift + interaction tracking.
            SinDrift.OnRaidSuccess(raider, owner, goal);
            raider.BumpInteractionsWith(owner.Id);
            owner.BumpInteractionsWith(raider.Id);
            var ownerLocal = owner.GetOrCreateInventoryAt(target.TileId);
            int silverHere = ownerLocal.Of(world.Core.Silver);
            int silverTake = Math.Min(100_000, silverHere / 4);
            int silverStolen = Math.Min(silverTake, silverHere);
            if (silverStolen > 0) ownerLocal.TryRemove(world.Core.Silver, silverStolen);
            int foodHere = ownerLocal.Of(world.Core.Food);
            int foodStolen = Math.Min(500, foodHere);
            if (foodStolen > 0) ownerLocal.TryRemove(world.Core.Food, foodStolen);
            var loot = raider.GetOrCreateInventoryAt(dropTileId);
            if (silverStolen > 0)
            {
                loot.Add(world.Core.Silver, silverStolen);
                raider.CumulativeSilverFromBanditry += silverStolen;
                owner.CumulativeSilverLostToBanditry += silverStolen;
            }
            if (foodStolen > 0) loot.Add(world.Core.Food, foodStolen);

            // Governor dies, 1-2 random workers die.
            if (target.GovernorCharacterId is int govId && world.Characters.TryGetValue(govId, out var gov))
            {
                gov.DeathDate = today;
                gov.DeathCause = DeathCause.Violence;
                world.LogEvent($"Governor {gov.FullName} of {target.Name} was slain by {raider.SurName} bandits.");
                CharacterDeath.Process(world, gov);
                target.GovernorCharacterId = null;
            }
            int workerKills = Math.Min(target.WorkerCharacterIds.Count, rng.Next(1, 3));
            for (int k = 0; k < workerKills; k++)
            {
                int idx = rng.Next(target.WorkerCharacterIds.Count);
                int wid = target.WorkerCharacterIds[idx];
                target.WorkerCharacterIds.RemoveAt(idx);
                if (world.Characters.TryGetValue(wid, out var w))
                {
                    w.DeathDate = today; w.DeathCause = DeathCause.Violence;
                    CharacterDeath.Process(world, w);
                }
            }

            // Owner casualties: base 0 + ⌊margin × 2⌋, capped at 10% of cultivators.
            int ownerKills = KillClanCultivators(world, owner, BaseScaled(0, margin, 2),
                capPctOfCultivators: 0.10, today);
            // Defending allies take light casualties helping in the raid defense.
            foreach (var allyId in participatingAllies)
            {
                if (!world.Clans.TryGetValue(allyId, out var ally)) continue;
                KillClanCultivators(world, ally, BaseScaled(0, margin, 1),
                    capPctOfCultivators: 0.10, today);
            }
            // Attacking allies take light casualties too — opinion of victim drops on losses.
            foreach (var allyId in attackingAllies)
            {
                if (!world.Clans.TryGetValue(allyId, out var attacker)) continue;
                int killed = KillClanCultivators(world, attacker, BaseScaled(0, margin, 1),
                    capPctOfCultivators: 0.05, today);
                if (killed > 0) attacker.AdjustOpinionOf(owner.Id, -5);
            }

            // Light raider casualty even on win.
            ApplyRaiderCasualties(world, raider, rng, today, 0, 2);
            if (regionId >= 0) { raider.AdjustReputation(regionId, +10); owner.AdjustReputation(regionId, -5); }
            world.LogEvent($"{raider.SurName} clan raided {target.Name} ({owner.SurName} clan): {silverStolen} silver + {foodStolen} food taken; {ownerKills} defenders killed.");
            raider.LogSettlementEvent(new Clans.SettlementEvent(today.Year, target.Id,
                Clans.SettlementEventKind.RaidedSettlement, CounterpartyClanId: owner.Id,
                Amount: silverStolen, CultivatorsLost: ownerKills));
            owner.LogSettlementEvent(new Clans.SettlementEvent(today.Year, target.Id,
                Clans.SettlementEventKind.RaidedByBandits, CounterpartyClanId: raider.Id,
                Amount: silverStolen, CultivatorsLost: ownerKills));
        }
        else
        {
            // Defender wins. Frustration drives raider's opinion of victim down too —
            // we tried, they humiliated us. Sin drift on both sides, scaled by defeat margin.
            int killed = ApplyRaiderCasualties(world, raider, rng, today, 1, 4);
            raider.AdjustOpinionOf(owner.Id, -10);
            double defeatMargin = raidStrength > 0
                ? (double)(defenseStrength - raidStrength) / raidStrength
                : 1.0;
            SinDrift.OnRaidFailed(raider, owner, goal, defeatMargin);
            raider.BumpInteractionsWith(owner.Id);
            owner.BumpInteractionsWith(raider.Id);
            // Attacking allies also took casualties in the failed raid → resent the defender.
            foreach (var allyId in attackingAllies)
            {
                if (!world.Clans.TryGetValue(allyId, out var attacker)) continue;
                KillClanCultivators(world, attacker, BaseScaled(1, 0.2, 2),
                    capPctOfCultivators: 0.15, today);
                attacker.AdjustOpinionOf(owner.Id, -8);
            }
            if (regionId >= 0) owner.AdjustReputation(regionId, +5);
            world.LogEvent($"{raider.SurName} clan's raid on {target.Name} was repelled by {owner.SurName} clan ({killed} attackers slain).");
            owner.LogSettlementEvent(new Clans.SettlementEvent(today.Year, target.Id,
                Clans.SettlementEventKind.DefendedFromRaid, CounterpartyClanId: raider.Id,
                Amount: 0, CultivatorsLost: killed));
            raider.LogSettlementEvent(new Clans.SettlementEvent(today.Year, target.Id,
                Clans.SettlementEventKind.FailedRaid, CounterpartyClanId: owner.Id,
                Amount: 0, CultivatorsLost: killed));
        }

        // War-levy aftermath: being conscripted into the ruler's fight costs vassal loyalty (worse
        // on a loss). Applies to whichever combatant is a ruling clan; their vassals rode in the
        // attacking/defending participant lists.
        bool raiderWon = raidStrength > defenseStrength;
        ApplyLevyAftermath(world, raider, attackingAllies, raiderWon, today);
        ApplyLevyAftermath(world, owner, participatingAllies, !raiderWon, today);
    }

    /// <summary>Conquest siege. Same combat math as raid but with allies at 40% (vs raid's 10%),
    /// devastating casualties on loss, ownership transfer + ally clear on win, -100 karma always.</summary>
    private void AttemptConquest(GameWorld world, Clan raider, long raidStrength,
        Settlement target, Clan owner, long defenseStrength, List<int> participatingAllies,
        List<int> attackingAllies,
        int dropTileId, Random rng, InGameDate today, SinDrift.AttackGoal goal)
    {
        int regionId = world.Tiles.TryGetValue(target.TileId, out var tt) ? tt.RegionId : -1;
        raider.Karma -= 100;   // Sieges are demonic on a different scale than raids.
        // Attacking allies are complicit — smaller Karma hit each (one quarter of leader's).
        foreach (var allyId in attackingAllies)
            if (world.Clans.TryGetValue(allyId, out var attacker)) attacker.Karma -= 25;

        if (raidStrength > defenseStrength)
        {
            // Raider wins — ownership transfers. Sack only what's PHYSICALLY at this settlement
            // (silver in vaults, food in granaries). Bandits never reach the owner's other
            // holdings, so a conqueror taking a remote village doesn't loot the empire's capital.
            double margin = DefeatMargin(raidStrength, defenseStrength);
            // Diplomatic fallout: a conquest is the worst non-genocidal act. Victim's opinion
            // of the raider plummets. Allies who fought on the defense also resent the raider.
            // Alliance-solidarity: ALL of victim's allies (not just defenders) hate the raider.
            owner.AdjustOpinionOf(raider.Id, -80);
            var participatingSet = new HashSet<int>(participatingAllies);
            foreach (var allyId in owner.AlliedClans)
            {
                if (allyId == raider.Id) continue;
                if (!world.Clans.TryGetValue(allyId, out var ally) || ally.DissolvedDay.HasValue) continue;
                int dropAmount = participatingSet.Contains(allyId) ? -40 : -25;
                ally.AdjustOpinionOf(raider.Id, dropAmount);
            }
            // Sin drift + interaction tracking.
            SinDrift.OnConquestSuccess(raider, owner, goal);
            raider.BumpInteractionsWith(owner.Id);
            owner.BumpInteractionsWith(raider.Id);
            var ownerLocal = owner.GetOrCreateInventoryAt(target.TileId);
            int silverHere = ownerLocal.Of(world.Core.Silver);
            int silverTake = Math.Min(500_000, silverHere / 2);
            int silverStolen = Math.Min(silverTake, silverHere);
            if (silverStolen > 0) ownerLocal.TryRemove(world.Core.Silver, silverStolen);
            int foodHere = ownerLocal.Of(world.Core.Food);
            int foodStolen = Math.Min(2000, foodHere);
            if (foodStolen > 0) ownerLocal.TryRemove(world.Core.Food, foodStolen);
            var loot = raider.GetOrCreateInventoryAt(dropTileId);
            if (silverStolen > 0)
            {
                loot.Add(world.Core.Silver, silverStolen);
                raider.CumulativeSilverFromBanditry += silverStolen;
                owner.CumulativeSilverLostToBanditry += silverStolen;
            }
            if (foodStolen > 0) loot.Add(world.Core.Food, foodStolen);

            // Governor + full purge of settlement workers.
            if (target.GovernorCharacterId is int govId && world.Characters.TryGetValue(govId, out var gov))
            {
                gov.DeathDate = today; gov.DeathCause = DeathCause.Violence;
                CharacterDeath.Process(world, gov);
                target.GovernorCharacterId = null;
            }
            foreach (var wid in target.WorkerCharacterIds.ToList())
            {
                if (!world.Characters.TryGetValue(wid, out var w)) continue;
                w.DeathDate = today; w.DeathCause = DeathCause.Violence;
                CharacterDeath.Process(world, w);
            }
            target.WorkerCharacterIds.Clear();

            // Owner casualties: base 2 + ⌊margin × 5⌋, NO cap (blowout wipes them).
            int ownerKills = KillClanCultivators(world, owner, BaseScaled(2, margin, 5),
                capPctOfCultivators: 1.00, today);
            // Defending-ally casualties: base 1 + ⌊margin × 2⌋, capped at 40% of cultivators.
            foreach (var allyId in participatingAllies)
            {
                if (!world.Clans.TryGetValue(allyId, out var ally)) continue;
                KillClanCultivators(world, ally, BaseScaled(1, margin, 2),
                    capPctOfCultivators: 0.40, today);
            }
            // Attacking-ally casualties: even in victory they lose some cultivators. Smaller
            // than the defender's allies (winning costs less), capped at 25% of their pool.
            // Also drops their opinion of the defender — they bled fighting them.
            foreach (var allyId in attackingAllies)
            {
                if (!world.Clans.TryGetValue(allyId, out var attacker)) continue;
                int killed = KillClanCultivators(world, attacker, BaseScaled(0, margin, 1),
                    capPctOfCultivators: 0.25, today);
                if (killed > 0) attacker.AdjustOpinionOf(owner.Id, -10);
            }

            // Ownership transfer. Conqueror gets NO allies (taking by force generates no
            // alliance), so the new owner holds it bare and vulnerable. RehabilitationYear
            // taints the settlement for 100 years — voluntary resales during that period
            // skip the ally fee + ally formation, preventing the conqueror from laundering
            // their conquest into a fully-allied city via a friendly buyer.
            target.OwnerClanId = raider.Id;
            target.DefenderAllyClanIds.Clear();
            target.RehabilitationYear = today.Year + 100;

            // Defender's log shows DEFENDING allies (who tried to help). Raider's log shows
            // ATTACKING allies (the coalition that brought them victory).
            owner.LogSettlementEvent(new SettlementEvent(today.Year, target.Id,
                SettlementEventKind.LostToConquest, raider.Id, silverStolen, ownerKills, participatingAllies));
            raider.LogSettlementEvent(new SettlementEvent(today.Year, target.Id,
                SettlementEventKind.Conquered, owner.Id, silverStolen, 0, attackingAllies));
            world.RecordSettlementEvent(today.Year, SettlementEventKind.Conquered);

            // Raider takes meaningful casualties even on conquest win — sieges are bloody.
            ApplyRaiderCasualties(world, raider, rng, today, 2, 6);
            if (regionId >= 0)
            {
                raider.AdjustReputation(regionId, +30);   // a real power move
                owner.AdjustReputation(regionId, -20);
            }
            world.LogEvent($"{raider.SurName} clan CONQUERED {target.Name} ({owner.SurName} clan)! {ownerKills} owner cultivators slain, {silverStolen} silver + {foodStolen} food taken. Ownership transferred.");
        }
        else
        {
            // Siege repelled — heavy raider casualties. Raider's opinion of the victim
            // plummets (the humiliation of a failed siege). Sin drift scaled by defeat margin
            // — catastrophic losses reshape the clan's personality toward defeatism.
            int killed = ApplyRaiderCasualties(world, raider, rng, today, 3, 8);
            raider.AdjustOpinionOf(owner.Id, -30);
            double defeatMargin = raidStrength > 0
                ? (double)(defenseStrength - raidStrength) / raidStrength
                : 1.0;
            SinDrift.OnConquestFailed(raider, owner, goal, defeatMargin);
            raider.BumpInteractionsWith(owner.Id);
            owner.BumpInteractionsWith(raider.Id);
            // Attacking allies also took heavy losses in the failed siege — drop their
            // opinion of the defender, and kill some of their cultivators too.
            foreach (var allyId in attackingAllies)
            {
                if (!world.Clans.TryGetValue(allyId, out var attacker)) continue;
                KillClanCultivators(world, attacker, BaseScaled(2, 0.5, 3),
                    capPctOfCultivators: 0.30, today);
                attacker.AdjustOpinionOf(owner.Id, -20);
            }
            // Defender's log lists their helpers; raider's log lists the failed coalition.
            owner.LogSettlementEvent(new SettlementEvent(today.Year, target.Id,
                SettlementEventKind.DefendedFromConquest, raider.Id, 0, 0, participatingAllies));
            raider.LogSettlementEvent(new SettlementEvent(today.Year, target.Id,
                SettlementEventKind.FailedConquest, owner.Id, 0, killed, attackingAllies));
            if (regionId >= 0) owner.AdjustReputation(regionId, +15);
            world.LogEvent($"{raider.SurName} clan's SIEGE of {target.Name} was repelled by {owner.SurName} clan and allies ({killed} attackers slain).");
        }

        // War-levy aftermath: a siege is the bloodiest levy of all — losing one is a major grievance
        // for the conscripted vassals; winning a conquest together earns modest goodwill.
        bool raiderWon = raidStrength > defenseStrength;
        ApplyLevyAftermath(world, raider, attackingAllies, raiderWon, today);
        ApplyLevyAftermath(world, owner, participatingAllies, !raiderWon, today);
    }

    /// <summary>Coalition decision — does this ally clan want to join the fight on behalf of
    /// the requester against the target? Driven entirely by the ally's own sins + their opinion
    /// of both parties. Sin visibility for the OTHER clans is not used in Phase A (the formula
    /// works off the ally's own personality + opinion-driven historical interactions, both of
    /// which they always know).
    ///
    /// Score is unitless, threshold is +0.5 = "willing". Asymmetric sin contributions:
    ///   • Greed only fires on ATTACK (defenders gain nothing materially from defending).
    ///   • Pride only fires on DEFENSE ("we will not yield our ancestors' land to invaders" —
    ///     defending allies' territory is a Pride-driven act).
    /// Without Pride-on-defense, the Greed-on-attack bonus systematically gave attackers larger
    /// coalitions than defenders (~0.2 score advantage on average), which inflated conquest
    /// frequency. Pride-on-defense restores symmetry. Defense also gets +0.3 baseline because
    /// lineages instinctively defend friends without needing material gain.</summary>
    /// <summary>Minimum opinion an ally must hold of the requester before they'll actively
    /// commit forces to a war. Formal alliances form at opinion ≥ 60 (in diplomacy), but
    /// ACTIVELY marching to war is a higher bar — lukewarm formal allies stay home. Set to
    /// 70 so wars require genuine bond, not just diplomatic convenience.</summary>
    private const int JoinBattleMinOpinion = 70;

    private static bool WillJoinBattle(Clan ally, Clan requester, Clan target, bool isAttack)
    {
        // Hard opinion gate: must actually like the requester enough to risk cultivators
        // for them. Lukewarm formal allies don't join wars; they stay home and watch.
        if (ally.OpinionFor(requester.Id) < JoinBattleMinOpinion) return false;

        double score = 0;
        score += ally.Wrath / 100.0;
        score += ally.Envy  / 100.0;
        if (isAttack)  score += ally.Greed / 100.0;
        if (!isAttack) score += ally.Pride / 100.0;
        score += ally.OpinionFor(requester.Id) / 50.0;
        score -= ally.OpinionFor(target.Id)    / 50.0;
        score -= ally.Sloth    / 100.0;
        score -= ally.Lust     / 100.0;
        score -= ally.Gluttony / 200.0;
        if (!isAttack) score += 0.3;
        return score > 0.5;
    }

    /// <summary>Sin-modulated penalty multiplier — how hard does this clan take a snub from an
    /// ally? Wrath/Pride/Envy clans hold grudges hard; Sloth clans shrug and move on. Lower
    /// bound 0.5× (very low-sin clans barely care), upper bound ~2.5× (max-sin grudge holders).</summary>
    private static double GrudgeMultiplier(Clan clan)
    {
        double aggression = (clan.Wrath + clan.Envy + clan.Pride) / 300.0;
        double calm       = clan.Sloth / 200.0;
        double m = 1.0 + aggression - calm;
        return Math.Max(0.5, Math.Min(2.5, m));
    }

    /// <summary>Fog of war — what does the observer THINK the target's combat strength is?
    /// Returns a biased estimate, not the true value. Used at the AI decision point so
    /// clans can mis-judge wars and walk into surprises.
    ///
    /// Biases (additive to a base multiplier of 1.0):
    ///   observer == target (estimating SELF):
    ///     + Pride / 200   → inflated ego ("we are mighty"), high-Pride clans overestimate self
    ///     - Sloth / 300   → defeatist self-doubt, Sloth clans underestimate self
    ///   observer != target (estimating an OTHER clan):
    ///     + observer.Envy / 200          → "they're too powerful, must be stopped" (rival inflation)
    ///     - observer.Pride / 250         → arrogance ("they're nothing compared to us")
    ///     - observer.Wrath / 400         → rage discounts risks, underestimates threats
    ///     Familiarity dampens all enemy biases — clans with many interactions estimate more
    ///     accurately. With 10+ interactions, bias is fully dampened to truth.
    /// Bias clamped to [0.5×, 1.8×] so estimates stay within plausible bounds.</summary>
    private static long PerceivedStrength(Clan observer, Clan target, long realStrength)
    {
        if (realStrength <= 0) return 0;
        double bias;
        if (observer.Id == target.Id)
        {
            // Self-perception
            bias = 1.0 + (observer.Pride / 200.0) - (observer.Sloth / 300.0);
        }
        else
        {
            // Enemy/external perception — dampened by familiarity
            int interactions = observer.InteractionsWith.GetValueOrDefault(target.Id, 0);
            double familiarity = Math.Min(1.0, interactions / 10.0);
            // Raw bias (1.0 = unbiased) — applied scaled by (1 - familiarity).
            double rawBias = (observer.Envy / 200.0)
                           - (observer.Pride / 250.0)
                           - (observer.Wrath / 400.0);
            bias = 1.0 + rawBias * (1.0 - familiarity);
        }
        bias = Math.Max(0.5, Math.Min(1.8, bias));
        return (long)(realStrength * bias);
    }

    /// <summary>Attack-side coalition. Symmetric to <see cref="DefenseStrengthWithAllies"/> but
    /// from the raider's perspective. Walks raider's AlliedClans; each ally passes through the
    /// neutrality check (same rules as defense — if also allied to defender, stays out) AND the
    /// <see cref="WillJoinBattle"/> sin/opinion gate. Joiners contribute `allyContribPct` ×
    /// their CombatStrength. Refusers go into `refusers` out-param so the caller can apply
    /// opinion fallout (the raider gets mad at allies who said no).</summary>
    /// <summary>True if both clans belong to the same (non-null) House — bars intra-house raids.</summary>
    private static bool SameHouse(GameWorld world, Clan raider, int otherClanId)
    {
        if (raider.HouseId is not int rh) return false;
        return world.Clans.TryGetValue(otherClanId, out var oc) && oc.HouseId == rh;
    }

    /// <summary>House war levy. If <paramref name="combatant"/> is the RULING clan of a House,
    /// every living vassal + branch must reinforce it at FULL combat strength — mandatory, unlike
    /// the opinion-gated <see cref="WillJoinBattle"/> allies. Appends each contributor to
    /// <paramref name="participants"/> (so casualty code can hit them) and returns the added
    /// strength. Skips the excluded id (the other combatant) and anyone already counted. No-op if
    /// the combatant is a vassal/branch/independent (only the ruler's wars summon the House).</summary>
    private static long AddHouseLevy(GameWorld world, Clan combatant, Dictionary<int, long> strengthByClan,
        List<int> participants, int excludeId)
    {
        if (combatant.HouseId is not int hid) return 0;
        if (!world.Houses.TryGetValue(hid, out var house) || house.RulingClanId != combatant.Id) return 0;
        long added = 0;
        void Levy(int cid)
        {
            if (cid == combatant.Id || cid == excludeId || participants.Contains(cid)) return;
            if (!world.Clans.TryGetValue(cid, out var m) || m.DissolvedDay.HasValue) return;
            long s = strengthByClan.GetValueOrDefault(cid);
            if (s <= 0) return;
            added += s;
            participants.Add(cid);
        }
        foreach (var v in house.VassalClanIds) Levy(v);
        foreach (var b in house.BranchClanIds) Levy(b);
        return added;
    }

    // ── War-levy aftermath (loyalty cost of being conscripted into the ruler's wars) ──
    /// <summary>Per-battle loyalty/opinion swing for a levied vassal: a loss is a real grievance, a
    /// shared win earns modest goodwill. Asymmetric (losses bite harder) so a ruler who drags vassals
    /// into losing wars bleeds them, while a victorious warlord keeps his bloc. Tunable.</summary>
    private const int LevyLossOpinion = -5, LevyWinOpinion = 1;
    private const int LevyLossLoyalty = -5, LevyWinLoyalty = 1;

    /// <summary>Apply the war-levy aftermath to <paramref name="combatant"/>'s sworn vassals who were
    /// levied into this battle (they ride in <paramref name="participants"/>). No-op unless the
    /// combatant is the House's ruling clan. Erodes (or, on a win, modestly lifts) each levied vassal's
    /// opinion of the ruler AND its loyalty — the common negative pressure that makes WARLIKE rulers,
    /// not just greedy ones, lose vassals. Branches (blood) and opinion-gated allies aren't affected.
    /// The opinion delta is the durable part (it lowers the loyalty target the annual pass eases
    /// toward); the direct loyalty delta just makes the reaction immediate.</summary>
    private static void ApplyLevyAftermath(GameWorld world, Clan combatant, List<int> participants, bool won, InGameDate today)
    {
        if (participants.Count == 0) return;
        if (combatant.HouseId is not int hid) return;
        if (!world.Houses.TryGetValue(hid, out var house) || house.RulingClanId != combatant.Id) return;
        int opinionDelta = won ? LevyWinOpinion : LevyLossOpinion;
        int loyaltyDelta = won ? LevyWinLoyalty : LevyLossLoyalty;
        foreach (var vid in house.VassalClanIds)
        {
            if (!participants.Contains(vid)) continue;                      // wasn't actually levied
            if (!world.Clans.TryGetValue(vid, out var v) || v.DissolvedDay.HasValue) continue;
            v.AdjustOpinionOf(combatant.Id, opinionDelta);
            if (house.VassalLoyalty.TryGetValue(vid, out var lv))
                house.VassalLoyalty[vid] = System.Math.Clamp(lv + loyaltyDelta, 0, 100);
        }
    }

    private static long AttackStrengthWithAllies(GameWorld world, Clan raider, int targetOwnerId,
        Dictionary<int, long> strengthByClan, double allyContribPct,
        out List<int> participatingAttackers, out List<int> refusers)
    {
        long raiderStrength = strengthByClan.GetValueOrDefault(raider.Id);
        long total = raiderStrength;
        participatingAttackers = new List<int>();
        refusers = new List<int>();
        if (!world.Clans.TryGetValue(targetOwnerId, out var targetClan)) return total;

        foreach (var allyId in raider.AlliedClans)
        {
            if (allyId == targetOwnerId) continue;
            if (!world.Clans.TryGetValue(allyId, out var ally) || ally.DissolvedDay.HasValue) continue;
            // If this ally is ALSO allied to the target, they stay neutral (won't pick sides).
            // Not a "refusal" — it's structural neutrality, no grudge.
            if (ally.AlliedClans.Contains(targetOwnerId)) continue;

            if (!WillJoinBattle(ally, raider, targetClan, isAttack: true))
            {
                refusers.Add(allyId);
                continue;
            }
            long contrib = (long)(strengthByClan.GetValueOrDefault(allyId) * allyContribPct);
            if (contrib <= 0) continue;
            total += contrib;
            participatingAttackers.Add(allyId);
        }
        // House war levy: if the raider is a ruling clan, its vassals + branches reinforce at
        // full strength (mandatory, not opinion-gated).
        total += AddHouseLevy(world, raider, strengthByClan, participatingAttackers, targetOwnerId);
        return total;
    }

    /// <summary>Combat strength of a clan's patriarch, if alive. The patriarch never marches on
    /// offense but joins HOME defense (added to the defender's muster). 0 if vacant/dead.</summary>
    private static long PatriarchStrength(GameWorld world, int clanId)
    {
        if (world.Clans.TryGetValue(clanId, out var c) && c.PatriarchId is int pid
            && world.Characters.TryGetValue(pid, out var p) && p.IsAlive)
            return RealmCombatStrength(p.Realm, p.SubStage);
        return 0;
    }

    /// <summary>Single-walk replacement for <see cref="DefenseStrengthWithAllies"/> +
    /// <see cref="PerceivedDefenseStrength"/>. Both functions walked the owner's `AlliedClans`
    /// list independently; this version walks ONCE and produces both totals plus the participant
    /// metadata. With late-game ally counts in the thousands, the saved second-walk is meaningful.
    ///
    /// Returns the REAL defense (out = method return value): owner + walls + allies who pass
    /// <see cref="WillJoinBattle"/>. Also out-params:
    ///   • participatingAllies: ally clan ids whose strength was actually counted
    ///   • refusers: allies who declined the defense call (sin/opinion gated)
    ///   • worstCaseDefense: same total but WITHOUT the WillJoinBattle filter — what the raider
    ///     assumes the defender's coalition will look like (fog of war: betrayals are opaque).</summary>
    private static long DefenseStrengthCombined(GameWorld world, Settlement target, int ownerId,
        Dictionary<int, long> strengthByClan, int raiderId, double allyContribPct,
        out List<int> participatingAllies, out List<int> refusers, out long worstCaseDefense)
    {
        // Home defense: the muster PLUS the patriarch (who marches only to defend the clan's holdings).
        long ownerStrength = strengthByClan.GetValueOrDefault(ownerId) + PatriarchStrength(world, ownerId);
        double settMult = SettlementDefenseMultiplier(target);
        long ownerWithWalls = (long)(ownerStrength * (1.0 + settMult));
        long total = ownerWithWalls;
        worstCaseDefense = ownerWithWalls;
        participatingAllies = new List<int>();
        refusers = new List<int>();
        if (!world.Clans.TryGetValue(ownerId, out var ownerClan)) return total;
        if (!world.Clans.TryGetValue(raiderId, out var raiderClan)) return total;
        double allyWallBonus = 1.0 + settMult * 0.5;
        foreach (var allyId in ownerClan.AlliedClans)
        {
            if (allyId == raiderId) continue;
            if (!world.Clans.TryGetValue(allyId, out var ally) || ally.DissolvedDay.HasValue) continue;
            if (ally.AlliedClans.Contains(raiderId)) continue;   // structural neutrality is visible to raider too
            long contrib = (long)(strengthByClan.GetValueOrDefault(allyId) * allyContribPct * allyWallBonus);
            if (contrib <= 0) continue;
            // Worst case (raider's view) always counts this ally — they don't know about refusal.
            worstCaseDefense += contrib;
            // Real defense: WillJoinBattle gate filters out refusers.
            if (!WillJoinBattle(ally, ownerClan, raiderClan, isAttack: false))
            {
                refusers.Add(allyId);
                continue;
            }
            total += contrib;
            participatingAllies.Add(allyId);
        }
        // House war levy: if the owner is a ruling clan, its vassals + branches must defend it at
        // full strength. House membership is public, so the raider's worst-case estimate sees it too.
        long levy = AddHouseLevy(world, ownerClan, strengthByClan, participatingAllies, raiderId);
        total += levy;
        worstCaseDefense += levy;
        return total;
    }

    /// <summary>Defense strength with ally contributions. Owner gets the full settlement multiplier
    /// (garrisoned inside the walls); each ally contributes `allyContribPct` × their CombatStrength
    /// flat (relief force, no wall bonus). Skips the raider and dissolved clans. Pulls the ally
    /// pool from the owner's current AlliedClans (clan-level diplomacy state) — the old per-
    /// settlement DefenderAllyClanIds list is no longer authoritative. Edge case: an ally that
    /// is ALSO allied to the raider stays neutral and does not contribute. `participatingAllies`
    /// out-param lists clans whose strength was actually counted, so casualty code knows whom to hit.
    /// Also applies the <see cref="WillJoinBattle"/> gate — peaceful-sin allies may decline to
    /// defend even when there's no neutrality conflict. `refusers` captures those declines so
    /// the caller can drop the owner's opinion of them.</summary>
    private static long DefenseStrengthWithAllies(GameWorld world, Settlement target, int ownerId,
        Dictionary<int, long> strengthByClan, int raiderId, double allyContribPct,
        out List<int> participatingAllies, out long ownerContribution, out List<int> refusers)
    {
        long ownerStrength = strengthByClan.GetValueOrDefault(ownerId);
        double settMult = SettlementDefenseMultiplier(target);
        ownerContribution = (long)(ownerStrength * (1.0 + settMult));
        long total = ownerContribution;
        participatingAllies = new List<int>();
        refusers = new List<int>();
        if (!world.Clans.TryGetValue(ownerId, out var ownerClan)) return total;
        if (!world.Clans.TryGetValue(raiderId, out var raiderClan)) return total;
        // Allies who DO show up get half the wall bonus — they fight inside the
        // fortifications alongside the garrison but don't know the city's defenses
        // as intimately as the owner does. Closes the loophole where strong defending
        // coalitions still couldn't hold low-tier settlements (allies got 0× walls).
        double allyWallBonus = 1.0 + settMult * 0.5;
        foreach (var allyId in ownerClan.AlliedClans)
        {
            if (allyId == raiderId) continue;
            if (!world.Clans.TryGetValue(allyId, out var ally) || ally.DissolvedDay.HasValue) continue;
            // If this ally is ALSO allied to the raider, they stay neutral (won't pick sides).
            if (ally.AlliedClans.Contains(raiderId)) continue;
            // Sin/opinion gate — even formal allies may decline a defense call if their
            // personality says no (e.g. Slothful, Lust-heavy clans don't march to war).
            if (!WillJoinBattle(ally, ownerClan, raiderClan, isAttack: false))
            {
                refusers.Add(allyId);
                continue;
            }
            long contrib = (long)(strengthByClan.GetValueOrDefault(allyId) * allyContribPct * allyWallBonus);
            if (contrib <= 0) continue;
            total += contrib;
            participatingAllies.Add(allyId);
        }
        return total;
    }

    /// <summary>What does the RAIDER think the defender's coalition strength will be?
    /// Worst-case estimate from their perspective: assume EVERY formal ally of the defender
    /// shows up to defend, with full wall bonus. The raider has no way to know which allies
    /// will actually march and which will refuse the call (sin-driven betrayals are opaque).
    /// Real battle uses <see cref="DefenseStrengthWithAllies"/>, which filters allies through
    /// <see cref="WillJoinBattle"/> — actual joiners may be a fraction of what the attacker
    /// expected, leading to dramatic surprises ("we thought Sun's allies would defend them
    /// but no one came; we walked in unopposed").</summary>
    private static long PerceivedDefenseStrength(GameWorld world, Settlement target, int ownerId,
        Dictionary<int, long> strengthByClan, int raiderId, double allyContribPct)
    {
        long ownerStrength = strengthByClan.GetValueOrDefault(ownerId);
        double settMult = SettlementDefenseMultiplier(target);
        long total = (long)(ownerStrength * (1.0 + settMult));
        if (!world.Clans.TryGetValue(ownerId, out var ownerClan)) return total;
        double allyWallBonus = 1.0 + settMult * 0.5;
        foreach (var allyId in ownerClan.AlliedClans)
        {
            if (allyId == raiderId) continue;
            if (!world.Clans.TryGetValue(allyId, out var ally) || ally.DissolvedDay.HasValue) continue;
            if (ally.AlliedClans.Contains(raiderId)) continue;  // structural neutrality is visible
            // KEY DIFFERENCE: no WillJoinBattle gate — we assume everyone will join.
            long contrib = (long)(strengthByClan.GetValueOrDefault(allyId) * allyContribPct * allyWallBonus);
            if (contrib <= 0) continue;
            total += contrib;
        }
        return total;
    }

    /// <summary>Defeat margin = (attack − defense) / defense, clamped to ≥ 0. Drives casualty
    /// scaling — narrow loss = light casualties, blowout = catastrophic.</summary>
    private static double DefeatMargin(long attack, long defense)
    {
        if (defense <= 0) return 10.0;   // raider crushed an empty defender
        double m = (double)(attack - defense) / defense;
        return m < 0 ? 0 : m;
    }

    /// <summary>base + ⌊margin × scale⌋, floored at 0.</summary>
    private static int BaseScaled(int baseDeaths, double margin, int scale)
    {
        int extra = (int)(margin * scale);
        int total = baseDeaths + extra;
        return total < 0 ? 0 : total;
    }

    /// <summary>Region IDs this clan can reach for raids and conquests. Capital-anchored:
    /// reach is the clan's capital region plus every region within `hops(combatStrength)`
    /// BFS steps via adjacency. Outposts owned outside this radius do NOT extend reach —
    /// they're isolated holdings, vulnerable until the capital expands toward them or
    /// the empire fragments back to its heart. A clan with no capital (truly homeless —
    /// no Foundation+ cultivators, no settlements, no living members anywhere) cannot
    /// raid or conquer; the returned set is empty.</summary>
    private static HashSet<int> ComputeClanReach(GameWorld world, Clan clan)
    {
        var reach = new HashSet<int>();
        if (ComputeCapitalRegion(world, clan) is not int capital) return reach;

        int hops = ComputeHops(clan.CombatStrength);
        reach.Add(capital);
        var frontier = new Queue<(int region, int dist)>();
        frontier.Enqueue((capital, 0));
        while (frontier.Count > 0)
        {
            var (rid, dist) = frontier.Dequeue();
            if (dist >= hops) continue;
            if (!world.Regions.TryGetValue(rid, out var region)) continue;
            foreach (var nb in region.NeighborRegionIds)
                if (reach.Add(nb)) frontier.Enqueue((nb, dist + 1));
        }
        return reach;
    }

    /// <summary>Compute the clan's current capital region.
    ///   1. Region with the most living Foundation+ cultivators (sect/court center).
    ///   2. If no Foundation+ cultivators anywhere → region with the most owned settlements.
    ///   3. If no settlements either → region where the most clan members live.
    ///   4. Truly homeless (no cultivators, settlements, or members) → null.
    /// Tiebreaks fall back to lowest region id for deterministic replays. Capital is
    /// computed fresh per call — no cached state — so it shifts naturally as cultivators
    /// die or migrate, as settlements are won/lost, etc.</summary>
    private static int? ComputeCapitalRegion(GameWorld world, Clan clan)
    {
        // Fast path: region with the most Foundation+ cultivators, from the maintained per-clan
        // per-region index (O(regions), no member walk). Every raid-eligible clan has
        // FoundationPlusCount > 0 (gated upstream), so this fires and the member walk below is now
        // a rare fallback for clans with no Foundation+ cultivators in any resolvable region.
        if (world.CapitalRegionByFoundation(clan.Id) is int cap) return cap;

        var foundationByRegion = new Dictionary<int, int>();
        var membersByRegion = new Dictionary<int, int>();
        foreach (var m in world.CharactersOf(clan.Id))
        {
            if (!m.IsAlive) continue;
            if (!world.Tiles.TryGetValue(m.LocationTileId, out var t)) continue;
            membersByRegion[t.RegionId] = membersByRegion.GetValueOrDefault(t.RegionId) + 1;
            if (m.Realm >= CultivationRealm.FoundationEstablishment)
                foundationByRegion[t.RegionId] = foundationByRegion.GetValueOrDefault(t.RegionId) + 1;
        }
        if (foundationByRegion.Count > 0) return PickTop(foundationByRegion);

        var settsByRegion = new Dictionary<int, int>();
        foreach (var s in world.Settlements.Values)
        {
            if (s.OwnerClanId != clan.Id) continue;
            if (!world.Tiles.TryGetValue(s.TileId, out var t)) continue;
            settsByRegion[t.RegionId] = settsByRegion.GetValueOrDefault(t.RegionId) + 1;
        }
        if (settsByRegion.Count > 0) return PickTop(settsByRegion);

        if (membersByRegion.Count > 0) return PickTop(membersByRegion);

        return null;

        // local: highest count wins; tiebreak by lowest region id (stable, replay-safe).
        static int PickTop(Dictionary<int, int> d)
        {
            int bestRid = -1, bestN = -1;
            foreach (var kv in d)
            {
                if (kv.Value > bestN || (kv.Value == bestN && kv.Key < bestRid))
                { bestN = kv.Value; bestRid = kv.Key; }
            }
            return bestRid;
        }
    }

    /// <summary>Scale reach radius with clan combat strength — small clans expand 1 region
    /// at a time, empires can project several regions out. Log-scaled because realm tiers
    /// already grow ~30× each, so strength differences are multiplicative:
    ///   ≤ 100k       → 1 hop  (local clan)
    ///   100k–1M      → 2 hops (regional player)
    ///   1M–10M       → 3 hops (great house)
    ///   10M–100M     → 4 hops (empire)
    ///   100M+        → 5+     (continental hegemon)
    /// As wars reduce strength, reach naturally contracts and outposts beyond the new
    /// radius become unreachable for further expansion (and easier prey for neighbors).</summary>
    private static int ComputeHops(long combatStrength)
    {
        if (combatStrength <= 100_000) return 1;
        return 1 + (int)Math.Floor(Math.Log10(combatStrength / 100_000.0));
    }

    /// <summary>Kill `count` of `clan`'s adult cultivators (lowest realm first). Capped at a
    /// percentage of their cultivator pool. Returns actual deaths.</summary>
    /// <summary>The casualty pool for a clan = its WAR MUSTER (the marching elders), weakest first
    /// (lesser fighters fall before the champions). Phase 2b: deaths hit who actually fought, not the
    /// whole Foundation+ roster (non-marchers no longer die). Patriarch is NOT included — they survive
    /// war for now (a v1 simplification). Skips dead ids still lingering in ElderIds until the next
    /// ClanRoleSystem refresh.</summary>
    private static List<Character> MusterCasualtyVictims(GameWorld world, Clan clan, int kills)
    {
        var pool = new List<Character>(clan.ElderIds.Count);
        foreach (var id in clan.ElderIds)
            if (world.Characters.TryGetValue(id, out var c) && c.IsAlive) pool.Add(c);
        pool.Sort((a, b) => RealmCombatStrength(a.Realm, a.SubStage).CompareTo(RealmCombatStrength(b.Realm, b.SubStage)));
        if (kills < pool.Count) pool.RemoveRange(kills, pool.Count - kills);
        return pool;
    }

    private static int KillClanCultivators(GameWorld world, Clan clan, int count, double capPctOfCultivators, InGameDate today)
    {
        if (count <= 0) return 0;
        // Casualties hit the MUSTER (marching elders), capped to a fraction of it — O(elders).
        int pool = clan.ElderIds.Count;
        if (pool == 0) return 0;
        int cap = (int)Math.Ceiling(pool * capPctOfCultivators);
        int kills = Math.Min(count, Math.Max(1, cap));
        var victims = MusterCasualtyVictims(world, clan, kills);
        int killed = 0;
        foreach (var v in victims)
        {
            v.DeathDate = today; v.DeathCause = DeathCause.Violence;
            CharacterDeath.Process(world, v);
            killed++;
        }
        return killed;
    }

    private void AttemptCaravanRaid(GameWorld world, Clan raider, long raidStrength,
        Dictionary<int, long> strengthByClan, Dictionary<int, List<Business>> caravansByRegion,
        int dropTileId, Random rng, InGameDate today, SinDrift.AttackGoal goal)
    {
        // Diagnostic counter — see AttemptSettlementRaid for rationale.
        raider.CumulativeRaidAttempts++;

        // Proximity gate — only hit caravans whose home tile sits in a reachable region.
        // Cache lookup shared with AttemptSettlementRaid; populated lazily.
        if (!_reachCache.TryGetValue(raider.Id, out var reach))
        {
            reach = ComputeClanReach(world, raider);
            _reachCache[raider.Id] = reach;
        }
        if (reach.Count == 0) return;

        // Find target caravan: another clan's caravan business in a reachable region. Allies +
        // house-mates are hard-blocked. Iterates only caravans in the raider's reachable regions
        // (from the per-tick by-region cache) instead of scanning every business in the world.
        List<Business>? caravans = null;
        foreach (var region in reach)
        {
            if (!caravansByRegion.TryGetValue(region, out var inRegion)) continue;
            foreach (var b in inRegion)
            {
                if (b.OwnerClanId == raider.Id) continue;
                if (raider.AlliedClans.Contains(b.OwnerClanId)) continue;
                if (SameHouse(world, raider, b.OwnerClanId)) continue;   // intra-house non-aggression
                (caravans ??= new List<Business>()).Add(b);
            }
        }
        if (caravans is null || caravans.Count == 0) return;
        // Sort by id so the rng pick is deterministic regardless of region-set iteration order.
        caravans.Sort((x, y) => x.Id.CompareTo(y.Id));

        var biz = caravans[rng.Next(caravans.Count)];
        int ownerId = biz.OwnerClanId;
        if (!world.Clans.TryGetValue(ownerId, out var owner)) return;

        // Karma hit on every raid LAUNCHED (intent is demonic regardless of outcome).
        raider.Karma -= 10;

        // Defender strength = owner clan × (1 + caravan escort multiplier). Escort is +20%
        // per level (matches Village) — caravan formations + hired guards are a force multiplier
        // on whoever's defending the cargo, not a free strength bonus.
        long ownerStrength = strengthByClan.GetValueOrDefault(ownerId);
        long defenseStrength = (long)(ownerStrength * (1.0 + biz.Level * 0.20));
        int regionId = world.Tiles.TryGetValue(biz.LocationTileId, out var ct) ? ct.RegionId : -1;

        if (raidStrength > defenseStrength)
        {
            // Steal intercepted cargo — only the goods the caravan actually had on the road.
            // Modeled as the owner's inventory at the caravan's HOME tile (where it stages its
            // cargo). Bandits never touch the owner's other tiles. This caps loot at what the
            // caravan was carrying, not the owner's whole empire.
            // Diplomatic fallout: caravan raid is smaller than a settlement raid — -15 opinion.
            owner.AdjustOpinionOf(raider.Id, -15);
            SinDrift.OnRaidSuccess(raider, owner, goal);
            raider.BumpInteractionsWith(owner.Id);
            owner.BumpInteractionsWith(raider.Id);
            var ownerLocal = owner.GetOrCreateInventoryAt(biz.LocationTileId);
            int silverHere = ownerLocal.Of(world.Core.Silver);
            int silverTake = Math.Min(50_000, silverHere / 5);
            int silverStolen = Math.Min(silverTake, silverHere);
            if (silverStolen > 0) ownerLocal.TryRemove(world.Core.Silver, silverStolen);
            int foodHere = ownerLocal.Of(world.Core.Food);
            int foodStolen = Math.Min(200, foodHere);
            if (foodStolen > 0) ownerLocal.TryRemove(world.Core.Food, foodStolen);
            int clothHere = ownerLocal.Of(world.Core.Cloth);
            int clothStolen = Math.Min(100, clothHere);
            if (clothStolen > 0) ownerLocal.TryRemove(world.Core.Cloth, clothStolen);
            var loot = raider.GetOrCreateInventoryAt(dropTileId);
            if (silverStolen > 0)
            {
                loot.Add(world.Core.Silver, silverStolen);
                raider.CumulativeSilverFromBanditry += silverStolen;
                owner.CumulativeSilverLostToBanditry += silverStolen;
            }
            if (foodStolen > 0) loot.Add(world.Core.Food, foodStolen);
            if (clothStolen > 0) loot.Add(world.Core.Cloth, clothStolen);

            // Kill caravan manager (50% chance — they may escape).
            if (biz.ManagerCharacterId is int mgrId && world.Characters.TryGetValue(mgrId, out var mgr)
                && rng.NextDouble() < 0.5)
            {
                mgr.DeathDate = today;
                mgr.DeathCause = DeathCause.Violence;
                world.LogEvent($"Caravan master {mgr.FullName} ({owner.SurName} clan) was killed when their caravan was ambushed.");
                CharacterDeath.Process(world, mgr);
            }
            if (regionId >= 0)
            {
                raider.AdjustReputation(regionId, +5);
                owner.AdjustReputation(regionId, -3);
            }
            world.LogEvent($"{raider.SurName} clan ambushed a {owner.SurName} caravan: {silverStolen} silver + cargo taken.");
        }
        else
        {
            int killed = ApplyRaiderCasualties(world, raider, rng, today, 1, 3);
            raider.AdjustOpinionOf(owner.Id, -5);
            double defeatMargin = raidStrength > 0
                ? (double)(defenseStrength - raidStrength) / raidStrength
                : 1.0;
            SinDrift.OnRaidFailed(raider, owner, goal, defeatMargin);
            raider.BumpInteractionsWith(owner.Id);
            owner.BumpInteractionsWith(raider.Id);
            if (regionId >= 0) owner.AdjustReputation(regionId, +3);
            world.LogEvent($"{raider.SurName} clan's caravan ambush against {owner.SurName} clan failed ({killed} raiders slain).");
        }
    }

    /// <summary>Seize a non-caravan business from another clan BY FORCE — the single-business analogue
    /// of AttemptConquest (settlements). On a strength win the business (and its tile, if tile-based)
    /// changes owner and the old staff are purged. Caravans are excluded: they're robbed of cargo in
    /// AttemptCaravanRaid, never seized in place. Mirrors caravan-raid targeting + buyout's transfer.</summary>
    private void AttemptBusinessSeizure(GameWorld world, Clan raider, long raidStrength,
        Dictionary<int, long> strengthByClan, Dictionary<int, List<Business>> seizableBizByRegion,
        int dropTileId, Random rng, InGameDate today, SinDrift.AttackGoal goal)
    {
        raider.CumulativeRaidAttempts++;

        if (!_reachCache.TryGetValue(raider.Id, out var reach))
        {
            reach = ComputeClanReach(world, raider);
            _reachCache[raider.Id] = reach;
        }
        if (reach.Count == 0) return;

        // Candidate targets: another clan's non-caravan business in a reachable region. Allies +
        // house-mates hard-blocked (intra-house non-aggression).
        List<Business>? targets = null;
        foreach (var region in reach)
        {
            if (!seizableBizByRegion.TryGetValue(region, out var inRegion)) continue;
            foreach (var b in inRegion)
            {
                if (b.OwnerClanId == raider.Id) continue;
                if (raider.AlliedClans.Contains(b.OwnerClanId)) continue;
                if (SameHouse(world, raider, b.OwnerClanId)) continue;
                (targets ??= new List<Business>()).Add(b);
            }
        }
        if (targets is null || targets.Count == 0) return;
        targets.Sort((x, y) => x.Id.CompareTo(y.Id));   // deterministic pick

        var biz = targets[rng.Next(targets.Count)];
        int ownerId = biz.OwnerClanId;
        if (!world.Clans.TryGetValue(ownerId, out var owner)) return;

        raider.Karma -= 30;   // between a caravan raid (-10) and a settlement conquest (-100).

        // Defender = owner clan strength, lightly boosted by the business level (entrenched operation).
        long ownerStrength = strengthByClan.GetValueOrDefault(ownerId);
        long defenseStrength = (long)(ownerStrength * (1.0 + biz.Level * 0.10));
        int regionId = world.Tiles.TryGetValue(biz.LocationTileId, out var ct) ? ct.RegionId : -1;

        if (raidStrength > defenseStrength)
        {
            owner.AdjustOpinionOf(raider.Id, -40);
            SinDrift.OnRaidSuccess(raider, owner, goal);
            raider.BumpInteractionsWith(owner.Id);
            owner.BumpInteractionsWith(raider.Id);

            // Loot silver staged at the business's tile (capped — just this operation's till).
            var ownerLocal = owner.GetOrCreateInventoryAt(biz.LocationTileId);
            int silverHere = ownerLocal.Of(world.Core.Silver);
            int silverStolen = Math.Min(100_000, silverHere / 4);
            if (silverStolen > 0)
            {
                ownerLocal.TryRemove(world.Core.Silver, silverStolen);
                var loot = raider.GetOrCreateInventoryAt(dropTileId);
                loot.Add(world.Core.Silver, silverStolen);
                raider.CumulativeSilverFromBanditry += silverStolen;
                owner.CumulativeSilverLostToBanditry += silverStolen;
            }

            // Kill the manager (50% — may escape); evict workers to idle (a single-business seizure
            // is less bloody than a settlement sack — workers aren't slaughtered, just displaced).
            if (biz.ManagerCharacterId is int mgrId && world.Characters.TryGetValue(mgrId, out var mgr)
                && rng.NextDouble() < 0.5)
            {
                mgr.DeathDate = today; mgr.DeathCause = DeathCause.Violence;
                CharacterDeath.Process(world, mgr);
            }
            foreach (var wid in biz.WorkerCharacterIds.ToList())
                if (world.Characters.TryGetValue(wid, out var w)) w.Job = Job.Idle;
            biz.WorkerCharacterIds.Clear();

            SeizeBusinessOwnership(world, biz, fromClanId: ownerId, toClan: raider);

            if (regionId >= 0) { raider.AdjustReputation(regionId, +4); owner.AdjustReputation(regionId, -3); }
            world.CumulativeBusinessSeizures++;
            world.LogEvent($"{raider.SurName} clan seized a {BusinessKinds.Display(biz.Kind)} from {owner.SurName} clan by force.");
            ApplyRaiderCasualties(world, raider, rng, today, 1, 3);
        }
        else
        {
            int killed = ApplyRaiderCasualties(world, raider, rng, today, 1, 4);
            raider.AdjustOpinionOf(owner.Id, -5);
            double defeatMargin = raidStrength > 0 ? (double)(defenseStrength - raidStrength) / raidStrength : 1.0;
            SinDrift.OnRaidFailed(raider, owner, goal, defeatMargin);
            raider.BumpInteractionsWith(owner.Id);
            owner.BumpInteractionsWith(raider.Id);
            if (regionId >= 0) owner.AdjustReputation(regionId, +3);
            world.LogEvent($"{raider.SurName} clan's attempt to seize a {owner.SurName} {BusinessKinds.Display(biz.Kind)} failed ({killed} attackers slain).");
        }
    }

    /// <summary>Force-transfer a business's ownership (no payment). Mirrors the transfer half of
    /// PlayerActions.OfferToBuyBusiness: index move, manager clear, settlement-slot re-lease + rent
    /// recalc, tile handover for tile-based biz, and display rename.</summary>
    private static void SeizeBusinessOwnership(GameWorld world, Business biz, int fromClanId, Clan toClan)
    {
        world.RecordBusinessTransfer(biz.Id, fromClanId, toClan.Id, seized: true);
        world.UpdateBusinessOwner(biz, fromClanId, toClan.Id);
        biz.OwnerClanId = toClan.Id;
        biz.ManagerCharacterId = null;
        if (biz.LocationSettlementId is int sid && world.Settlements.TryGetValue(sid, out var sett))
        {
            if (biz.LocationSlotIndex is int slot && sett.LeasedSlots.ContainsKey(slot))
                sett.LeasedSlots[slot] = toClan.Id;
            biz.MonthlyRent = sett.OwnerClanId == toClan.Id ? 0 : BusinessKinds.MonthlyRent(biz.Kind, sett.Kind);
        }
        if (biz.LocationKind == BusinessLocationKind.OwnedTile
            && world.Tiles.TryGetValue(biz.LocationTileId, out var bizTile) && bizTile.OwnerClanId == fromClanId)
        {
            if (world.Clans.TryGetValue(fromClanId, out var from)) from.OwnedTileIds.Remove(biz.LocationTileId);
            toClan.OwnedTileIds.Add(biz.LocationTileId);
            bizTile.OwnerClanId = toClan.Id;
        }
        if (biz.LocationSettlementId is int sidName && world.Settlements.TryGetValue(sidName, out var settName))
            biz.Name = $"{toClan.SurName} {BusinessKinds.Display(biz.Kind)} ({settName.Name})";
    }

    /// <summary>Settlement defense multiplier — applied to the owner clan's combat strength.
    /// Walls amplify defenders rather than replace them: a clan with zero cultivators in a max
    /// City still has zero defense, but a clan with serious cultivators defending their City
    /// lv 3 fights at 4× their normal effective strength.</summary>
    internal static double SettlementDefenseMultiplier(Settlement s)
    {
        double perLevel = s.Kind switch
        {
            World.SettlementKind.City => 1.00,   // +100% per level → ×4 at lv 3
            World.SettlementKind.Town => 0.50,   // +50%  per level → ×2.5 at lv 3
            _ => 0.20,                            // Village: +20%/lv → ×1.6 at lv 3
        };
        return perLevel * s.DefenseLevel;
    }

    /// <summary>Compact display formatter for big strength numbers. Late-realm cultivators
    /// dwarf 6+ digit values so the raw integer is unreadable in logs and charts. Renders
    /// e.g. 12345 → "12.3K", 5_500_000 → "5.5M", 30_000_000_000 → "30.0B".</summary>
    public static string FormatStrength(long s)
    {
        if (s < 1_000) return s.ToString();
        if (s < 1_000_000) return $"{s / 1_000.0:F1}K";
        if (s < 1_000_000_000) return $"{s / 1_000_000.0:F1}M";
        if (s < 1_000_000_000_000L) return $"{s / 1_000_000_000.0:F1}B";
        return $"{s / 1_000_000_000_000.0:F1}T";
    }

    /// <summary>Pick cultivators from the raider clan to die in the failed raid. Lowest realm
    /// dies first — high-realm cultivators are presumed to escape.</summary>
    private static int ApplyRaiderCasualties(GameWorld world, Clan raider, Random rng, InGameDate today, int minKills, int maxKills)
    {
        int kills = rng.Next(minKills, maxKills + 1);
        if (kills <= 0) return 0;
        // Casualties hit the raider's MUSTER (its marching elders), weakest first — not the whole roster.
        var victims = MusterCasualtyVictims(world, raider, kills);
        int killed = 0;
        foreach (var v in victims)
        {
            v.DeathDate = today;
            v.DeathCause = DeathCause.Violence;
            CharacterDeath.Process(world, v);
            killed++;
        }
        return killed;
    }

    /// <summary>Per-realm base strength (Early-stage). Mid is 3×, Late is 8×, Peak is 10× the
    /// Early baseline within a realm. Between realms, each rung is ~30× the previous Peak — so
    /// a single high-realm cultivator decisively outweighs an entire low-realm clan. Max:
    /// DaoLord-Peak = 300B, well under long.MaxValue (9.2 × 10^18).</summary>
    internal static long RealmCombatStrength(CultivationRealm r, CultivationSubStage s)
    {
        long baseStrength = r switch
        {
            CultivationRealm.FoundationEstablishment => 1L,
            CultivationRealm.CoreFormation           => 30L,
            CultivationRealm.NascentSoul             => 1_000L,
            CultivationRealm.SpiritSevering          => 30_000L,
            CultivationRealm.DaoSeeking              => 1_000_000L,
            CultivationRealm.ImmortalAscension       => 30_000_000L,
            CultivationRealm.TrueImmortal            => 1_000_000_000L,
            CultivationRealm.DaoLord                 => 30_000_000_000L,
            _ => 0L,
        };
        if (baseStrength == 0L) return 0L;
        int subMul = s switch
        {
            CultivationSubStage.Early => 1,
            CultivationSubStage.Mid   => 3,
            CultivationSubStage.Late  => 8,
            CultivationSubStage.Peak  => 10,
            _ => 1,
        };
        return baseStrength * subMul;
    }

    private static int MonthIndex(InGameDate d) => d.Year * InGameDate.MonthsPerYear + (d.Month - 1);
}
