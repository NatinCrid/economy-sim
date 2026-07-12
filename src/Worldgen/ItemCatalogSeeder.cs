using EconomySim.Cultivation;
using EconomySim.Economy;
using EconomySim.World;

namespace EconomySim.Worldgen;

public static class ItemCatalogSeeder
{
    public static void Seed(GameWorld world)
    {
        world.Core.Silver = AddCurrency(world, "Silver", 1);
        world.Core.Gold = AddCurrency(world, "Gold", 100);
        world.Core.SpiritStoneLow = AddSpiritStone(world, "Low-grade Spirit Stone", TalentTier.Mortal, 250);
        world.Core.SpiritStoneMid = AddSpiritStone(world, "Mid-grade Spirit Stone", TalentTier.Earth, 25_000);
        world.Core.SpiritStoneHigh = AddSpiritStone(world, "High-grade Spirit Stone", TalentTier.Heaven, 2_500_000);

        world.Core.Food = AddBulk(world, "Food", ItemCategory.MundaneGood, 2);
        world.Core.Cloth = AddBulk(world, "Cloth", ItemCategory.MundaneGood, 6);
        world.Core.Timber = AddBulk(world, "Timber", ItemCategory.MundaneGood, 4);

        world.Core.CommonHerb = AddBulk(world, "Common Herb", ItemCategory.Herb, 8);
        world.Core.SpiritHerb = AddBulk(world, "Spirit Herb", ItemCategory.Herb, 150);
        // Mystical Herb — rare drop from cultivator foraging. ~10× the price of Spirit Herb
        // to make it a meaningful income source for cash-strapped cultivator clans that can
        // sell their finds instead of using them.
        world.Core.MysticalHerb = AddBulk(world, "Mystical Herb", ItemCategory.Herb, 1500);

        world.Core.IronOre = AddBulk(world, "Iron Ore", ItemCategory.Ore, 10);
        world.Core.SpiritOre = AddBulk(world, "Spirit Ore", ItemCategory.Ore, 200);
        world.Core.IronIngot = AddBulk(world, "Iron Ingot", ItemCategory.Ore, 35);
        world.Core.SpiritIngot = AddBulk(world, "Spirit Ingot", ItemCategory.Ore, 600);
        // Phase 4: fungible Mortal Pill. Produced by AlchemyShop, consumed for +5 Vitality.
        world.Core.MortalPill = AddBulk(world, "Mortal Pill", ItemCategory.MundaneGood, 20);
    }

    private static int AddCurrency(GameWorld world, string name, int basePrice)
    {
        int id = world.NewItemDefId();
        world.ItemDefs[id] = new ItemDef(id, name, ItemCategory.Currency)
        {
            BasePrice = basePrice,
            IsBulk = true,
        };
        return id;
    }

    private static int AddSpiritStone(GameWorld world, string name, TalentTier grade, int basePrice)
    {
        int id = world.NewItemDefId();
        world.ItemDefs[id] = new ItemDef(id, name, ItemCategory.Currency)
        {
            GradeTier = grade,
            GradeSubTier = TalentSubTier.Mid,
            BasePrice = basePrice,
            IsBulk = true,
        };
        return id;
    }

    private static int AddBulk(GameWorld world, string name, ItemCategory cat, int basePrice)
    {
        int id = world.NewItemDefId();
        world.ItemDefs[id] = new ItemDef(id, name, cat)
        {
            BasePrice = basePrice,
            IsBulk = true,
        };
        return id;
    }
}
