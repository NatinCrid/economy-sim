namespace EconomySim.Clans;

/// <summary>
/// A clan member's structural role. Drives war participation, succession, resource priority, and
/// (later phases) simulation cadence/LOD. Assigned by <c>ClanRoleSystem</c> from cultivation strength,
/// age, and job — stored on the Character (<c>RoleKind</c>) + Clan (patriarch/elder/disciple rosters),
/// not recomputed on every read.
///
/// Ordered by PRECEDENCE: a member gets the HIGHEST role it qualifies for (Patriarch &gt; Elder &gt;
/// Steward &gt; Disciple &gt; Member). See CLAN_STRUCTURE_DESIGN.md.
///
/// PHASE 1: roles are assigned + visible, but NOTHING reads them for combat yet (purely additive).
/// </summary>
public enum ClanRole
{
    /// <summary>Not a clan member, or unassigned. Abstract mortals (MortalPop) never get a role.</summary>
    None = 0,
    /// <summary>Regular affiliated member — workers, foragers, idle cultivators. The bulk; LOD candidates.</summary>
    Member = 1,
    /// <summary>Young high-talent cultivator in training. Resource priority; the pipeline to Elder.</summary>
    Disciple = 2,
    /// <summary>Holds a key external posting — settlement governor or business manager. Offense-exempt.</summary>
    Steward = 3,
    /// <summary>Top cultivator by combat strength (Foundation+). War leadership + succession pool.</summary>
    Elder = 4,
    /// <summary>The clan head. Set at succession (strongest member at the prior patriarch's death).
    /// Fights only in defense of the capital.</summary>
    Patriarch = 5,
}
