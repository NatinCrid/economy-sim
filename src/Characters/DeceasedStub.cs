using EconomySim.Core;
using EconomySim.Cultivation;

namespace EconomySim.Characters;

/// <summary>
/// Compact replacement for a deceased Character object held in the clan's ghost archive.
/// Keeps only the fields the UI + genealogy + reports actually read post-death (name,
/// dates, cause, parents/spouse, talent tier, final realm) — about 80-200 bytes vs the
/// full Character which runs 500-2000 bytes after all the lists/affinities.
///
/// At ~5M deaths over a 1000y/1M-pop sim run, the savings compound: an estimated 5-10×
/// memory reduction on the dead-character storage, which keeps long runs well clear of
/// the memory cliff that swap-thrashed the 5000y run earlier.
///
/// Mirrors the read-side surface of Character (FullName, AgeIn, DeathDate, DeathCause)
/// so FamilyTab and any other display callers don't need to branch by type.
/// </summary>
public sealed class DeceasedStub
{
    public int Id { get; set; }
    public string GivenName { get; set; } = "";
    public string SurName { get; set; } = "";
    public Gender Gender { get; set; }
    public InGameDate BirthDate { get; set; }
    public InGameDate DeathDate { get; set; }
    public DeathCause DeathCause { get; set; }
    public int NaturalDeathAge { get; set; }
    public int? FatherId { get; set; }
    public int? MotherId { get; set; }
    public int? SpouseId { get; set; }
    public int? AffiliationClanId { get; set; }
    public CultivationRealm Realm { get; set; }
    public CultivationSubStage SubStage { get; set; }
    public TalentTier TalentTier { get; set; }

    /// <summary>Matches Character.FullName format exactly so display code is interchangeable.</summary>
    public string FullName => $"{SurName} {GivenName}";

    /// <summary>Matches Character.AgeIn — anchors on DeathDate so age is "age at death".</summary>
    public int AgeIn(InGameDate now) => BirthDate.YearsUntil(DeathDate);

    public static DeceasedStub From(Character c) => new()
    {
        Id = c.Id,
        GivenName = c.GivenName,
        SurName = c.SurName,
        Gender = c.Gender,
        BirthDate = c.BirthDate,
        DeathDate = c.DeathDate ?? default,
        DeathCause = c.DeathCause,
        NaturalDeathAge = c.NaturalDeathAge,
        FatherId = c.FatherId,
        MotherId = c.MotherId,
        SpouseId = c.SpouseId,
        AffiliationClanId = c.AffiliationClanId,
        Realm = c.Realm,
        SubStage = c.SubStage,
        TalentTier = c.TalentTier,
    };
}
