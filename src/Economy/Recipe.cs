using EconomySim.Cultivation;

namespace EconomySim.Economy;

public readonly record struct RecipeInput(int ItemDefId, int Qty);

public sealed class Recipe
{
    public int Id { get; }
    public string Name { get; }
    public BusinessKind ForBusiness { get; }
    public CultivationRealm RequiredManagerRealm { get; init; } = CultivationRealm.Mortal;
    public List<RecipeInput> Inputs { get; } = new();
    public int SilverCost { get; init; }

    // For unique-item outputs (pills, manuals).
    public ItemCategory? UniqueOutputCategory { get; init; }
    public CultivationPath UniqueOutputPath { get; init; } = CultivationPath.None;
    public CultivationRealm UniqueOutputRealm { get; init; } = CultivationRealm.Mortal;
    public string UniqueOutputNameTemplate { get; init; } = "";

    // For fungible outputs (ingots, refined goods).
    public int? FungibleOutputItemDefId { get; init; }
    public int FungibleOutputQty { get; init; } = 1;

    public Recipe(int id, string name, BusinessKind forBusiness)
    {
        Id = id;
        Name = name;
        ForBusiness = forBusiness;
    }
}
