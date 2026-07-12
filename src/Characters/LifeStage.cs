namespace EconomySim.Characters;

public enum LifeStage
{
    Infant,
    Child,
    Teen,
    Adolescent,
    Adult,
    Middle,
    Elder,
}

public static class LifeStages
{
    public static LifeStage FromAge(int age) => age switch
    {
        <= 3 => LifeStage.Infant,
        <= 8 => LifeStage.Child,
        <= 12 => LifeStage.Teen,
        <= 17 => LifeStage.Adolescent,
        <= 32 => LifeStage.Adult,
        <= 49 => LifeStage.Middle,
        _ => LifeStage.Elder,
    };

    public static bool NeedsCare(LifeStage s) => s is LifeStage.Infant or LifeStage.Child;
    /// <summary>Whether this lifestage allows cultivation. CultivationSystem actually gates on
    /// age 8 directly (kids with awakened spirit roots train from age 8 onward), which falls
    /// inside the Child bracket — so any stage Child or later is eligible.</summary>
    public static bool CanCultivate(LifeStage s) => s >= LifeStage.Child;
    public static bool CanWork(LifeStage s) => s >= LifeStage.Adolescent;
    public static bool CanSoloWork(LifeStage s) => s >= LifeStage.Adult;
    public static bool CanMarry(LifeStage s) => s >= LifeStage.Adult;
}
