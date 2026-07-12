namespace EconomySim.Cultivation;

public enum CultivationRealm
{
    Mortal = 0,
    QiRefining = 1,
    FoundationEstablishment = 2,
    CoreFormation = 3,
    NascentSoul = 4,
    SpiritSevering = 5,
    DaoSeeking = 6,
    ImmortalAscension = 7,
    TrueImmortal = 8,
    DaoLord = 9,
}

public enum CultivationSubStage
{
    Early = 0,
    Mid = 1,
    Late = 2,
    Peak = 3,
}

public static class CultivationRealms
{
    public static string Display(CultivationRealm r) => r switch
    {
        CultivationRealm.Mortal => "Mortal",
        CultivationRealm.QiRefining => "Qi Refining",
        CultivationRealm.FoundationEstablishment => "Foundation Establishment",
        CultivationRealm.CoreFormation => "Core Formation",
        CultivationRealm.NascentSoul => "Nascent Soul",
        CultivationRealm.SpiritSevering => "Spirit Severing",
        CultivationRealm.DaoSeeking => "Dao Seeking",
        CultivationRealm.ImmortalAscension => "Immortal Ascension",
        CultivationRealm.TrueImmortal => "True Immortal",
        CultivationRealm.DaoLord => "Dao Lord",
        _ => r.ToString(),
    };

    public static string DisplayShort(CultivationRealm r, CultivationSubStage s)
    {
        if (r == CultivationRealm.Mortal) return "Mortal";
        return $"{s} {Display(r)}";
    }

    public static int LinearLevel(CultivationRealm r, CultivationSubStage s) => (int)r * 4 + (int)s;
}
