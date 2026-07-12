using EconomySim.Cultivation;
using EconomySim.World;

namespace EconomySim.Economy;

/// <summary>
/// Static catalog of recipes. Built once at world-gen (after item ids are known). Stored on
/// GameWorld so save/load doesn't need to reconstruct it from code (but the recipes themselves
/// don't change between runs — only the item ids they reference).
/// </summary>
public static class RecipeLibrary
{
    public static void Populate(GameWorld world)
    {
        int nextId = 1;

        // ---- Smelter recipes ----
        Add(world, new Recipe(nextId++, "Smelt Iron Ingot", BusinessKind.Smelter)
        {
            SilverCost = 5,
            FungibleOutputItemDefId = world.Core.IronIngot,
            FungibleOutputQty = 1,
        }.WithInputs((world.Core.IronOre, 3)));

        Add(world, new Recipe(nextId++, "Smelt Spirit Ingot", BusinessKind.Smelter)
        {
            SilverCost = 60,
            RequiredManagerRealm = CultivationRealm.QiRefining,
            FungibleOutputItemDefId = world.Core.SpiritIngot,
            FungibleOutputQty = 1,
        }.WithInputs((world.Core.SpiritOre, 3)));

        // ---- AlchemyShop pill recipes ----
        foreach (var path in new[] { CultivationPath.Qi, CultivationPath.Body, CultivationPath.Sword, CultivationPath.Alchemy, CultivationPath.Talisman })
        {
            // Mortal-grade pill (any manager can craft)
            Add(world, new Recipe(nextId++, $"Mortal {path} Pill", BusinessKind.AlchemyShop)
            {
                SilverCost = 40,
                UniqueOutputCategory = ItemCategory.Pill,
                UniqueOutputPath = path,
                UniqueOutputRealm = CultivationRealm.Mortal,
                UniqueOutputNameTemplate = $"Mortal {path} Pill",
            }.WithInputs((world.Core.CommonHerb, 5)));

            // Qi Refining pill (requires QiRefining+ manager)
            Add(world, new Recipe(nextId++, $"Qi Refining {path} Pill", BusinessKind.AlchemyShop)
            {
                SilverCost = 200,
                RequiredManagerRealm = CultivationRealm.QiRefining,
                UniqueOutputCategory = ItemCategory.Pill,
                UniqueOutputPath = path,
                UniqueOutputRealm = CultivationRealm.QiRefining,
                UniqueOutputNameTemplate = $"Qi Refining {path} Pill",
            }.WithInputs((world.Core.SpiritHerb, 3), (world.Core.CommonHerb, 5)));

            // Foundation pill (requires Foundation+)
            Add(world, new Recipe(nextId++, $"Foundation {path} Pill", BusinessKind.AlchemyShop)
            {
                SilverCost = 1200,
                RequiredManagerRealm = CultivationRealm.FoundationEstablishment,
                UniqueOutputCategory = ItemCategory.Pill,
                UniqueOutputPath = path,
                UniqueOutputRealm = CultivationRealm.FoundationEstablishment,
                UniqueOutputNameTemplate = $"Foundation {path} Pill",
            }.WithInputs((world.Core.SpiritHerb, 10)));
        }

        world.NextRecipeId = nextId;
    }

    private static void Add(GameWorld world, Recipe r) => world.Recipes[r.Id] = r;

    private static Recipe WithInputs(this Recipe r, params (int itemDefId, int qty)[] inputs)
    {
        foreach (var (id, qty) in inputs) r.Inputs.Add(new RecipeInput(id, qty));
        return r;
    }

    public static IEnumerable<Recipe> ForBusiness(GameWorld world, BusinessKind kind)
        => world.Recipes.Values.Where(r => r.ForBusiness == kind);
}
