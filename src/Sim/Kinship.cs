using EconomySim.Characters;
using EconomySim.World;

namespace EconomySim.Sim;

public static class Kinship
{
    public static bool AreCloseRelatives(GameWorld world, Character a, Character b)
    {
        if (a.Id == b.Id) return true;
        if (a.FatherId == b.Id || a.MotherId == b.Id) return true;
        if (b.FatherId == a.Id || b.MotherId == a.Id) return true;
        if (a.ChildrenIds.Contains(b.Id) || b.ChildrenIds.Contains(a.Id)) return true;
        if (a.FatherId is not null && (a.FatherId == b.FatherId || a.FatherId == b.MotherId)) return true;
        if (a.MotherId is not null && (a.MotherId == b.FatherId || a.MotherId == b.MotherId)) return true;
        return false;
    }
}
