using System.Text.Json.Serialization;
using EconomySim.Cultivation;

namespace EconomySim.Clans;

/// <summary>
/// A political coalition of Clans (one ruling Clan + zero or more vassal/branch Clans).
/// Distinct from <see cref="Clan"/>, which represents a small blood-lineage family unit
/// — a House aggregates multiple Clans into a single political body.
///
/// IMPORTANT TERMINOLOGY NOTE:
///   • In code, the type called <c>Clan</c> is family-shaped: a single blood lineage
///     with shared founder, settlements, MortalPop, sins, diplomacy. ~30-200 people.
///   • A <c>House</c> is the political layer above — a "great clan" in xianxia terms:
///     a powerful Clan plus its sworn vassal and branch Clans.
///   • A Clan can exist WITHOUT being in a House (most do — they're small independent
///     families). Only Clans that grow powerful enough to establish a House get one.
///
/// Future code may rename <c>Clan → Family</c> and <c>House → Clan</c> once the model
/// is settled. For now we accept the naming inconsistency to keep the diff manageable.
///
/// Houses form when a Clan grows large + powerful enough (Core Formation+ member,
/// region-top-N% size) to credibly claim political authority over its kin and
/// neighbors. They dissolve when the ruling Clan dies out (succession crisis triggers
/// branch-Clan ascension OR civil war OR vassal independence).
/// </summary>
public sealed class House
{
    public int Id { get; }
    public string Name { get; set; }

    /// <summary>The Clan that founded this House and currently rules it. Its members are
    /// considered nobility; its surname is typically the House's identifying name. When
    /// this Clan dissolves, a succession crisis fires.</summary>
    public int RulingClanId { get; set; }

    /// <summary>Blood-related branch Clans that split off from the ruling line. They share
    /// the ruling Clan's surname (likely with a generational suffix) and have first claim
    /// in succession crises (before vassals). Loyalty is high but not absolute — branches
    /// can dispute succession or quietly drift away over centuries.</summary>
    public List<int> BranchClanIds { get; set; } = new();

    /// <summary>Sworn vassal Clans — not blood-related, joined the House voluntarily (for
    /// protection) or via conquest (surrender). They keep their own surname and culture
    /// but pay tribute, fight when called, and obey the ruling Clan's diplomatic decisions.
    /// Loyalty fluctuates based on treatment, taxation, and the ruling Clan's perceived
    /// strength. Below a threshold they can defect or rebel.</summary>
    public List<int> VassalClanIds { get; set; } = new();

    /// <summary>Per-vassal loyalty (0..100). Drops when the House loses wars, taxes vassals
    /// heavily, or shows weakness. Rises when the House wins protection wars, brings
    /// prosperity, or shares spoils. Below 30, the vassal starts looking for an exit
    /// (peaceful defection or open rebellion). Branches don't appear here — their loyalty
    /// is implicit via blood + tracked through opinion-of-ruling-Clan instead.</summary>
    public Dictionary<int, int> VassalLoyalty { get; set; } = new();

    /// <summary>How each vassal joined: <see cref="VassalOrigin.War"/> (surrendered in a siege —
    /// ceded ALL settlements to the ruling Clan, survives landless) or
    /// <see cref="VassalOrigin.Voluntary"/> (chose to join — kept everything). Drives reporting
    /// and the war-vs-voluntary land outcome. Keyed by vassal Clan id; branches are not listed.</summary>
    public Dictionary<int, VassalOrigin> VassalOrigins { get; set; } = new();

    /// <summary>Year the House was formally established. The ruling Clan had to hit BOTH a
    /// power threshold (any member at Core Formation+) AND a demographic threshold (top
    /// X% size in their region) to declare. Used for House age in narratives.</summary>
    public int FoundedYear { get; set; }

    /// <summary>Style of succession inheritance, snapshot from the founding Clan's
    /// dominant sin at the moment of House establishment. Drives WHO inherits when the
    /// ruling Clan's head dies and when the ruling Clan dies out entirely.
    /// Pride → eldest descendant of ruling line (primogeniture).
    /// Greed → wealthiest claimant (silver-on-hand).
    /// Wrath → strongest cultivator (highest combat strength).
    /// Envy → most ambitious by interaction count (active politics wins).</summary>
    public InheritanceStyle Inheritance { get; set; } = InheritanceStyle.Pride;

    /// <summary>If set, the day this House dissolved (ruling Clan died out and no branch
    /// claim survived). Vassals become independent Clans; branches may form their own
    /// Houses. Record stays for genealogy.</summary>
    public int? DissolvedDay { get; set; }

    /// <summary>Chronological political event log for this House — founding, vassals joining /
    /// defecting / being absorbed, successions, dissolution. Survives dissolution (the House record
    /// is kept), so the full narrative is available in the report's house popup.</summary>
    public List<HouseEvent> Events { get; set; } = new();

    /// <summary>Append a dated entry to this House's event log.</summary>
    public void LogEvent(int year, string text) => Events.Add(new HouseEvent(year, text));

    public House(int id, string name, int rulingClanId, int foundedYear)
    {
        Id = id;
        Name = name;
        RulingClanId = rulingClanId;
        FoundedYear = foundedYear;
    }

    /// <summary>Total Clan count in this House (ruling + branches + vassals). Used for
    /// power-projection calculations and the "are we a big enough House to matter" gate.</summary>
    [JsonIgnore]
    public int TotalClanCount => 1 + BranchClanIds.Count + VassalClanIds.Count;
}

/// <summary>One dated entry in a <see cref="House.Events"/> log — a discrete political beat
/// (founding, a vassal joining/defecting, succession, dissolution).</summary>
public sealed class HouseEvent
{
    public int Year { get; set; }
    public string Text { get; set; } = "";
    public HouseEvent() { }
    public HouseEvent(int year, string text) { Year = year; Text = text; }
}

/// <summary>How a Clan became a vassal of its House — sets the land outcome and is shown in
/// reporting. War vassals cede all settlements to the ruling Clan; voluntary vassals keep
/// theirs. Both pay tribute and owe the war levy.</summary>
public enum VassalOrigin
{
    /// <summary>Chose to swear fealty (protection-seeking or friendship). Kept all settlements.</summary>
    Voluntary = 0,
    /// <summary>Surrendered during a siege. Ceded ALL settlements to the ruling Clan; survives
    /// as a landless vassal (keeps people, businesses, cultivators, identity).</summary>
    War = 1,
    /// <summary>A former RULING clan demoted to vassal after losing the seat in a succession
    /// (it dropped below the House-worthiness bar and a stronger member took over).</summary>
    Demoted = 2,
}

/// <summary>How a House resolves succession. Snapshotted from the founding Clan's
/// dominant sin so each House has a characteristic inheritance pattern that persists
/// across generations even as individual rulers' sins shift.</summary>
public enum InheritanceStyle
{
    /// <summary>Primogeniture — eldest direct descendant of ruling line takes over. The
    /// "traditional" mode. Stable but can produce weak heirs.</summary>
    Pride = 0,
    /// <summary>Wealthiest member of ruling line inherits. Merchant-house mode. Creates
    /// internal competition for accumulation; can produce capable but cold rulers.</summary>
    Greed = 1,
    /// <summary>Strongest cultivator (highest combat strength) inherits. Warrior-house
    /// mode. Naturally selects for battle-tested leaders but risks tyrant problem.</summary>
    Wrath = 2,
    /// <summary>Most active politicker (highest interaction count) inherits. Scheme-house
    /// mode. Rewards political engagement, breeds palace intrigue.</summary>
    Envy = 3,
}
