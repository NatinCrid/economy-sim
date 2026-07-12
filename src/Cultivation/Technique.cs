using System.Text.Json.Serialization;

namespace EconomySim.Cultivation;

public sealed class Technique
{
    public int Id { get; }
    public string Name { get; set; }
    public CultivationPath Path { get; set; }
    public TalentTier GradeTier { get; set; }
    public TalentSubTier GradeSubTier { get; set; }

    public CultivationRealm MinRealm { get; set; }
    public CultivationSubStage MinSubStage { get; set; }
    public CultivationRealm MaxRealm { get; set; }
    public CultivationSubStage MaxSubStage { get; set; }

    [JsonConstructor]
    public Technique(int id, string name, CultivationPath path, TalentTier gradeTier, TalentSubTier gradeSubTier)
    {
        Id = id;
        Name = name;
        Path = path;
        GradeTier = gradeTier;
        GradeSubTier = gradeSubTier;
    }

    public bool RealmInRange(CultivationRealm r, CultivationSubStage s)
    {
        int level = CultivationRealms.LinearLevel(r, s);
        int min = CultivationRealms.LinearLevel(MinRealm, MinSubStage);
        int max = CultivationRealms.LinearLevel(MaxRealm, MaxSubStage);
        return level >= min && level <= max;
    }

    public string GradeName() => Talents.Display(GradeTier, GradeSubTier);
}
