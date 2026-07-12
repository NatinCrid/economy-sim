namespace EconomySim.Cultivation;

public enum TalentTier
{
    Mortal = 0,
    Earth = 1,
    Heaven = 2,
    Immortal = 3,
    Saint = 4,
    Divine = 5,
}

public enum TalentSubTier
{
    Low = 0,
    Mid = 1,
    High = 2,
}

public static class Talents
{
    // Row order matches enum: Mortal=0..Divine=5. Mortal multipliers absorbed the old
    // Mundane row's slot — everyone now starts as Mortal (no "no spiritual root" tier).
    public static readonly double[,] TierMultiplier =
    {
        { 0.40, 0.65, 1.00 },
        { 1.40, 2.00, 2.80 },
        { 4.00, 5.50, 7.50 },
        { 11.0, 15.0, 20.0 },
        { 30.0, 50.0, 75.0 },
        { 110.0, 160.0, 220.0 },
    };

    public static double MultiplierFor(TalentTier t, TalentSubTier s) => TierMultiplier[(int)t, (int)s];

    public static double Effective(int baseScore, TalentTier t, TalentSubTier s) => baseScore * MultiplierFor(t, s);

    public static string Display(TalentTier t, TalentSubTier s) => $"{s} {t}";
}
