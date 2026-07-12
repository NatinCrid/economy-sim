using EconomySim.Clans;

namespace EconomySim.Sim;

/// <summary>
/// Static event hooks that drift clan sin scores based on observable actions. Called from
/// the various systems where the events fire (BanditrySystem, CultivationSystem, etc).
///
/// Two principles:
///   1. Doing a sin reinforces it. A clan that conquests gains Pride/Greed; one that
///      hoards food gains Gluttony; one that breaks through realms gains Lust/Pride.
///   2. Having a sin done to you reinforces yours. A conquered clan gains Wrath (vengeance)
///      and Pride (humiliation hardens identity). Witnessing a neighbor prosper gains Envy.
///   3. ATTACKS HAVE A GOAL. Every attack picks ONE aggressive sin as its motivating goal
///      (weighted by clan's current sin values). The goal sin discharges heavily on the
///      attempt itself — a Greed-motivated raid drains Greed, a Wrath-motivated raid drains
///      Wrath, etc. Crossover into other sins is goal-specific (Envy attacks bump Greed;
///      Greed losses bump Wrath; Pride attacks reinforce or shatter Pride asymmetrically).
///      EVERY loss universally adds Sloth (defeatism), creating natural cooldown periods
///      before the next attack. Sloth then regresses to baseline 50 over decades via
///      AnnualRegression, so clans recover but with real recovery time.
///
/// Annual regression toward 50 is handled separately in ClanDiplomacySystem's annual pass —
/// see ApplyAnnualSinRegression. So drifts here are nudges; over decades they accumulate but
/// also slowly fade if not reinforced.
///
/// Magnitudes: small events nudge ±1, big events nudge ±2-3, crushing losses up to ±5.
/// Caps at [0, 100] via AdjustSin helper.
/// </summary>
public static class SinDrift
{
    private static void AdjustSin(ref int sin, int delta)
    {
        sin = System.Math.Clamp(sin + delta, 0, 100);
    }

    /// <summary>What sin is driving THIS particular attack. Picked at attack time via
    /// <see cref="PickAttackGoal"/> (weighted random by the clan's current aggressive sins),
    /// then threaded through to the outcome handlers so the sin discharge targets the
    /// actual motivating drive instead of generically draining Wrath.</summary>
    public enum AttackGoal { Wrath, Greed, Envy, Pride }

    /// <summary>Pick an attack's motivating sin by weighting each aggressive sin's current
    /// value. A clan with Greed 80 / Wrath 20 / Envy 50 / Pride 30 mostly attacks for Greed,
    /// occasionally for Envy, rarely for Pride or Wrath. When all four sit at baseline 50
    /// the choice is roughly uniform. If all four are zero (theoretical edge), defaults to
    /// Wrath rather than throwing.</summary>
    public static AttackGoal PickAttackGoal(Clan clan, System.Random rng)
    {
        int total = clan.Wrath + clan.Greed + clan.Envy + clan.Pride;
        if (total <= 0) return AttackGoal.Wrath;
        int roll = rng.Next(total);
        if (roll < clan.Wrath) return AttackGoal.Wrath;
        roll -= clan.Wrath;
        if (roll < clan.Greed) return AttackGoal.Greed;
        roll -= clan.Greed;
        if (roll < clan.Envy)  return AttackGoal.Envy;
        return AttackGoal.Pride;
    }

    /// <summary>"On attempt" discharge — applied at the start of every attack regardless
    /// of outcome. The goal sin pays for the attempt itself (you tried, the urge is
    /// partially expressed); Envy attempts also bump Greed (tasted their wealth → want it).
    /// Wrath has the cleanest discharge (−10 with no crossover): rage expressed = rage gone.</summary>
    private static void ApplyGoalDischarge(Clan raider, AttackGoal goal)
    {
        int w = raider.Wrath, g = raider.Greed, e = raider.Envy, p = raider.Pride;
        switch (goal)
        {
            case AttackGoal.Wrath: AdjustSin(ref w, -10); break;
            case AttackGoal.Envy:  AdjustSin(ref e, -8); AdjustSin(ref g, +2); break;
            case AttackGoal.Greed: AdjustSin(ref g, -5); break;
            case AttackGoal.Pride: AdjustSin(ref p, -2); break;
        }
        raider.Wrath = w; raider.Greed = g; raider.Envy = e; raider.Pride = p;
    }

    // ── Raid events ─────────────────────────────────────────────────────────────────

    /// <summary>Raider's successful raid. Goal discharge fires first (drains the motivating
    /// sin); then the win bonus rewards the specific goal that succeeded.
    ///   • Wrath goal → +2 Pride (rage transmutes into dominance felt)
    ///   • Envy goal → −3 Envy (you took what they had; the urge is satisfied)
    ///   • Greed goal → −3 Greed (briefly sated — note Greed self-refills via Envy attacks)
    ///   • Pride goal → +5 Pride (asymmetric: winners get cockier, fueling tyrant arcs)
    /// Victim still gains Wrath/Envy as before.</summary>
    public static void OnRaidSuccess(Clan raider, Clan victim, AttackGoal goal)
    {
        ApplyGoalDischarge(raider, goal);
        int w = raider.Wrath, g = raider.Greed, e = raider.Envy, p = raider.Pride;
        switch (goal)
        {
            case AttackGoal.Wrath: AdjustSin(ref p, +2); break;
            case AttackGoal.Envy:  AdjustSin(ref e, -3); break;
            case AttackGoal.Greed: AdjustSin(ref g, -3); break;
            case AttackGoal.Pride: AdjustSin(ref p, +5); break;
        }
        raider.Wrath = w; raider.Greed = g; raider.Envy = e; raider.Pride = p;

        int vw = victim.Wrath, ve = victim.Envy;
        AdjustSin(ref vw, +1); AdjustSin(ref ve, +1);
        victim.Wrath = vw; victim.Envy = ve;
    }

    /// <summary>Raider's raid was repelled. Goal discharge fires (the urge was at least
    /// expressed), then the loss penalty hits goal-specifically + universal Sloth.
    ///   • Wrath goal → no extra (already discharged), just Sloth
    ///   • Envy goal → −2 more Envy (defeat killed the want)
    ///   • Greed goal → +2 Wrath (frustration — the loot was right there)
    ///   • Pride goal → −10 Pride + 3 Wrath (humiliated, the shatter is dramatic)
    /// All losses add Sloth (defeatism), scaled by margin: narrow loss +2, crushing +5.
    /// Sloth feeds the attack-rate trigger directly so a defeated clan naturally cools off
    /// for years before its Sloth regresses back to baseline.
    /// Victim gains Pride for the successful defense.</summary>
    public static void OnRaidFailed(Clan raider, Clan victim, AttackGoal goal, double defeatMargin = 0.5)
    {
        ApplyGoalDischarge(raider, goal);
        int slothBump = System.Math.Clamp(2 + (int)(defeatMargin * 2.0), 2, 5);
        int w = raider.Wrath, g = raider.Greed, e = raider.Envy, p = raider.Pride, s = raider.Sloth;
        switch (goal)
        {
            case AttackGoal.Wrath:                        break;  // goal-drain only
            case AttackGoal.Envy:  AdjustSin(ref e, -2); break;
            case AttackGoal.Greed: AdjustSin(ref w, +2); break;
            case AttackGoal.Pride: AdjustSin(ref p, -10); AdjustSin(ref w, +3); break;
        }
        AdjustSin(ref s, +slothBump);                              // universal sloth on loss
        raider.Wrath = w; raider.Greed = g; raider.Envy = e; raider.Pride = p; raider.Sloth = s;

        int vp = victim.Pride;
        AdjustSin(ref vp, +1);
        victim.Pride = vp;
    }

    // ── Conquest events ────────────────────────────────────────────────────────────

    /// <summary>Conqueror successfully takes a settlement. Goal discharge fires; then a
    /// DOUBLED win bonus (conquest is a far bigger validation than a raid).
    ///   • Wrath goal → +4 Pride (decisive victory transmutes to massive ego)
    ///   • Envy goal → −5 Envy + 2 Greed (took it all; new appetite for more)
    ///   • Greed goal → −5 Greed (empire-scale loot deeply sates)
    ///   • Pride goal → +8 Pride (ultimate validation; produces god-king archetypes)
    /// Victim is heavily humiliated (Wrath/Pride/Envy spike).</summary>
    public static void OnConquestSuccess(Clan raider, Clan victim, AttackGoal goal)
    {
        ApplyGoalDischarge(raider, goal);
        int w = raider.Wrath, g = raider.Greed, e = raider.Envy, p = raider.Pride;
        switch (goal)
        {
            case AttackGoal.Wrath: AdjustSin(ref p, +4); break;
            case AttackGoal.Envy:  AdjustSin(ref e, -5); AdjustSin(ref g, +2); break;
            case AttackGoal.Greed: AdjustSin(ref g, -5); break;
            case AttackGoal.Pride: AdjustSin(ref p, +8); break;
        }
        raider.Wrath = w; raider.Greed = g; raider.Envy = e; raider.Pride = p;

        int vw = victim.Wrath, vp = victim.Pride, ve = victim.Envy;
        AdjustSin(ref vw, +3); AdjustSin(ref vp, +3); AdjustSin(ref ve, +2);
        victim.Wrath = vw; victim.Pride = vp; victim.Envy = ve;
    }

    /// <summary>Conqueror's siege was crushed. Goal discharge fires; then a bigger loss
    /// penalty than a failed raid (Sloth base 3, up to 7 for catastrophic margins).
    ///   • Wrath goal → no extra; the rage is spent and Sloth is heavy
    ///   • Envy goal → −3 more Envy (catastrophic loss kills the want)
    ///   • Greed goal → +3 Wrath (massive frustration at lost empire)
    ///   • Pride goal → −15 Pride + 4 Wrath (catastrophic ego shatter, produces fallen heroes)
    /// Victim earns Pride from successful defense.</summary>
    public static void OnConquestFailed(Clan raider, Clan victim, AttackGoal goal, double defeatMargin = 0.5)
    {
        ApplyGoalDischarge(raider, goal);
        int slothBump = System.Math.Clamp(3 + (int)(defeatMargin * 2.0), 3, 7);
        int w = raider.Wrath, g = raider.Greed, e = raider.Envy, p = raider.Pride, s = raider.Sloth;
        switch (goal)
        {
            case AttackGoal.Wrath:                         break;
            case AttackGoal.Envy:  AdjustSin(ref e, -3); break;
            case AttackGoal.Greed: AdjustSin(ref w, +3); break;
            case AttackGoal.Pride: AdjustSin(ref p, -15); AdjustSin(ref w, +4); break;
        }
        AdjustSin(ref s, +slothBump);                              // universal sloth on loss
        raider.Wrath = w; raider.Greed = g; raider.Envy = e; raider.Pride = p; raider.Sloth = s;

        int vp = victim.Pride;
        AdjustSin(ref vp, +2);
        victim.Pride = vp;
    }

    // ── Economic & cultivation events ──────────────────────────────────────────────

    /// <summary>Char broke through to a higher cultivation realm. Lust (drive for power)
    /// confirmed; Pride (we're advancing) grows. Bigger for higher realms.</summary>
    public static void OnRealmBreakthrough(Clan clan, int newRealmIndex)
    {
        int delta = newRealmIndex >= 4 ? 2 : 1;   // NascentSoul+ = bigger event
        int l = clan.Lust, p = clan.Pride;
        AdjustSin(ref l, delta); AdjustSin(ref p, delta);
        clan.Lust = l; clan.Pride = p;
    }

    /// <summary>Clan upgraded a business or settlement infrastructure. Greed reinforced
    /// (investment behavior), Sloth slightly lowered (active expansion).</summary>
    public static void OnInvestmentMade(Clan clan)
    {
        int g = clan.Greed, s = clan.Sloth;
        AdjustSin(ref g, +1); AdjustSin(ref s, -1);
        clan.Greed = g; clan.Sloth = s;
    }

    /// <summary>Clan refused an alliance offer (didn't form when both opinions weren't high
    /// enough — counted as Pride reinforcement on the side that had the lower opinion).</summary>
    public static void OnAllianceRefused(Clan refuser)
    {
        int p = refuser.Pride;
        AdjustSin(ref p, +1);
        refuser.Pride = p;
    }

    /// <summary>Clan witnesses neighbor's prosperity (used by an annual scan that compares
    /// regional wealth deltas). High-Envy clans amplify this. For now: simple +1 Envy when
    /// a neighbor's wealth grew faster than yours.</summary>
    public static void OnNeighborOutperformed(Clan observer)
    {
        int e = observer.Envy;
        AdjustSin(ref e, +1);
        observer.Envy = e;
    }

    // ── Virtue events (decrease sins) ──────────────────────────────────────────────
    // These balance the reinforcement bias of the previous events. Without them, sins
    // monotonically creep up over centuries because almost every game event nudges UP.
    // Virtuous acts let sins return below 50 even for active clans.

    /// <summary>Marriage between two different clans — humility (sharing lineage) +
    /// reconciliation (joining families mellows). Both sides -1 Pride, -1 Wrath.</summary>
    public static void OnMarriageBetweenClans(Clan a, Clan b)
    {
        int ap = a.Pride, aw = a.Wrath;
        AdjustSin(ref ap, -1); AdjustSin(ref aw, -1);
        a.Pride = ap; a.Wrath = aw;
        int bp = b.Pride, bw = b.Wrath;
        AdjustSin(ref bp, -1); AdjustSin(ref bw, -1);
        b.Pride = bp; b.Wrath = bw;
    }

    /// <summary>Formal alliance forms between two clans (post decision-tick promotion).
    /// Both -1 Pride (you bent enough to agree), -2 Wrath (the pact eases hostility).</summary>
    public static void OnAllianceFormed(Clan a, Clan b)
    {
        int ap = a.Pride, aw = a.Wrath;
        AdjustSin(ref ap, -1); AdjustSin(ref aw, -2);
        a.Pride = ap; a.Wrath = aw;
        int bp = b.Pride, bw = b.Wrath;
        AdjustSin(ref bp, -1); AdjustSin(ref bw, -2);
        b.Pride = bp; b.Wrath = bw;
    }

    /// <summary>Foundation+ cultivator from this clan dies — legacy ending humbles the
    /// family. -1 Lust, -1 Pride. (Mortal/QR deaths don't trigger this; only the loss of
    /// a real cultivator who was carrying the family's reputation.)</summary>
    public static void OnHighCultivatorDeath(Clan clan)
    {
        int l = clan.Lust, p = clan.Pride;
        AdjustSin(ref l, -1); AdjustSin(ref p, -1);
        clan.Lust = l; clan.Pride = p;
    }

    /// <summary>Settlement voluntarily sold by this clan to another (not conquest).
    /// -1 Greed (letting go of asset for silver), -1 Pride (no shame in trade).</summary>
    public static void OnSettlementSold(Clan seller)
    {
        int g = seller.Greed, p = seller.Pride;
        AdjustSin(ref g, -1); AdjustSin(ref p, -1);
        seller.Greed = g; seller.Pride = p;
    }

    /// <summary>Tribulation failure — cultivator struck down attempting breakthrough.
    /// Heaven punished the clan for grasping too high. -1 Lust.</summary>
    public static void OnTribulationFailure(Clan clan)
    {
        int l = clan.Lust;
        AdjustSin(ref l, -1);
        clan.Lust = l;
    }

    /// <summary>Clan is meaningfully wealthier than the world median (e.g. ≥1.5× median
    /// TotalCash). They have less reason to envy others. -1 Envy. Called from the annual
    /// diplomacy pass for clans that pass the check.</summary>
    public static void OnOutperformingNeighbors(Clan clan)
    {
        int e = clan.Envy;
        AdjustSin(ref e, -1);
        clan.Envy = e;
    }

    // ── Regional standing events (fired annually from ClanDiplomacySystem) ─────────

    /// <summary>Clan has at least one character at the top realm currently present in their
    /// region. Bonus scales with how DOMINANT their hold is (own all of them = max bonus)
    /// and how HIGH the top realm is (SS clan-of-three is bigger Pride than QR clan-of-one).
    /// `ownFraction` = your share of the region's top-realm cultivators (0..1).
    /// `realmRank` = the top realm's index (0=Mortal..9=DaoLord) — higher = bigger Pride.</summary>
    public static void OnRegionalCultivatorDominance(Clan clan, double ownFraction, int realmRank)
    {
        if (ownFraction <= 0 || realmRank <= 0) return;
        // Magnitude: realm 1 (QR) × 1.0 share = +0; realm 5 (SS) × 1.0 share = +3.
        // realm 9 (DaoLord) × 1.0 share = +5. Clamped to [+1, +5] per year if any boost.
        int delta = (int)Math.Round(ownFraction * realmRank * 0.6);
        if (delta < 1) delta = 1;
        if (delta > 5) delta = 5;
        int p = clan.Pride;
        AdjustSin(ref p, delta);
        clan.Pride = p;
    }

    /// <summary>This clan observes a much-wealthier clan in their region. Threshold tightened
    /// to gap ≥ 3× (only react to dramatically richer neighbors, not modest leads) — the prior
    /// 1.5× threshold fired for almost every non-richest clan every year and Envy ceiling-locked
    /// at ~88 average. Now only true wealth disparities matter.</summary>
    public static void OnWealthyNeighborObserved(Clan observer, double wealthGapMultiplier)
    {
        if (wealthGapMultiplier < 3.0) return;
        int delta = wealthGapMultiplier >= 10.0 ? 2 : 1;
        int e = observer.Envy, g = observer.Greed;
        AdjustSin(ref e, delta); AdjustSin(ref g, delta);
        observer.Envy = e; observer.Greed = g;
    }

    /// <summary>Annual food-stockpile check. Both extremes drift Gluttony UP: excess
    /// (≥24 months supply) is overconsumption; famine (≤3 months) is desperate hoarding
    /// mindset. The middle band is moderation → -1 Gluttony toward virtue.</summary>
    public static void OnAnnualFoodCheck(Clan clan, double monthsSupplyPerEater)
    {
        int delta = (monthsSupplyPerEater >= 24 || monthsSupplyPerEater <= 3) ? +1 : -1;
        int gl = clan.Gluttony;
        AdjustSin(ref gl, delta);
        clan.Gluttony = gl;
    }

    /// <summary>Annual reminder that the clan lost a settlement to conquest within the last
    /// 50 years. Each year the grudge stays alive → +1 Wrath. Naturally lapses once 50y
    /// passes since the loss, letting the wound finally heal.</summary>
    public static void OnTerritorialLossGrudge(Clan clan)
    {
        int w = clan.Wrath;
        AdjustSin(ref w, +1);
        clan.Wrath = w;
    }

    /// <summary>Trade-heavy income year. If ≥10% of this year's income came from selling
    /// goods (CumEarnedSelling delta vs total income delta), wealth begets desire → +1 Greed.
    /// Doesn't fire if total income is essentially zero (no meaningful ratio).</summary>
    public static void OnTradeHeavyYear(Clan clan)
    {
        int g = clan.Greed;
        AdjustSin(ref g, +1);
        clan.Greed = g;
    }

    /// <summary>Annual pride boost for owning territory. +1 per 3 settlements owned, capped
    /// at +20/year — a mega-empire of 60+ settlements maxes the per-year boost. Combined with
    /// annual regression (-1 toward 50) this keeps single-settlement clans near baseline but
    /// pushes empires firmly into the high-Pride band over decades.</summary>
    public static void OnSettlementsOwned(Clan clan, int settlementCount)
    {
        if (settlementCount < 3) return;
        int delta = Math.Min(20, settlementCount / 3);
        int p = clan.Pride;
        AdjustSin(ref p, delta);
        clan.Pride = p;
    }

    /// <summary>A regional rival broke through to FE/Core/NS this year and you didn't. Their
    /// achievement triggers your discomfort → +1 Envy. Fires per breakthrough event observed
    /// (so a region with multiple breakthroughs in one year nudges nearby clans repeatedly).</summary>
    public static void OnNeighborBreakthroughObserved(Clan observer)
    {
        int e = observer.Envy;
        AdjustSin(ref e, +1);
        observer.Envy = e;
    }

    /// <summary>Sentiment dropped below the 10-year average — clan feels worse than usual.
    /// Hardship breeds hostility (Wrath) and material desire (Greed). Fires once per year
    /// only when the decline is meaningful (margin of 3+ below average, not random noise).</summary>
    public static void OnSentimentDeclined(Clan clan)
    {
        int w = clan.Wrath, g = clan.Greed;
        AdjustSin(ref w, +1); AdjustSin(ref g, +1);
        clan.Wrath = w; clan.Greed = g;
    }

    /// <summary>Annual 1-step regression toward 50 — applied to every living clan once per
    /// year by ClanDiplomacySystem. Without continued reinforcement, sins slowly normalize
    /// over decades. Reinforcement events outweigh regression for active clans.</summary>
    public static void AnnualRegression(Clan clan)
    {
        clan.Pride    = Regress(clan.Pride);
        clan.Greed    = Regress(clan.Greed);
        clan.Lust     = Regress(clan.Lust);
        clan.Envy     = Regress(clan.Envy);
        clan.Gluttony = Regress(clan.Gluttony);
        clan.Wrath    = Regress(clan.Wrath);
        clan.Sloth    = Regress(clan.Sloth);
    }

    private static int Regress(int value)
    {
        if (value > 50) return value - 1;
        if (value < 50) return value + 1;
        return 50;
    }
}
