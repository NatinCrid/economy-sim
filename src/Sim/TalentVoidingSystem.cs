using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Annual sweep that voids Earth+ Mortal-realm characters whose TalentDeadlineYear has
/// passed. They revert to the clan's abstract MortalPop — "talent without realization
/// fades into mortality." Without this, the world accumulates tens of thousands of
/// un-cultivating Earth+ Characters who hold Character slots forever (~70% of the
/// per-char pop in a 500y run without voiding).
///
/// Why a separate system instead of running it inside CultivationSystem.Advance:
/// Cultivation runs in a ConcurrentGroup parallel to BusinessSystem. The voiding pass
/// mutates world.Characters (removes voided chars) and clan.MortalPop — both can race
/// with BusinessSystem's settlement processing (governor lookups, fee distribution).
/// Registered after the parallel group so it sees a stable state and writes serially.
///
/// Voided characters DO NOT enter Clan.DeceasedMembers (they're not dead, they're
/// reabsorbed into mortal anonymity). They DO emit a world event for narrative use.
/// </summary>
public sealed class TalentVoidingSystem : ISimulationSystem, ITimedSystem
{
    public bool RunDuringWarmup => false;
    private int _lastYearProcessed = int.MinValue;

    public string PerfPrefix => "talentVoid";
    public Dictionary<string, double> PhaseTimingsMs { get; } = new();

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        if (to.Year == _lastYearProcessed) return;
        _lastYearProcessed = to.Year;
        using var _perf = PhaseTimingsMs.Measure("Talent voiding annual", world.PerfEnabled);

        // Snapshot to a list so we can mutate world.Characters during iteration.
        List<Character>? toVoid = null;
        foreach (var c in world.LivingCharacters)
        {
            if (c.TalentTier < TalentTier.Earth) continue;          // Mortal-tier exempt
            if (c.Realm >= CultivationRealm.QiRefining) continue;   // broke through — safe
            if (c.TalentDeadlineYear <= 0) continue;                 // no deadline set
            if (to.Year < c.TalentDeadlineYear) continue;            // still within window
            (toVoid ??= new()).Add(c);
        }
        if (toVoid is null) return;

        foreach (var c in toVoid)
        {
            if (c.AffiliationClanId is int clanId && world.Clans.TryGetValue(clanId, out var clan))
            {
                var bracket = MortalPop.BracketForAge(c.Age);
                clan.MortalPop.Add(bracket);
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

            // Remove from per-character tracking. They're NOT dead, just no longer noteworthy.
            world.MarkDead(c);
            world.Characters.Remove(c.Id);
            world.RemoveFromFertilitySchedule(c);

            world.LogEvent($"{c.FullName} (Earth+, base {c.BaseTalent}) failed to break through and faded into the mortal pop.");
        }
    }
}
