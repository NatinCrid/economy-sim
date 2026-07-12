namespace EconomySim.Cultivation;

public static class RealmEffects
{
    private static readonly (int VitalityBonus, int HealthBonus)[] PerRealm =
    {
        (0,        0),       // Mortal
        (50,       0),       // Qi Refining
        (200,      10),      // Foundation Establishment
        (600,      30),      // Core Formation (first qualitative shift, slight health bonus)
        (2_000,    150),     // Nascent Soul (significant qualitative being change)
        (8_000,    500),
        (30_000,   2_000),
        (120_000,  10_000),
        (500_000,  50_000),
        (5_000_000, 500_000),
    };

    public static int MaxVitalityBonus(CultivationRealm r) => PerRealm[(int)r].VitalityBonus;
    public static int MaxHealthBonus(CultivationRealm r) => PerRealm[(int)r].HealthBonus;

    /// <summary>NaturalDeathAge floor by realm. Spirit Severing+ become effectively eternal —
    /// 10k+ years of basic lifespan. Set on every realm breakthrough in CultivationSystem so
    /// elders accumulate naturally as the cultivator population matures.</summary>
    public static int LifespanByRealm(CultivationRealm r) => r switch
    {
        CultivationRealm.Mortal => 65,
        CultivationRealm.QiRefining => 120,
        CultivationRealm.FoundationEstablishment => 250,
        CultivationRealm.CoreFormation => 600,
        CultivationRealm.NascentSoul => 2_000,
        CultivationRealm.SpiritSevering => 10_000,
        CultivationRealm.DaoSeeking => 50_000,
        CultivationRealm.ImmortalAscension => 250_000,
        CultivationRealm.TrueImmortal => 1_500_000,
        CultivationRealm.DaoLord => 10_000_000,
        _ => 65,
    };

    /// <summary>HARD CEILING on what realm a given talent tier can ever reach. This is the
    /// xianxia "spiritual root reading" — your talent determines your maximum potential, full
    /// stop. At a tier's ceiling realm, tribulation no longer triggers (the char sits at Peak
    /// forever). Mundane = no cultivation; Divine = theoretical Dao Lord but XP curve makes
    /// it unreachable in practice.</summary>
    public static CultivationRealm MaxRealmForTier(TalentTier t) => t switch
    {
        TalentTier.Mortal => CultivationRealm.QiRefining,
        TalentTier.Earth => CultivationRealm.CoreFormation,
        TalentTier.Heaven => CultivationRealm.NascentSoul,
        TalentTier.Immortal => CultivationRealm.SpiritSevering,
        TalentTier.Saint => CultivationRealm.DaoSeeking,
        TalentTier.Divine => CultivationRealm.DaoLord,                  // theoretical only
        _ => CultivationRealm.Mortal,
    };
}
