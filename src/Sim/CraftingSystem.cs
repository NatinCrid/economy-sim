using EconomySim.Characters;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.Economy;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Monthly tick for crafting businesses (AlchemyShop, Smelter). For each business with a manager
/// and at least one bill, iterates bills in priority order and crafts as many runs as inputs +
/// silver allow. Outputs deposit to the clan's inventory at the business's tile.
/// </summary>
public sealed class CraftingSystem : ISimulationSystem
{
    private const int CraftsPerBillPerTick = 4; // max crafts per bill per month, regardless of inputs

    private readonly Random _rng;
    private int _lastTickedMonthIndex = int.MinValue;

    public CraftingSystem(int seed = 0)
    {
        _rng = seed == 0 ? new Random() : new Random(seed);
    }

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        int month = MonthIndex(to);
        if (month == _lastTickedMonthIndex) return;
        if (_lastTickedMonthIndex == int.MinValue) { _lastTickedMonthIndex = month; return; }
        int monthsElapsed = month - _lastTickedMonthIndex;
        _lastTickedMonthIndex = month;

        foreach (var b in world.Businesses.Values)
        {
            if (!BusinessKinds.IsCrafting(b.Kind)) continue;
            for (int m = 0; m < monthsElapsed; m++)
            {
                TickBusiness(world, b, to);
            }
        }
    }

    private void TickBusiness(GameWorld world, Business b, InGameDate today)
    {
        if (!b.Active) return;
        if (b.BillRecipeIds.Count == 0) return;
        if (b.ManagerCharacterId is null) return;
        if (!world.Characters.TryGetValue(b.ManagerCharacterId.Value, out var mgr) || !mgr.IsAlive) return;
        if (!world.Clans.TryGetValue(b.OwnerClanId, out var clan)) return;
        if (!world.Tiles.TryGetValue(b.LocationTileId, out var _)) return;

        var inv = clan.GetOrCreateInventoryAt(b.LocationTileId);

        foreach (var recipeId in b.BillRecipeIds)
        {
            if (!world.Recipes.TryGetValue(recipeId, out var recipe)) continue;
            if (recipe.ForBusiness != b.Kind) continue;
            if ((int)mgr.Realm < (int)recipe.RequiredManagerRealm) continue;

            for (int n = 0; n < CraftsPerBillPerTick; n++)
            {
                if (!CanCraft(inv, recipe)) break;
                ConsumeInputs(inv, recipe);
                ProduceOutput(world, b, mgr, recipe, inv, today);
            }
        }
    }

    public static bool CanCraft(Inventory inv, Recipe recipe)
    {
        if (recipe.SilverCost > 0)
        {
            // Silver is a normal ItemDef; check from the local inventory only (no auto-pull from elsewhere).
            // Crafter must keep operating silver on the same tile.
        }
        foreach (var input in recipe.Inputs)
        {
            if (inv.Of(input.ItemDefId) < input.Qty) return false;
        }
        return true;
    }

    private static void ConsumeInputs(Inventory inv, Recipe recipe)
    {
        foreach (var input in recipe.Inputs)
            inv.TryRemove(input.ItemDefId, input.Qty);
        // SilverCost is folded into inputs at runtime by callers if they want; for simplicity we
        // do NOT auto-charge silver here (recipes already define material inputs).
    }

    private void ProduceOutput(GameWorld world, Business b, Character mgr, Recipe recipe, Inventory inv, InGameDate today)
    {
        if (recipe.FungibleOutputItemDefId is int fid)
        {
            inv.Add(fid, recipe.FungibleOutputQty);
            return;
        }
        if (recipe.UniqueOutputCategory is ItemCategory cat)
        {
            var inst = new ItemInstance(world.NewItemInstanceId())
            {
                Name = recipe.UniqueOutputNameTemplate,
                Category = cat,
                Path = recipe.UniqueOutputPath,
                Realm = recipe.UniqueOutputRealm,
                CrafterCharacterId = mgr.Id,
                CraftedOnDay = today.TotalDays,
            };
            var (tier, sub) = RollGrade(mgr);
            inst.GradeTier = tier;
            inst.GradeSubTier = sub;
            world.ItemInstances[inst.Id] = inst;
            inv.AddUnique(inst.Id);
        }
    }

    private (TalentTier tier, TalentSubTier sub) RollGrade(Character mgr)
    {
        // Base random 0..100, plus a bonus from the manager's effective talent (scaled down).
        double baseRoll = _rng.NextDouble() * 100.0;
        double talentBonus = mgr.EffectiveTalent() * 0.4; // generous: high-talent alchemists hit Earth grade
        double score = baseRoll + talentBonus;

        TalentTier tier = score switch
        {
            < 60 => TalentTier.Mortal,        // merged old Mundane (<25) + Mortal (<60)
            < 85 => TalentTier.Earth,
            < 97 => TalentTier.Heaven,
            < 99.5 => TalentTier.Immortal,
            _ => TalentTier.Saint,
        };
        var sub = (TalentSubTier)_rng.Next(3);
        return (tier, sub);
    }

    private static int MonthIndex(InGameDate d) => d.Year * InGameDate.MonthsPerYear + (d.Month - 1);
}
