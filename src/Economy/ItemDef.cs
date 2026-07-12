using System.Text.Json.Serialization;
using EconomySim.Cultivation;

namespace EconomySim.Economy;

public sealed class ItemDef
{
    public int Id { get; }
    public string Name { get; set; }
    public ItemCategory Category { get; set; }
    public TalentTier GradeTier { get; set; } = TalentTier.Mortal;
    public TalentSubTier GradeSubTier { get; set; } = TalentSubTier.Low;
    public CultivationPath Path { get; set; } = CultivationPath.None;
    public int BasePrice { get; set; }
    public bool IsBulk { get; set; } = true;

    [JsonConstructor]
    public ItemDef(int id, string name, ItemCategory category)
    {
        Id = id;
        Name = name;
        Category = category;
    }
}
