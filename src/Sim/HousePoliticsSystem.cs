using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Annual political layer over the existing Clan diplomacy. Handles:
///
///   1. HOUSE FOUNDING. A Clan can declare a House if it meets EITHER path:
///        • POWERHOUSE — a member in the top 5% of the world by realm-weighted
///          combat strength (one apex individual earns the title), OR
///        • PEER STRENGTH — the Clan's whole-clan combat strength is at least the
///          average combat strength of the Houses already in existence (a lineage
///          collectively as strong as a typical House, even with no single apex
///          cultivator — e.g. a clan fielding many Core-tier members).
///      No size or region-cap gates. Most Clans meet neither and stay independent.
///
///   2. HOUSE DISSOLUTION. A House stays healthy while its ruling Clan still meets
///      either founding path. When the ruling Clan dissolves OR drops below BOTH bars
///      (no powerhouse AND below the average-House strength), succession kicks in:
///      a branch/vassal that itself qualifies takes the seat; if none qualifies the
///      House fully dissolves and its members revert to independent (HouseId cleared).
///      The House record moves to world.DissolvedHouses for narrative reference.
///
/// Doesn't replace ClanDiplomacySystem — that still runs Clan-to-Clan opinion
/// dynamics. This system operates at the House-to-House political layer.
/// </summary>
public sealed class HousePoliticsSystem : ISimulationSystem, ITimedSystem
{
    public bool RunDuringWarmup => false;
    private int _lastYearProcessed = int.MinValue;

    /// <summary>Percentile threshold a Clan member must meet on world-wide combat strength
    /// to count as a "powerhouse" — anchors the House's claim to authority. 0.95 = top 5%
    /// of all living cultivators. Tied to the absolute distribution (not per-region) so
    /// founding a House is a world-scale achievement, not just being big locally.</summary>
    private const double FoundingPercentile = 0.95;

    // ── Voluntary vassalage knobs ──
    /// <summary>Protection path: a clan whose combat strength is below this fraction of the
    /// strongest House in its region is "vulnerable" enough to seek shelter.</summary>
    private const double ProtectionWeaknessRatio = 0.25;
    /// <summary>Protection path: proud clans (Pride above this) refuse to bow.</summary>
    private const int ProtectionPrideCeiling = 55;
    /// <summary>Friendship path: opinion of a stronger House's ruling clan needed to join it
    /// willingly. Mirrors ClanDiplomacySystem.AllyOpinionThreshold (60).</summary>
    private const int FriendshipOpinionThreshold = 60;

    // ── Vassal loyalty knobs ("values and dynamics can change.") ──
    // Loyalty is a LOGICAL cost/benefit ledger (protection vs tribute vs autonomy); opinion is the
    // EMOTIONAL track. The two blend by how emotional the clan is (its hot sins): a cold clan trusts
    // the ledger, a hot clan follows its opinion. Below DefectionThreshold a vassal walks out.
    /// <summary>Loyalty eases toward its computed target by at most this many points per year, so
    /// the bond has momentum instead of snapping with volatile opinion.</summary>
    private const int LoyaltyMaxStepPerYear = 8;
    /// <summary>Greed at/above which a ruler is "greedy"; tribute harshness above this drags the
    /// logical ledger down (mirrors HouseEconomySystem's greedy-tribute pivot).</summary>
    private const int LoyaltyGreedPivot = 50;
    /// <summary>Loyalty below this (0..100) → the vassal breaks away and reverts to independent.</summary>
    private const int DefectionThreshold = 30;
    /// <summary>Both sides' opinion drops by this when a vassal defects — they part on bad terms,
    /// which (with the lord-acceptance gate) stops an immediate crawl-back to the same House.</summary>
    private const int DepartureOpinionPenalty = 25;
    /// <summary>A lord refuses to take in a clan whose opinion-of (from the lord) is below this —
    /// you don't shelter someone you despise (e.g. a clan that just defected from you).</summary>
    private const int LordAcceptanceOpinionFloor = -30;

    public string PerfPrefix => "housePol";
    public Dictionary<string, double> PhaseTimingsMs { get; } = new();

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        if (to.Year == _lastYearProcessed) return;
        _lastYearProcessed = to.Year;
        using var _perf = PhaseTimingsMs.Measure("House politics annual", world.PerfEnabled);

        // Refresh existing vassal bonds first — scores last year's stable membership — then let any
        // whose loyalty has collapsed walk out. Vassals that join (or rulers demoted to vassal)
        // later this tick keep their freshly-seeded 50.
        UpdateVassalLoyalty(world);
        ProcessVassalDefections(world, to);

        // Compute the two founding bars once per year, before any founding/dissolution shifts
        // the House set — so both passes judge against the same fixed thresholds:
        //   • powerhouseThreshold — top-5% individual combat strength (apex-cultivator path).
        //   • avgHouseCombat      — mean whole-House combat across existing Houses (peer path).
        long powerhouseThreshold = ComputePowerhouseThreshold(world);
        double avgHouseCombat = ComputeAvgHouseCombat(world);

        DissolveOrSuccede(world, to, powerhouseThreshold, avgHouseCombat);
        TryFoundHouses(world, to, powerhouseThreshold, avgHouseCombat);
        // After founding (so a clan that can stand alone does), let remaining unhoused clans
        // seek a patron House — by friendship (likes a stronger neighbour) or protection (weak
        // + humble, sheltering under the regional power).
        TryVoluntaryVassalage(world, to);
    }

    /// <summary>Annual refresh of every vassal's loyalty (0..100). Loyalty eases (capped step, so it
    /// has momentum) toward a target that BLENDS two tracks by how emotional the clan is:
    ///
    ///   • LOGICAL LEDGER — a cold cost/benefit score: protection from a stronger liege (+), tribute
    ///     harshness sharpened by the ruler's and the vassal's own Greed (−), and how the bond formed
    ///     (war vassals surrendered their land, so they start lower; voluntary ones warmer).
    ///   • OPINION — the emotional track (the vassal's [-100,100] opinion of the ruler, mapped to
    ///     0..100). Every action in the sim already moves this.
    ///
    /// emotionality e = (Wrath+Pride+Envy)/300 ∈ [0,1]: target = (1−e)·ledger + e·opinion. A cold,
    /// calculating clan (low hot-sins) trusts the ledger; a hot one follows its feelings. Branches
    /// are excluded — their cohesion rides on blood + opinion-of-ruler instead.</summary>
    private static void UpdateVassalLoyalty(GameWorld world)
    {
        foreach (var house in world.Houses.Values)
        {
            if (!world.Clans.TryGetValue(house.RulingClanId, out var ruler) || ruler.DissolvedDay.HasValue)
                continue;
            long rulerStrength = ruler.CombatStrength;
            foreach (var vid in house.VassalClanIds)
            {
                if (!world.Clans.TryGetValue(vid, out var vassal) || vassal.DissolvedDay.HasValue) continue;

                // ── Logical ledger ──
                // Baseline + protection are deliberately NOT so high that a fully-resented vassal
                // (opinion → 0) still floors above the defection line: with base 45 and protection
                // capped at +12, a well-protected bond tops out ~62, so once opinion is ground out
                // an emotional vassal's blended target can dip below 30 and it walks. Well-treated
                // vassals (high opinion) stay far above regardless.
                double ledger = 45.0;
                // Protection: ratio 1 (equal) → 0; ratio ≥ ~2.5 → +12; vassal stronger → negative.
                double ratio = vassal.CombatStrength <= 0 ? 4.0 : (double)rulerStrength / vassal.CombatStrength;
                ledger += Math.Clamp((ratio - 1.0) * 8.0, -20.0, 12.0);
                // How the bond formed (autonomy given up).
                ledger += house.VassalOrigins.TryGetValue(vid, out var origin)
                    ? origin switch
                      {
                          VassalOrigin.Voluntary => 5.0,
                          VassalOrigin.War => -10.0,
                          VassalOrigin.Demoted => -5.0,
                          _ => 0.0,
                      }
                    : 0.0;
                // Tribute burden: ruler harshness (greedy → gross-skim) × the vassal's own sensitivity
                // to losing money (greedy vassals resent paying more). Up to ~-30.
                double rulerHarsh = Math.Max(0, ruler.Greed - LoyaltyGreedPivot) / 50.0;   // 0..1
                double vassalSensitivity = 0.5 + vassal.Greed / 100.0;                     // 0.5..1.5
                ledger -= rulerHarsh * vassalSensitivity * 20.0;
                ledger = Math.Clamp(ledger, 0.0, 100.0);

                // ── Emotional track + sin-weighted blend ──
                double e = Math.Clamp((vassal.Wrath + vassal.Pride + vassal.Envy) / 300.0, 0.0, 1.0);
                double opinionMapped = 50.0 + vassal.OpinionFor(house.RulingClanId) / 2.0;  // [-100,100]→[0,100]
                double target = (1.0 - e) * ledger + e * opinionMapped;

                int targetClamped = (int)Math.Round(Math.Clamp(target, 0.0, 100.0));
                int cur = house.VassalLoyalty.TryGetValue(vid, out var lv) ? lv : 50;
                int step = Math.Clamp(targetClamped - cur, -LoyaltyMaxStepPerYear, LoyaltyMaxStepPerYear);
                house.VassalLoyalty[vid] = Math.Clamp(cur + step, 0, 100);
            }
        }
    }

    /// <summary>Any vassal whose loyalty has fallen below <see cref="DefectionThreshold"/> breaks
    /// away and reverts to an independent clan (keeps whatever it currently holds — war vassals long
    /// since ceded their land, so they leave near-landless). Both sides' opinion takes a hit, so the
    /// lord-acceptance gate in <see cref="TryVoluntaryVassalage"/> won't let them crawl straight back.</summary>
    private static void ProcessVassalDefections(GameWorld world, InGameDate today)
    {
        foreach (var house in world.Houses.Values)
        {
            if (house.VassalClanIds.Count == 0) continue;
            // Collect first — we mutate the vassal list while processing.
            List<int>? leaving = null;
            foreach (var vid in house.VassalClanIds)
            {
                int loy = house.VassalLoyalty.TryGetValue(vid, out var l) ? l : 50;
                if (loy < DefectionThreshold) (leaving ??= new List<int>()).Add(vid);
            }
            if (leaving is null) continue;

            foreach (var vid in leaving)
            {
                if (world.Clans.TryGetValue(vid, out var vassal))
                {
                    vassal.AdjustOpinionOf(house.RulingClanId, -DepartureOpinionPenalty);
                    if (world.Clans.TryGetValue(house.RulingClanId, out var ruler))
                        ruler.AdjustOpinionOf(vid, -DepartureOpinionPenalty);
                    vassal.HouseId = null;
                    house.LogEvent(today.Year, $"{vassal.SurName} clan #{vid} broke away — loyalty collapsed. Now independent.");
                    world.LogEvent($"{vassal.SurName} clan #{vid} broke away from House {house.Name} (#{house.Id}) — loyalty collapsed (Y{today.Year}). Now independent.");
                }
                house.VassalClanIds.Remove(vid);
                house.VassalLoyalty.Remove(vid);
                house.VassalOrigins.Remove(vid);
            }
        }
    }

    /// <summary>Mean whole-House combat strength across all currently-active Houses. Returns 0
    /// when no Houses exist yet — in that state the peer-strength founding path is closed and
    /// only the powerhouse path can seed the very first Houses.</summary>
    private static double ComputeAvgHouseCombat(GameWorld world)
    {
        if (world.Houses.Count == 0) return 0;
        long total = 0;
        foreach (var house in world.Houses.Values)
            total += HouseCombatStrength(world, house);
        return (double)total / world.Houses.Count;
    }

    /// <summary>Whole-House combat strength: the maintained CombatStrength of the ruling Clan
    /// plus every living branch and vassal Clan. Clan.CombatStrength is refreshed annually by
    /// NpcEventSystem (which runs before this system), so it's current here.</summary>
    private static long HouseCombatStrength(GameWorld world, House house)
    {
        long sum = 0;
        if (world.Clans.TryGetValue(house.RulingClanId, out var ruling) && !ruling.DissolvedDay.HasValue)
            sum += ruling.CombatStrength;
        foreach (var bid in house.BranchClanIds)
            if (world.Clans.TryGetValue(bid, out var b) && !b.DissolvedDay.HasValue) sum += b.CombatStrength;
        foreach (var vid in house.VassalClanIds)
            if (world.Clans.TryGetValue(vid, out var v) && !v.DissolvedDay.HasValue) sum += v.CombatStrength;
        return sum;
    }

    /// <summary>A Clan is House-worthy if it meets EITHER founding path:
    ///   • POWERHOUSE — a living member in the world's top 5% by individual combat strength, OR
    ///   • PEER STRENGTH — whole-clan combat strength ≥ the average combat strength of existing
    ///     Houses (collectively as strong as a typical House, without a single apex individual).
    /// avgHouseCombat ≤ 0 means no Houses exist yet, so only the powerhouse path is open.</summary>
    private static bool ClanQualifies(GameWorld world, Clan clan, long threshold, double avgHouseCombat)
    {
        if (ClanHasPowerhouse(world, clan, threshold)) return true;
        return avgHouseCombat > 0 && clan.CombatStrength >= avgHouseCombat;
    }

    /// <summary>Walk all living characters' combat strength, sort, return the value at the
    /// FoundingPercentile (95th) cutoff. Returns long.MaxValue if no cultivators exist
    /// (no one qualifies → no houses can form).</summary>
    private static long ComputePowerhouseThreshold(GameWorld world)
    {
        var strengths = new List<long>();
        foreach (var c in world.LivingCharacters)
        {
            if (c.Realm < CultivationRealm.QiRefining) continue;
            long s = BanditrySystem.RealmCombatStrength(c.Realm, c.SubStage);
            if (s > 0) strengths.Add(s);
        }
        if (strengths.Count == 0) return long.MaxValue;
        strengths.Sort();
        int idx = (int)System.Math.Floor(strengths.Count * FoundingPercentile);
        if (idx >= strengths.Count) idx = strengths.Count - 1;
        return strengths[idx];
    }

    /// <summary>True iff this Clan currently has at least one living member whose combat
    /// strength meets the world's top-5% powerhouse threshold.</summary>
    private static bool ClanHasPowerhouse(GameWorld world, Clan clan, long threshold)
    {
        foreach (var c in world.CharactersOf(clan.Id))
        {
            if (!c.IsAlive) continue;
            if (c.Realm < CultivationRealm.QiRefining) continue;
            if (BanditrySystem.RealmCombatStrength(c.Realm, c.SubStage) >= threshold) return true;
        }
        return false;
    }

    /// <summary>Dissolution + succession pass — for each living House:
    ///   1. Ruling clan dissolved OR no longer House-worthy (fails BOTH founding paths) → trigger.
    ///   2. Look for a successor among branches + vassals: any clan that is itself House-worthy.
    ///   3. If exactly one candidate → they take over (RulingClanId updated, others stay in house).
    ///   4. If multiple candidates → strongest by whole-clan combat wins, others stay as vassals.
    ///   5. If no candidates → fully dissolve (vassals + branches revert to independent).
    /// The previous ruling clan (if still alive but no longer worthy) becomes a vassal under
    /// the new ruling clan.</summary>
    private static void DissolveOrSuccede(GameWorld world, InGameDate today, long threshold, double avgHouseCombat)
    {
        foreach (var (hid, house) in world.Houses.ToList())
        {
            bool rulingDissolved = !world.Clans.TryGetValue(house.RulingClanId, out var ruling)
                                || ruling.DissolvedDay.HasValue;
            bool rulingWorthy = !rulingDissolved && ClanQualifies(world, ruling!, threshold, avgHouseCombat);
            if (!rulingDissolved && rulingWorthy) continue;   // house is fine, no trigger

            // Need a successor. Gather all branches + vassals (NOT the ruling clan, which is
            // either dissolved or no longer House-worthy). Each must:
            //   • not be dissolved
            //   • itself qualify (powerhouse OR peer-strength). Ranked by whole-clan combat.
            var candidates = new List<(Clan clan, long power)>();
            void Consider(int cid)
            {
                if (cid == house.RulingClanId) return;
                if (!world.Clans.TryGetValue(cid, out var c) || c.DissolvedDay.HasValue) return;
                if (ClanQualifies(world, c, threshold, avgHouseCombat)) candidates.Add((c, c.CombatStrength));
            }
            foreach (var bid in house.BranchClanIds) Consider(bid);
            foreach (var vid in house.VassalClanIds) Consider(vid);

            if (candidates.Count == 0)
            {
                FullyDissolveHouse(world, hid, house, today, reason:
                    rulingDissolved ? "ruling clan dissolved" : "ruling clan no longer House-worthy");
                continue;
            }

            // Pick the strongest candidate by whole-clan combat strength. Ties broken by clan id
            // (deterministic for replay). "Going to war" is collapsed to "strongest wins" —
            // a real war-resolution flow could be wired later.
            candidates.Sort((a, b) =>
            {
                int c = b.power.CompareTo(a.power);
                return c != 0 ? c : a.clan.Id.CompareTo(b.clan.Id);
            });
            var winner = candidates[0].clan;

            // Promote: winner becomes new ruling clan. Old ruling clan (if still alive) becomes
            // a vassal. Lists are updated to keep "in-house" membership consistent.
            int oldRulerId = house.RulingClanId;
            house.RulingClanId = winner.Id;
            house.BranchClanIds.Remove(winner.Id);
            house.VassalClanIds.Remove(winner.Id);
            if (!rulingDissolved && ruling is not null)
            {
                // Old ruler still alive but lost its claim → demoted to vassal of the new ruler.
                if (!house.VassalClanIds.Contains(oldRulerId) && !house.BranchClanIds.Contains(oldRulerId))
                    house.VassalClanIds.Add(oldRulerId);
                house.VassalOrigins[oldRulerId] = VassalOrigin.Demoted;   // distinguishes ex-rulers in reporting
                // ruling.HouseId stays the same; they're still in the house, just no longer ruling.
            }
            winner.HouseId = hid;   // ensure consistent (should already be set)
            house.LogEvent(today.Year, $"Succession: {winner.SurName} clan #{winner.Id} took the seat from #{oldRulerId} ({(rulingDissolved ? "previous ruler died out" : "previous ruler demoted to vassal")}).");
            world.LogEvent($"House {house.Name} (#{hid}) succession: {winner.SurName} clan #{winner.Id} takes the seat ({(rulingDissolved ? "previous ruler dissolved" : "previous ruler no longer House-worthy")}).");

            // If the MAIN family actually died out (not just demoted), its cadet branches stop being
            // branches — the successor is the new main line, and the rest are freed to independence.
            if (rulingDissolved)
                EmancipateBranches(world, house, today);
        }
    }

    /// <summary>The main (ruling) family of this House has died out. Its cadet BRANCH clans stop
    /// being branches: each living one is released to an independent clan (HouseId cleared, dropped
    /// from the branch roster), free to stand alone or found its own House — blood ties to the dead
    /// main line no longer bind them to whoever took the seat. Vassals are untouched (sworn outsiders,
    /// not branches of the dead family). The successor has already been removed from BranchClanIds,
    /// so it is never emancipated here.</summary>
    private static void EmancipateBranches(GameWorld world, House house, InGameDate today)
    {
        if (house.BranchClanIds.Count == 0) return;
        int freed = 0;
        foreach (var bid in house.BranchClanIds)
            if (world.Clans.TryGetValue(bid, out var br) && !br.DissolvedDay.HasValue)
            { br.HouseId = null; freed++; }
        house.BranchClanIds.Clear();
        if (freed > 0)
        {
            house.LogEvent(today.Year, $"Main line died out — {freed} branch(es) emancipated to independent clans.");
            world.LogEvent($"House {house.Name} (#{house.Id}): main line died out — {freed} branch(es) became independent.");
        }
    }

    /// <summary>Tear down a house entirely. First clean up the DEAD: any memberless branch/vassal
    /// is folded (assets + MortalPop) into the strongest LIVING member rather than released as an
    /// independent ghost clan — same principle as HouseEconomySystem's annual cleanup, applied at
    /// the moment of collapse so a dying house doesn't spew dead shells into the world. Then the
    /// surviving members (ruler + living branches/vassals) revert to independent (HouseId cleared)
    /// and the house record moves to world.DissolvedHouses with a timestamp.</summary>
    private static void FullyDissolveHouse(GameWorld world, int hid, House house, InGameDate today, string reason)
    {
        // Pick a host for the dead: the strongest LIVING member, preferring the ruling clan on ties.
        Clan? host = null; long hostStrength = long.MinValue;
        foreach (var cid in EnumerateMembers(house))
        {
            if (!world.Clans.TryGetValue(cid, out var c) || c.DissolvedDay.HasValue) continue;
            if (!world.CharactersOf(cid).Any(m => m.IsAlive)) continue;     // must have living members to host
            long s = c.CombatStrength * 2 + (cid == house.RulingClanId ? 1 : 0);
            if (s > hostStrength) { hostStrength = s; host = c; }
        }
        if (host is not null)
        {
            foreach (var cid in EnumerateMembers(house).ToList())
            {
                if (cid == host.Id) continue;
                if (!world.Clans.TryGetValue(cid, out var c) || c.DissolvedDay.HasValue) continue;
                // Cultivators OR a living mortal pop → survive to independence (a mortal-only clan can
                // still regrow cultivators via ghost-recruit; don't erase it just because the house fell).
                if (world.CharactersOf(cid).Any(m => m.IsAlive) || c.MortalPop.Total > 0) continue;
                ClanMergeSystem.Merge(world, absorbed: c, host: host, today.Year, reason: "absorbed at house dissolution");
                house.BranchClanIds.Remove(cid);
                house.VassalClanIds.Remove(cid);
                house.VassalLoyalty.Remove(cid);
                house.VassalOrigins.Remove(cid);
            }
        }

        // Release the survivors to independence (absorbed clans are already retired, so the
        // TryGetValue guards simply skip them).
        if (world.Clans.TryGetValue(house.RulingClanId, out var ruling))
            ruling.HouseId = null;
        foreach (var bid in house.BranchClanIds)
            if (world.Clans.TryGetValue(bid, out var branch)) branch.HouseId = null;
        foreach (var vid in house.VassalClanIds)
            if (world.Clans.TryGetValue(vid, out var vassal)) vassal.HouseId = null;

        house.LogEvent(today.Year, $"House dissolved — {reason}.");
        house.DissolvedDay = today.TotalDays;
        world.Houses.Remove(hid);
        // SLIM the dead house's transient membership before archiving it — a dissolved house has no
        // members, so these are dead weight that would otherwise accumulate in DissolvedHouses for
        // the whole sim (same leak pattern as clans, smaller). The narrative Events + identity
        // scalars (Name, RulingClanId, FoundedYear, DissolvedDay) are KEPT for the genealogy report.
        house.BranchClanIds.Clear();
        house.VassalClanIds.Clear();
        house.VassalLoyalty.Clear();
        house.VassalOrigins.Clear();
        world.DissolvedHouses[hid] = house;
        world.LogEvent($"House {house.Name} (#{hid}) dissolved — {reason}.");
    }

    /// <summary>Ruler + branch + vassal clan ids of a house (ruler first).</summary>
    private static IEnumerable<int> EnumerateMembers(House house)
    {
        yield return house.RulingClanId;
        foreach (var b in house.BranchClanIds) yield return b;
        foreach (var v in house.VassalClanIds) yield return v;
    }

    /// <summary>Annual pass — any Clan not yet in a House that is House-worthy (a top-5%
    /// powerhouse member OR whole-clan combat ≥ the average existing-House strength) founds one.
    /// No size requirement, no region cap, no minimum cultivator count. Most clans meet neither
    /// bar, so most never qualify.</summary>
    private static void TryFoundHouses(GameWorld world, InGameDate today, long threshold, double avgHouseCombat)
    {
        foreach (var clan in world.Clans.Values)
        {
            if (clan.DissolvedDay.HasValue) continue;
            if (clan.HouseId.HasValue) continue;
            if (!ClanQualifies(world, clan, threshold, avgHouseCombat)) continue;
            FoundHouseForClan(world, clan, today);
        }
    }

    // Old helpers (IsRulingClan, ClanSize, HasCoreFormationMember, TopMemberStrength) removed —
    // the founding rule doesn't use clan size or per-region house counts, and succession now
    // ranks by whole-clan combat. Eligibility check is ClanQualifies() above.

    /// <summary>Attempt to spontaneously found a House for this Clan RIGHT NOW (used by
    /// BanditrySystem when a defender wants to surrender but the raider has no House).
    /// Same eligibility as the annual pass: clan must be House-worthy (top-5% powerhouse member
    /// OR whole-clan combat ≥ average existing-House strength). Recomputes both bars inline;
    /// called rarely enough that this isn't a perf concern. Returns the new House if founded,
    /// null otherwise.</summary>
    public static House? TryFoundHouseInline(GameWorld world, Clan clan, InGameDate today)
    {
        if (clan.HouseId.HasValue) return world.Houses.GetValueOrDefault(clan.HouseId.Value);
        if (clan.DissolvedDay.HasValue) return null;

        long threshold = ComputePowerhouseThreshold(world);
        double avgHouseCombat = ComputeAvgHouseCombat(world);
        if (!ClanQualifies(world, clan, threshold, avgHouseCombat)) return null;

        FoundHouseForClan(world, clan, today);
        return clan.HouseId is int hid && world.Houses.TryGetValue(hid, out var newHouse) ? newHouse : null;
    }

    /// <summary>Bind a Clan into a House as a sworn vassal — the shared structural step used by
    /// BOTH the war path (BanditrySystem.AcceptSurrender) and the voluntary path
    /// (TryVoluntaryVassalage below). Sets HouseId, registers in VassalClanIds, seeds loyalty,
    /// and records how they joined (war/voluntary). Callers apply their own sin/opinion/settlement
    /// flavor around this. Idempotent — re-binding an existing vassal just refreshes the records.</summary>
    public static void MakeVassal(GameWorld world, House house, Clan vassal, VassalOrigin origin, InGameDate today)
    {
        vassal.HouseId = house.Id;
        house.BranchClanIds.Remove(vassal.Id);              // a vassal is never also a branch
        if (!house.VassalClanIds.Contains(vassal.Id))
            house.VassalClanIds.Add(vassal.Id);
        house.VassalLoyalty[vassal.Id] = 50;
        house.VassalOrigins[vassal.Id] = origin;
        string kind = origin == VassalOrigin.War ? "war" : origin == VassalOrigin.Demoted ? "demoted ex-ruler" : "voluntary";
        house.LogEvent(today.Year, $"{vassal.SurName} clan #{vassal.Id} joined as a {kind} vassal.");
    }

    /// <summary>Annual pass — unhoused clans may swear fealty to a stronger neighbouring House,
    /// keeping ALL their settlements (contrast war vassals, who lose theirs). Two triggers:
    ///   • FRIENDSHIP — the clan strongly likes (opinion ≥ 60) a stronger House's ruling clan.
    ///   • PROTECTION — the clan is weak (well below the regional power) and humble (low Pride),
    ///     sheltering under the strongest non-hostile House in its region.
    /// Houses are bucketed by their ruling clan's home region so each clan only weighs local
    /// powers. Friendship wins over protection when both apply.</summary>
    private static void TryVoluntaryVassalage(GameWorld world, InGameDate today)
    {
        // Bucket living Houses by their ruling clan's home region.
        var housesByRegion = new Dictionary<int, List<House>>();
        foreach (var house in world.Houses.Values)
        {
            if (!world.Clans.TryGetValue(house.RulingClanId, out var ruler) || ruler.DissolvedDay.HasValue) continue;
            int rid = ruler.HomeRegionId;
            if (rid < 0) continue;
            if (!housesByRegion.TryGetValue(rid, out var lst)) housesByRegion[rid] = lst = new List<House>();
            lst.Add(house);
        }
        if (housesByRegion.Count == 0) return;

        foreach (var clan in world.Clans.Values)
        {
            if (clan.DissolvedDay.HasValue) continue;
            if (clan.HouseId.HasValue) continue;            // already in a House
            if (clan.Id == world.PlayerClanId) continue;    // player chooses for themselves
            if (clan.HomeRegionId < 0) continue;
            if (!housesByRegion.TryGetValue(clan.HomeRegionId, out var localHouses)) continue;

            House? friendshipTarget = null; int bestOpinion = FriendshipOpinionThreshold - 1;
            House? protectionTarget = null; long strongestCombat = 0;

            foreach (var house in localHouses)
            {
                if (house.RulingClanId == clan.Id) continue;
                // A lord won't shelter a clan it despises (e.g. one that just defected from it).
                if (world.Clans.TryGetValue(house.RulingClanId, out var lordClan)
                    && lordClan.OpinionFor(clan.Id) < LordAcceptanceOpinionFloor) continue;
                long houseCombat = HouseCombatStrength(world, house);
                if (houseCombat <= clan.CombatStrength) continue;   // only submit to someone stronger

                int op = clan.OpinionFor(house.RulingClanId);
                if (op >= FriendshipOpinionThreshold && op > bestOpinion)
                { bestOpinion = op; friendshipTarget = house; }
                if (op > -20 && houseCombat > strongestCombat)
                { strongestCombat = houseCombat; protectionTarget = house; }
            }

            House? target = null; string reason = "";
            if (friendshipTarget is not null) { target = friendshipTarget; reason = "alliance"; }
            else if (protectionTarget is not null
                     && clan.Pride <= ProtectionPrideCeiling
                     && clan.CombatStrength < strongestCombat * ProtectionWeaknessRatio)
            { target = protectionTarget; reason = "protection"; }

            if (target is null) continue;

            MakeVassal(world, target, clan, VassalOrigin.Voluntary, today);
            clan.Pride = System.Math.Max(0, clan.Pride - 4);   // chose to bow — modest, no resentment
            if (world.Clans.TryGetValue(target.RulingClanId, out var lord))
            {
                clan.BumpInteractionsWith(lord.Id);
                lord.BumpInteractionsWith(clan.Id);
            }
            world.LogEvent($"{clan.SurName} clan #{clan.Id} voluntarily joined House {target.Name} (#{target.Id}) as a vassal (Y{today.Year}, {reason}) — kept all settlements.");
        }
    }

    /// <summary>Promote a Clan to founding ruling-Clan of a new House. The Clan's
    /// dominant aggressive sin at founding time becomes the House's inheritance style
    /// (frozen — won't shift even if the Clan's sins drift later, because the House is
    /// now its own political entity with its own established traditions).</summary>
    private static void FoundHouseForClan(GameWorld world, Clan clan, InGameDate today)
    {
        var inheritance = DominantSinToInheritance(clan);
        var house = new House(world.NewHouseId(), clan.SurName, clan.Id, today.Year)
        {
            Inheritance = inheritance,
        };
        world.Houses[house.Id] = house;
        clan.HouseId = house.Id;
        house.LogEvent(today.Year, $"Founded by the {clan.SurName} clan #{clan.Id} (succession style: {inheritance}).");
        world.LogEvent($"House {house.Name} was founded by the {clan.SurName} clan in Y{today.Year} (succession: {inheritance}).");
    }

    /// <summary>Map the Clan's highest aggressive sin to an inheritance style. Used at House
    /// founding only — the style is frozen thereafter regardless of later sin drift.</summary>
    private static InheritanceStyle DominantSinToInheritance(Clan clan)
    {
        int maxV = clan.Pride;
        var style = InheritanceStyle.Pride;
        if (clan.Greed > maxV) { maxV = clan.Greed; style = InheritanceStyle.Greed; }
        if (clan.Wrath > maxV) { maxV = clan.Wrath; style = InheritanceStyle.Wrath; }
        if (clan.Envy > maxV)  { maxV = clan.Envy;  style = InheritanceStyle.Envy; }
        return style;
    }
}
