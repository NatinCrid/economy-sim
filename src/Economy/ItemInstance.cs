using System.Text.Json.Serialization;
using EconomySim.Cultivation;

namespace EconomySim.Economy;

/// <summary>
/// A unique, individually-tracked item (pills, manuals, special artifacts). Unlike ItemDef
/// (which represents a fungible bulk-good type), each ItemInstance is its own object with its
/// own grade, crafter, and history. Pills and manuals use these.
/// </summary>
public sealed class ItemInstance
{
    public int Id { get; }
    public string Name { get; set; } = "";
    public ItemCategory Category { get; set; }

    public CultivationPath Path { get; set; } = CultivationPath.None;
    public TalentTier GradeTier { get; set; } = TalentTier.Mortal;
    public TalentSubTier GradeSubTier { get; set; } = TalentSubTier.Low;

    // For pills: the realm tier the pill targets. For manuals: the realm the technique covers.
    public CultivationRealm Realm { get; set; } = CultivationRealm.Mortal;

    public int CrafterCharacterId { get; set; }
    public int CraftedOnDay { get; set; }

    [JsonConstructor]
    public ItemInstance(int id) { Id = id; }

    public string GradeDisplay() => Talents.Display(GradeTier, GradeSubTier);
}
