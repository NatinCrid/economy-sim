using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Annual mitosis pass for Clans that have grown too large for their cultivation power to
/// hold together. Replaces the older flat-threshold ClanSplitSystem with the design the user
/// specified:
///
///   • Threshold scales with the Clan's "holding power" — number of Core+ cultivators
///     determines how many people the family can keep together.
///   • Threshold ALSO scales with the regional average clan size — a clan in a sparse
///     region splits earlier than the same-size clan in a dense region.
///   • Branches keep the SAME SURNAME (blood-preserving) and inherit the parent's HouseId
///     (if any) as a branch Clan in the same House.
///   • Parent retains Core+ cultivators (the elders that decided the split is needed
///     stay home); branch takes a slice of mortals + lower-realm cultivators.
///   • Branch's ParentClanId points back to the original Clan — enables future "find lost
///     blood relatives and reunite" diplomatic action.
///
/// Triggers once per year. Capped at one split per Clan per year (no chain-splitting in
/// a single tick).
/// </summary>
public sealed class FamilySplitSystem : ISimulationSystem, ITimedSystem
{
    public bool RunDuringWarmup => false;
    private int _lastYearProcessed = int.MinValue;

    /// <summary>How much "holding capacity" each cultivator realm contributes. Higher realms
    /// command authority over much larger populations — the curve is steep so that the
    /// difference between a small Foundation-led family and a Spirit-Severing great house
    /// is genuinely about three orders of magnitude. Calibrated for the 100M-pop world
    /// target: most clans split into branches, only multi-Nascent or SS-led houses can
    /// hold tens of thousands.</summary>
    private const int CapacityPerQiRefining = 100;
    private const int CapacityPerFoundation = 700;
    private const int CapacityPerCoreFormation = 3000;
    private const int CapacityPerNascentSoul = 10000;
    private const int CapacityPerSpiritSevering = 50000;

    /// <summary>Floor on holding capacity — a small extended family can sustain itself
    /// without cultivators. Set high enough that worldgen clans don't immediately split.</summary>
    private const int BaseCapacity = 300;

    /// <summary>Hard minimum total size before a split can even be considered. Below this,
    /// the clan is too small to meaningfully bifurcate — splitting would just create two
    /// non-viable fragments.</summary>
    private const int MinSizeForSplit = 400;

    /// <summary>Branch must inherit at least one Earth+ Character to be politically viable.
    /// If parent doesn't have at least 2 movable characters, no split — without a movable
    /// cultivator the branch would just be a pop counter with no leadership.</summary>
    private const int MinMovableCharsForSplit = 2;

    /// <summary>Multiplier on the regional average clan size. If region average is 500
    /// and the multiplier is 2.0, a clan can be up to 1000 before hitting region-relative
    /// split pressure.</summary>
    private const double RegionAverageMultiplier = 2.5;

    public string PerfPrefix => "split";
    public Dictionary<string, double> PhaseTimingsMs { get; } = new();

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        if (to.Year == _lastYearProcessed) return;
        _lastYearProcessed = to.Year;
        using var _perf = PhaseTimingsMs.Measure("Family split annual", world.PerfEnabled);

        // Precompute regional average clan sizes so we don't recompute per-clan.
        var regionAvgSize = ComputeRegionalAverages(world);

        // Snapshot — we'll be adding new Clans during the pass.
        var candidates = world.Clans.Values.ToList();
        foreach (var clan in candidates)
        {
            if (clan.DissolvedDay.HasValue) continue;
            if (clan.Id == world.PlayerClanId) continue;
            int size = ClanSize(world, clan);
            if (size < MinSizeForSplit) continue;   // tiny clans never split — would create non-viable fragments
            int movableChars = CountMovableChars(world, clan);
            if (movableChars < MinMovableCharsForSplit) continue;   // need leadership for the branch

            int holdingCap = HoldingCapacity(world, clan);
            int regionAvg = regionAvgSize.GetValueOrDefault(clan.HomeRegionId, 100);
            int regionThreshold = (int)(regionAvg * RegionAverageMultiplier);
            // Effective threshold: a clan must exceed BOTH its cultivation-driven holding
            // capacity AND the region-relative threshold to split. Either alone is fine —
            // strong clans can outgrow their region's norm; weak clans split when even
            // regional pressure breaks them.
            int splitThreshold = System.Math.Max(holdingCap, regionThreshold);
            if (size <= splitThreshold) continue;
            TrySplit(world, clan, to);
        }
    }

    private static int CountMovableChars(GameWorld world, Clan clan)
    {
        int n = 0;
        foreach (var c in world.CharactersOf(clan.Id))
        {
            if (!c.IsAlive) continue;
            if (c.Realm >= CultivationRealm.FoundationEstablishment) continue;
            n++;
        }
        return n;
    }

    /// <summary>Compute average clan size per region in one pass. Used to gauge how big
    /// is "too big" relative to neighbors.</summary>
    private static Dictionary<int, int> ComputeRegionalAverages(GameWorld world)
    {
        var totalByRegion = new Dictionary<int, long>();
        var countByRegion = new Dictionary<int, int>();
        foreach (var clan in world.Clans.Values)
        {
            if (clan.DissolvedDay.HasValue) continue;
            if (clan.HomeRegionId < 0) continue;
            int size = ClanSize(world, clan);
            int region = clan.HomeRegionId;
            totalByRegion[region] = totalByRegion.GetValueOrDefault(region) + size;
            countByRegion[region] = countByRegion.GetValueOrDefault(region) + 1;
        }
        var avg = new Dictionary<int, int>();
        foreach (var (region, total) in totalByRegion)
        {
            int n = countByRegion.GetValueOrDefault(region);
            avg[region] = n > 0 ? (int)(total / n) : 100;
        }
        return avg;
    }

    /// <summary>Total population — Characters + MortalPop.</summary>
    private static int ClanSize(GameWorld world, Clan clan)
    {
        int chars = world.CharactersOf(clan.Id).Count(c => c.IsAlive);
        return chars + clan.MortalPop.Total;
    }

    /// <summary>Sum of per-realm holding capacity contributions. Higher-realm members
    /// command authority over more kin. Spirit Severing + Dao Seeking + above ignored
    /// for capacity — those cultivators have largely transcended mortal politics.</summary>
    private static int HoldingCapacity(GameWorld world, Clan clan)
    {
        int cap = BaseCapacity;
        foreach (var c in world.CharactersOf(clan.Id))
        {
            if (!c.IsAlive) continue;
            cap += c.Realm switch
            {
                CultivationRealm.QiRefining          => CapacityPerQiRefining,
                CultivationRealm.FoundationEstablishment => CapacityPerFoundation,
                CultivationRealm.CoreFormation       => CapacityPerCoreFormation,
                CultivationRealm.NascentSoul         => CapacityPerNascentSoul,
                CultivationRealm.SpiritSevering      => CapacityPerSpiritSevering,
                _ => 0,
            };
        }
        return cap;
    }

    /// <summary>Create a branch Clan, transfer roughly half the parent's MortalPop and a
    /// portion of the lower-realm Characters. Branch keeps the parent's surname (blood
    /// preserved), inherits the parent's HouseId as a branch (NOT vassal), and tracks
    /// ParentClanId so the lineage can be queried for future "reunite blood" mechanics.</summary>
    private static void TrySplit(GameWorld world, Clan parent, InGameDate today)
    {
        // Create the branch — same surname, fresh ID.
        var branch = new Clan(world.NewClanId(), parent.SurName)
        {
            ParentClanId = parent.Id,
            HouseId = parent.HouseId,    // join parent's House (if any) as a branch
            HomeRegionId = parent.HomeRegionId,
            StartingRegionName = parent.StartingRegionName,
            RiskTolerance = parent.RiskTolerance,
            Sentiment = parent.Sentiment,
            // Inherit some personality but not blindly — drift each sin slightly so the
            // branch has its own character over generations.
            Pride = parent.Pride,
            Greed = parent.Greed,
            Lust = parent.Lust,
            Envy = parent.Envy,
            Gluttony = parent.Gluttony,
            Wrath = parent.Wrath,
            Sloth = parent.Sloth,
        };
        world.Clans[branch.Id] = branch;

        // If the parent is in a House and is itself the ruling Clan (or a branch under it),
        // register the new branch with the House so political queries find it.
        if (parent.HouseId is int houseId && world.Houses.TryGetValue(houseId, out var house))
        {
            if (!house.BranchClanIds.Contains(branch.Id))
                house.BranchClanIds.Add(branch.Id);
        }

        // Move ~30% of the parent's MortalPop to the branch (per-bracket, age structure
        // preserved). Less aggressive than 50% so the parent stays viable after splitting
        // and doesn't immediately want to split again.
        int moveChild = parent.MortalPop.Child * 3 / 10;
        int moveAdol  = parent.MortalPop.Adolescent * 3 / 10;
        int moveAdult = parent.MortalPop.Adult * 3 / 10;
        int moveElder = parent.MortalPop.Elder * 3 / 10;
        parent.MortalPop.Remove(MortalAgeBracket.Child, moveChild);
        parent.MortalPop.Remove(MortalAgeBracket.Adolescent, moveAdol);
        parent.MortalPop.Remove(MortalAgeBracket.Adult, moveAdult);
        parent.MortalPop.Remove(MortalAgeBracket.Elder, moveElder);
        branch.MortalPop.Add(MortalAgeBracket.Child, moveChild);
        branch.MortalPop.Add(MortalAgeBracket.Adolescent, moveAdol);
        branch.MortalPop.Add(MortalAgeBracket.Adult, moveAdult);
        branch.MortalPop.Add(MortalAgeBracket.Elder, moveElder);

        // Move ~30% of lower-realm Characters (Mortal-realm Earth+ talents + QiRefining).
        // KEEP all Foundation+ cultivators with the parent — the elders that command authority
        // stay home; the younger talents found the cadet line.
        var movableChars = world.CharactersOf(parent.Id)
            .Where(c => c.IsAlive && c.Realm < CultivationRealm.FoundationEstablishment)
            .ToList();
        int toMove = movableChars.Count * 3 / 10;
        for (int i = 0; i < toMove; i++)
        {
            var c = movableChars[i];
            int? oldClan = c.AffiliationClanId;
            c.AffiliationClanId = branch.Id;
            world.UpdateClanMembership(c, oldClan, branch.Id);
        }

        // Divide PROVISIONS with the cadet line: 25% of silver (nest egg) PLUS 30% of food + cloth
        // — matching the 30% of mouths the branch takes. Without the food/cloth share a branch was
        // born with thousands of mortals and an EMPTY granary while the parent kept its entire glut,
        // so the branch's people starved en masse within a decade (the dominant cause of branch
        // extinction). It still gets no businesses/settlements/tiles — it must build its own
        // production/trade — but it starts with provisions to keep its people alive while it does.
        TransferStartingStake(world, parent, branch);

        world.LogEvent($"{parent.SurName} clan branched — new {branch.SurName} branch (#{branch.Id}) split off with {branch.MortalPop.Total} mortals + {toMove} cultivator-line members.");
    }

    /// <summary>Give the branch its starting stake, deposited at the parent's first owned tile:
    /// 25% of silver (nest egg) plus 30% of food + cloth (matching the 30% of mouths it took, so
    /// its people don't immediately starve). Aggregated across the parent's tile inventories.
    /// Businesses/settlements/tiles/herbs/pills still DON'T transfer — the branch must build its
    /// own production; this just hands it provisions to survive the bootstrap.</summary>
    private static void TransferStartingStake(GameWorld world, Clan parent, Clan branch)
    {
        int anchorTile = parent.OwnedTileIds.Count > 0
            ? parent.OwnedTileIds.First()
            : parent.InventoriesByTile.Keys.FirstOrDefault();
        if (anchorTile == 0) return;

        int Move(int itemDef, double fraction)
        {
            int total = parent.TotalOf(itemDef);
            int share = (int)(total * fraction);
            if (share <= 0) return 0;
            int taken = parent.TryConsumeAggregate(itemDef, share);
            if (taken > 0) branch.GetOrCreateInventoryAt(anchorTile).Add(itemDef, taken);
            return taken;
        }

        int silverStake = Move(world.Core.Silver, 0.25);   // financial nest egg
        // Track the silver gift on both sides so the cashflow report reconciles (parent's silver
        // drops, branch's rises — previously neither was counted).
        if (silverStake > 0)
        {
            parent.CumulativeSilverGiftedToKin += silverStake;
            branch.CumulativeSilverInherited += silverStake;
        }
        Move(world.Core.Food, 0.30);     // feed the mouths it took — prevents the split-induced famine
        Move(world.Core.Cloth, 0.30);
    }
}
