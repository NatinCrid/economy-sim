using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.World;

// Note: this file uses TalentTier from EconomySim.Cultivation namespace (already imported).

namespace EconomySim.Sim;

/// <summary>
/// Annual recomputation of Clan.MortalPop + Settlement.MortalPopByClan from per-character truth.
/// This is the SHADOW PHASE of the mortals-abstraction refactor: per-character mortals still
/// exist as Character objects (births, deaths, aging all happen via NpcEventSystem like before),
/// but we maintain parallel MortalPop counters that mirror them. Once the parallel math (batched
/// births/deaths/aging) is wired and validated against the shadow counts, we can rip out the
/// per-character mortal spawning entirely.
///
/// Definition of "mortal" for this tracker:
///   • Realm == Mortal AND TalentTier == Mortal — these characters CAN'T cultivate and will
///     never become Character objects in the abstracted model. They go into MortalPop.
///   • Realm == Mortal but TalentTier >= Earth — these CAN cultivate but haven't yet. In the
///     abstracted model they'd be tracked as individual Characters from age 4-8 onward
///     (talent emergence). For the shadow phase, we still track them in MortalPop until they
///     reach Qi Refining, because per-character truth is what we're shadowing.
///   • Realm >= QiRefining — actual cultivators. NEVER in MortalPop. Always individual Character.
///
/// Cost: O(living chars). At ~700k chars in a 10k sim, ~50-150ms/year. Acceptable for
/// validation phase; will be removed once abstraction is complete.
/// </summary>
public sealed class MortalPopShadowTracker : ISimulationSystem
{
    public bool RunDuringWarmup => false;
    private int _lastYearComputed = int.MinValue;

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        // Recompute at most once per year. If sim jumps multiple years (mid-warmup catch-up),
        // we still only recompute once — the final state matches truth either way.
        if (to.Year == _lastYearComputed) return;
        _lastYearComputed = to.Year;

        // Zero out every clan's MortalPop and every settlement's MortalPopByClan before refill.
        // Dropped clans get cleared too (they shouldn't have any living mortals, but be safe).
        foreach (var clan in world.Clans.Values)
        {
            var p = clan.MortalPop;
            p.Child = 0; p.Adolescent = 0; p.Adult = 0; p.Elder = 0;
        }
        foreach (var sett in world.Settlements.Values)
        {
            sett.MortalPopByClan.Clear();
        }

        // Single pass over living characters. SKIP individually-tracked characters — both
        // active cultivators (Realm >= QiRefining) AND Earth+ talents at Mortal-realm (they're
        // pre-cultivators, never enter the abstract pool). Only Mortal-tier Mortal-realm
        // characters get bucketed into MortalPop.
        foreach (var c in world.LivingCharacters)
        {
            if (c.Realm >= CultivationRealm.QiRefining) continue;
            if (c.TalentTier >= TalentTier.Earth) continue;
            if (c.AffiliationClanId is not int clanId) continue;
            if (!world.Clans.TryGetValue(clanId, out var clan)) continue;

            var bracket = MortalPop.BracketForAge(c.Age);

            // Bucket into the clan's overall mortal pop.
            clan.MortalPop.Add(bracket);

            // Bucket into the settlement's per-clan breakdown if we know where they live.
            if (c.LocationSettlementId is int settId
                && world.Settlements.TryGetValue(settId, out var sett))
            {
                if (!sett.MortalPopByClan.TryGetValue(clanId, out var settPop))
                {
                    settPop = new MortalPop();
                    sett.MortalPopByClan[clanId] = settPop;
                }
                settPop.Add(bracket);
            }
        }
    }
}
