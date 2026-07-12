using System.Text.Json.Serialization;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.Sim;

namespace EconomySim.Characters;

public sealed class Character
{
    public int Id { get; }
    public string GivenName { get; set; }
    public string SurName { get; set; }
    public Gender Gender { get; }
    public InGameDate BirthDate { get; }

    public InGameDate? DeathDate { get; set; }
    public DeathCause DeathCause { get; set; } = DeathCause.Unknown;

    public int Vitality { get; set; } = 100;
    public int Health { get; set; } = 100;
    public int Mood { get; set; } = 100;

    /// <summary>Cached age in years, refreshed by NpcEventSystem's annual aging pass. Hot loops
    /// read this instead of calling AgeIn(today), which does date math from BirthDate every call.
    /// At ~67k chars × multiple AgeIn calls per tick × 12 ticks/year, the cache saves ~22 ms/yr
    /// on date-math overhead. Updated within ±1 year of true age (day-precise birthday math
    /// not needed for any sim decision).</summary>
    public int Age { get; set; }
    public int MaxVitality { get; set; } = 100;
    public int MaxHealth { get; set; } = 100;
    public int MaxMood { get; set; } = 100;

    /// <summary>Hunger meter, 0 = freshly fed, 100 = starving. Risen by unmet food consumption.
    /// At high values causes mood + health damage. Health 0 from this cause = DeathCause.Hunger.</summary>
    public int Hunger { get; set; }

    /// <summary>The age at which this character will die of natural causes. Rolled uniformly
    /// 50-70 at birth (extended later for cultivators). Death from hunger or violence can occur
    /// earlier; this is the hard upper limit.</summary>
    public int NaturalDeathAge { get; set; } = 65;

    public int? AffiliationClanId { get; set; }

    /// <summary>The tile this character is on. ALWAYS set (every character is somewhere).</summary>
    public int LocationTileId { get; set; }

    /// <summary>The settlement this character is in. Null = on the tile but not inside a settlement
    /// (e.g. living at the clan compound on an owned tile).</summary>
    public int? LocationSettlementId { get; set; }

    public int? SpouseId { get; set; }
    public int? FatherId { get; set; }
    public int? MotherId { get; set; }
    public List<int> ChildrenIds { get; set; } = new();

    public string Role { get; set; } = "";

    /// <summary>Structured clan role (patriarch / elder / disciple / steward / member). Maintained by
    /// ClanRoleSystem from cultivation strength, age, and job. Denormalized for O(1) per-character
    /// lookup; the authoritative rosters live on the Clan. Derived → not serialized (re-assigned by
    /// ClanRoleSystem; defaults None until the first pass after load). See CLAN_STRUCTURE_DESIGN.md.</summary>
    [JsonIgnore]
    public EconomySim.Clans.ClanRole RoleKind { get; set; } = EconomySim.Clans.ClanRole.None;

    public HashSet<TraitId> Traits { get; set; } = new();

    public int NextMarriageCheckDay { get; set; } = int.MaxValue;
    public int NextPregnancyCheckDay { get; set; } = int.MaxValue;

    /// <summary>Sim year when this woman's next fertility slot fires. -1 means she's not
    /// currently scheduled (unmarried, aged out, or just born). Maintained by the fertility
    /// scheduler in NpcEventSystem — see GameWorld._pregnancySlots/_noBabySlots. Combined
    /// with IsScheduledForBirth tells you exactly which 3-year ring slot she's sitting in
    /// so on-death cleanup can find and remove her without scanning all 6 slots.</summary>
    public int NextFertilityYear { get; set; } = -1;
    /// <summary>True if this woman is in a Pregnancy slot (will attempt a birth at fire);
    /// false if she's in a NoBaby slot (cooldown — will re-evaluate at fire). Ignored when
    /// NextFertilityYear is -1.</summary>
    public bool IsScheduledForBirth { get; set; }

    /// <summary>Month index (year×12 + month) when this character is next due for full health
    /// processing (disease roll + elder vitality decay + final health check). Cheap monthly
    /// operations (hunger delta, old-age check) ALWAYS run; this only gates the expensive RNG
    /// draws. Force-activated to current month when hunger crosses a damage threshold or vitality
    /// falls critical, so no one dies "silently" on a multi-month schedule. Initialized to 0
    /// so brand-new characters get checked on their first tick.</summary>
    public int NextHealthCheckMonth { get; set; }
    /// <summary>Month index of the previous full health check — lets the next check apply
    /// N-month catch-up rolls for disease/elder vitality at the right cumulative probability.</summary>
    public int LastHealthCheckMonth { get; set; }

    public TalentTier TalentTier { get; set; } = TalentTier.Mortal;
    public TalentSubTier TalentSubTier { get; set; } = TalentSubTier.Low;
    public int BaseTalent { get; set; } = 10;

    /// <summary>The year by which an Earth+ talent MUST have broken through to Qi Refining.
    /// If they're still Mortal-realm past this year, they're voided back to the abstract
    /// MortalPop — talent without realization fades into anonymity. Set at character creation
    /// for any Earth+ spawn (worldgen, per-char birth, or batched talent emergence) to
    /// today.Year + 10..20 (per-char random). 0 = no deadline (exempt — used for legacy
    /// characters or cultivators who already broke through).</summary>
    public int TalentDeadlineYear { get; set; } = 0;

    public ElementAffinity Affinity { get; set; } = new();

    public CultivationRealm Realm { get; set; } = CultivationRealm.Mortal;
    public CultivationSubStage SubStage { get; set; } = CultivationSubStage.Early;
    public int RealmProgress { get; set; }

    /// <summary>Year this character entered their current Realm. Set at worldgen / materialization
    /// (to the current year) and on each successful breakthrough (in CultivationSystem.AdvanceRealm).
    /// Used to compute "time-at-realm" diagnostics: when a char advances, world tracks
    /// (currentYear - RealmEnteredYear) as the years they spent at the previous realm. Averaged
    /// across advancements per realm to surface "how long does it take an avg char to clear QR".</summary>
    public int RealmEnteredYear { get; set; }

    /// <summary>Number of failed tribulation attempts at the CURRENT realm Peak. Each
    /// "Nothing" outcome increments this; a successful breakthrough resets it to 0 (since
    /// they're attempting a new realm now). RealmTribulation reads this to scale death
    /// chance up — the heavens grow less patient with repeated overreach.</summary>
    public int FailedTribulationAttempts { get; set; }

    public CultivationPath PrimaryPath { get; set; } = CultivationPath.None;
    public List<CultivationPath> SecondaryPaths { get; set; } = new();

    public HashSet<int> LearnedTechniqueIds { get; set; } = new();
    public Dictionary<int, int> TechniqueMastery { get; set; } = new();
    public int? EquippedTechniqueId { get; set; }

    public Job Job { get; set; } = Job.Idle;

    [JsonConstructor]
    public Character(int id, string givenName, string surName, Gender gender, InGameDate birthDate)
    {
        Id = id;
        GivenName = givenName;
        SurName = surName;
        Gender = gender;
        BirthDate = birthDate;
    }

    public string FullName => $"{SurName} {GivenName}";

    [JsonIgnore] public bool IsAlive => DeathDate is null;
    [JsonIgnore] public bool IsMarried => SpouseId is not null;
    [JsonIgnore] public bool IsCultivator => Realm > CultivationRealm.Mortal;

    public double EffectiveTalent() => Talents.Effective(BaseTalent, TalentTier, TalentSubTier);

    public int AgeIn(InGameDate now)
    {
        var anchor = DeathDate ?? now;
        return BirthDate.YearsUntil(anchor);
    }

    public LifeStage StageIn(InGameDate now) => LifeStages.FromAge(AgeIn(now));

    public void RecomputeMaxStats(int baseMaxVitality, int baseMaxHealth, int baseMaxMood)
    {
        MaxVitality = baseMaxVitality + RealmEffects.MaxVitalityBonus(Realm);
        MaxHealth = baseMaxHealth + RealmEffects.MaxHealthBonus(Realm);
        MaxMood = baseMaxMood;
        if (Vitality > MaxVitality) Vitality = MaxVitality;
        if (Health > MaxHealth) Health = MaxHealth;
        if (Mood > MaxMood) Mood = MaxMood;
    }
}
