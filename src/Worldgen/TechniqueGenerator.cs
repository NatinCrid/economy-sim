using EconomySim.Cultivation;
using EconomySim.World;

namespace EconomySim.Worldgen;

public sealed class TechniqueGenerator
{
    private static readonly string[] NameAdjectives =
        ["Heavenly", "Profound", "Verdant", "Crimson", "Azure", "Golden", "Silver", "Black",
         "Five-Element", "Nine-Cycle", "Boundless", "Eternal", "Shattered", "Whispering",
         "Roaring", "Silent", "Burning", "Frozen", "Thundering", "Ancient", "Forgotten"];
    private static readonly string[] NameNouns =
        ["Sutra", "Manual", "Art", "Scripture", "Codex", "Treatise", "Doctrine", "Method",
         "Inheritance", "Canon", "Path", "Record"];
    private static readonly string[] PathNouns =
    {
        "",          // None
        "Qi",
        "Sword",
        "Body",
        "Alchemy",
        "Talisman",
    };

    private readonly Random _rng;

    public TechniqueGenerator(Random rng) { _rng = rng; }

    public void Populate(GameWorld world, int count)
    {
        for (int i = 0; i < count; i++)
        {
            var path = (CultivationPath)(_rng.Next(5) + 1);
            var (gradeTier, gradeSub) = RollGrade();
            var (minR, minS, maxR, maxS) = RollRealmRange(gradeTier);
            string name = $"{Pick(NameAdjectives)} {PathNouns[(int)path]} {Pick(NameNouns)}";
            var t = new Technique(world.NewTechniqueId(), name, path, gradeTier, gradeSub)
            {
                MinRealm = minR,
                MinSubStage = minS,
                MaxRealm = maxR,
                MaxSubStage = maxS,
            };
            world.Techniques[t.Id] = t;
        }
    }

    public (TalentTier tier, TalentSubTier sub) RollGrade()
    {
        double r = _rng.NextDouble();
        var tier = r switch
        {
            < 0.50 => TalentTier.Mortal,
            < 0.78 => TalentTier.Earth,
            < 0.93 => TalentTier.Heaven,
            < 0.985 => TalentTier.Immortal,
            < 0.998 => TalentTier.Saint,
            _ => TalentTier.Divine,
        };
        var sub = (TalentSubTier)_rng.Next(3);
        return (tier, sub);
    }

    private (CultivationRealm minR, CultivationSubStage minS, CultivationRealm maxR, CultivationSubStage maxS) RollRealmRange(TalentTier grade)
    {
        int maxRealmIndex = grade switch
        {
            TalentTier.Mortal => 2,
            TalentTier.Earth => 4,
            TalentTier.Heaven => 6,
            TalentTier.Immortal => 8,
            TalentTier.Saint => 9,
            TalentTier.Divine => 9,
            _ => 1,
        };
        int minRealmIndex = _rng.Next(1, Math.Max(2, maxRealmIndex));
        int maxR = Math.Min(9, minRealmIndex + _rng.Next(1, 4));
        int minS = _rng.Next(4);
        int maxS = _rng.Next(4);
        return ((CultivationRealm)minRealmIndex, (CultivationSubStage)minS, (CultivationRealm)maxR, (CultivationSubStage)maxS);
    }

    private string Pick(string[] arr) => arr[_rng.Next(arr.Length)];
}
