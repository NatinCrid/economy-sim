using EconomySim.Characters;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Minimal post-death cleanup. Removes the character from all live indices, moves them to the
/// owning clan's ghost archive, and bumps cumulative counters. Anything else (manager re-staffing,
/// worker pruning, spouse handling) is intentionally NOT done here:
///
///   • Spouse: surviving partner keeps `SpouseId` pointing at the deceased and stays "married"
///     forever — historical widows. Saves the spouse lookup; keeps family trees clean.
///   • Manager replacement: handled lazily by NpcFamilyAiSystem.ProcessBusinessEvents on its
///     next tick — that loop already detects `world.Characters.TryGetValue(mid, ...) == false`
///     and re-staffs from idle family members.
///   • Worker pruning: handled by BusinessSystem.TickBusinessOnce which already does
///     `RemoveAll(wid => !TryGetValue || !IsAlive)`.
///
/// The dead char's id stays in any int-id references (FatherId, MotherId, ChildrenIds,
/// SpouseId, biz.ManagerCharacterId, biz.WorkerCharacterIds). Lookups via TryGetValue return
/// false (the dead char is no longer in the dict), which downstream code already treats as
/// "this person isn't available" — same semantics as the old "marked dead but still in dict".
/// </summary>
public static class CharacterDeath
{
    public static void Process(GameWorld world, Character c)
    {
        c.Job = Job.Idle;

        // Remove from fertility schedule before MarkDead — avoids dead-character entries
        // stacking up in the ring-buffer slots. NextFertilityYear < 0 sentinel makes this a
        // no-op for chars who weren't scheduled (men, children, aged-out women, etc).
        world.RemoveFromFertilitySchedule(c);

        // Virtue drift: losing a Foundation+ cultivator humbles the clan. -Lust, -Pride.
        // Fires only for "real" cultivators (Foundation+); routine Mortal/QR deaths don't.
        if (c.Realm >= EconomySim.Cultivation.CultivationRealm.FoundationEstablishment
            && c.AffiliationClanId is int hcid
            && world.Clans.TryGetValue(hcid, out var hclan))
        {
            SinDrift.OnHighCultivatorDeath(hclan);
        }

        // Remove from all living indices — O(1) per index now (IndexedList swap-with-last).
        world.MarkDead(c);

        // Move the body out of world.Characters into the owning clan's archive — but only as
        // a compact stub. The full Character object is dropped after this point.
        // CAP at 100 per clan: drop oldest beyond that. Without a cap, a 1000y sim accumulates
        // ~30M dead stubs (~3GB heap) and per-year tick cost grows 25× as GC sweep degrades.
        // No system currently needs deep ancestry; once we have "key figure" preservation logic
        // (Foundation+ ancestors, named dynasty founders, etc.) we can carve those out from the
        // FIFO drop. For now the archive is just recent-deaths flavor.
        world.Characters.Remove(c.Id);
        if (c.AffiliationClanId is int cid && world.Clans.TryGetValue(cid, out var clan))
        {
            const int MaxDeceasedMembersPerClan = 100;
            if (clan.DeceasedMembers.Count >= MaxDeceasedMembersPerClan)
                clan.DeceasedMembers.RemoveAt(0);   // drop oldest
            clan.DeceasedMembers.Add(DeceasedStub.From(c));
        }

        // Cumulative counters — used by ChartReport so it doesn't have to scan every year.
        switch (c.DeathCause)
        {
            case DeathCause.Hunger: world.CumulativeDeathsHunger++; break;
            case DeathCause.OldAge: world.CumulativeDeathsOldAge++; break;
            case DeathCause.Disease: world.CumulativeDeathsDisease++; break;
            default: world.CumulativeDeathsOther++; break;
        }
        // DIAGNOSTIC: full per-cause breakdown (Violence/Tribulation/Ascension etc., not lumped as Other).
        world.CharDeathsByCause.TryGetValue(c.DeathCause, out int _dc);
        world.CharDeathsByCause[c.DeathCause] = _dc + 1;
    }
}
