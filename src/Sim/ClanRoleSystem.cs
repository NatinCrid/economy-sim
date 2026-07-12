using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Annual pass assigning each clan's PATRIARCH + ELDERS from cultivation strength, and caching the
/// clan's offensive war-muster strength (read by BanditrySystem). Part of the clan-structure work —
/// see CLAN_STRUCTURE_DESIGN.md.
///
/// COST-RECLAIMED (2026-06-18): elders are read straight off the maintained war roster
/// (HighestRealmWarMembers — O(slots)), NOT by scanning every member. Disciples, Stewards, and the
/// per-character RoleKind are DEFERRED — they were computed but read by nothing; re-add cheaply when a
/// consumer appears (Phase 4 LOD / resource priority). This dropped the pass from ~16s to near-zero.
///
/// Runs LAST in the tick (realms settled), so MusterStrength is 1 year stale for the next year's
/// banditry — fine, roles are stable year-to-year.
/// </summary>
public sealed class ClanRoleSystem : ISimulationSystem
{
    public bool RunDuringWarmup => false;

    private int _lastYearProcessed = int.MinValue;

    // Elder slots scale with the clan's tracked-cultivator size (tunable).
    private const int CultivatorsPerElderSlot = 25;
    private const int MinElderSlots = 1;
    private const int MaxElderSlots = 10;

    // Diagnostics (most recent year; Successions cumulative).
    public static int PatriarchsAssigned, EldersAssigned;
    public static int SuccessionsThisRun;
    // Phase-2 muster preview: Σ marching combatants (elders) vs Σ all-Foundation+.
    public static int MusterCombatantsThisYear, FoundationPlusTotalThisYear;

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        if (to.Year == _lastYearProcessed) return;
        _lastYearProcessed = to.Year;

        PatriarchsAssigned = EldersAssigned = 0;
        MusterCombatantsThisYear = FoundationPlusTotalThisYear = 0;

        foreach (var clan in world.Clans.Values)
        {
            if (clan.DissolvedDay.HasValue) continue;
            if (clan.Id == world.PlayerClanId) continue;   // player runs their own structure
            AssignRoles(world, clan);
            MusterCombatantsThisYear += clan.ElderIds.Count;
            FoundationPlusTotalThisYear += world.WarMemberCount(clan.Id);
        }
    }

    private static void AssignRoles(GameWorld world, Clan clan)
    {
        var members = world.CharactersOf(clan.Id);   // living tracked cultivators (index; .Count is O(1))
        clan.ElderIds.Clear();
        clan.DiscipleIds.Clear();   // deferred — see class note
        clan.MusterStrength = 0;
        if (members.Count == 0) { clan.PatriarchId = null; return; }

        int elderSlots = Math.Clamp(members.Count / CultivatorsPerElderSlot, MinElderSlots, MaxElderSlots);

        // Top Foundation+ by realm, straight off the war roster (no member scan). +1 so we still have
        // elderSlots candidates after possibly excluding the patriarch.
        var top = world.HighestRealmWarMembers(clan.Id, elderSlots + 1);

        // Patriarch: reigns while alive + in-clan; else succeed to the strongest (roster top, or the
        // strongest member if the clan has no Foundation+ at all).
        Character? patriarch = null;
        if (clan.PatriarchId is int pid && world.Characters.TryGetValue(pid, out var sitting)
            && sitting.IsAlive && sitting.AffiliationClanId == clan.Id)
        {
            patriarch = sitting;
        }
        else
        {
            patriarch = top.Count > 0 ? top[0] : StrongestMember(members);
            if (clan.PatriarchId != patriarch?.Id) SuccessionsThisRun++;
        }
        if (patriarch is not null) { clan.PatriarchId = patriarch.Id; PatriarchsAssigned++; }

        // Elders = top Foundation+ (excluding the patriarch), up to elderSlots. They are the muster.
        long muster = 0;
        foreach (var c in top)
        {
            if (clan.ElderIds.Count >= elderSlots) break;
            if (ReferenceEquals(c, patriarch)) continue;
            clan.ElderIds.Add(c.Id);
            muster += BanditrySystem.RealmCombatStrength(c.Realm, c.SubStage);
            EldersAssigned++;
        }
        clan.MusterStrength = muster;
    }

    /// <summary>Strongest member by combat strength (tiebreak lowest id). Used only for the patriarch of
    /// a clan with NO Foundation+ cultivators (rare; the war roster covers every Foundation+ clan).</summary>
    private static Character? StrongestMember(IReadOnlyList<Character> members)
    {
        Character? best = null;
        long bestS = long.MinValue;
        foreach (var m in members)
        {
            long s = BanditrySystem.RealmCombatStrength(m.Realm, m.SubStage);
            if (s > bestS || (s == bestS && (best is null || m.Id < best.Id))) { bestS = s; best = m; }
        }
        return best;
    }
}
