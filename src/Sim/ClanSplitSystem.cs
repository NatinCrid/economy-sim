using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.World;
using EconomySim.Worldgen;

namespace EconomySim.Sim;

/// <summary>
/// When a clan grows past SplitThreshold living members, half the IDLE (job-less) members
/// branch off into a brand-new clan with a fresh random surname. The branch takes 25% of the
/// parent's silver + items but inherits NO businesses, settlements, or tiles — the parent
/// keeps all infrastructure, the branch starts fresh.
///
/// Why this exists: clans were bottling up into mega-clans that hit local food/land limits
/// then stagnated or died. Splitting at 500 spreads population geographically (eventually,
/// via existing AI) and keeps any single clan from becoming a monolithic resource sink.
///
/// Split mechanics:
///   • Trigger: clan has ≥500 living members
///   • Eligible to move: only IDLE members (employed members keep their jobs, stay with parent)
///   • Family-unit cohesion: married couples + their minor children move together
///   • Even-split heuristic: sort family units by oldest-member's age, then alternate
///     assignment to old/new — gives roughly equal age + gender distribution by chance
///   • Resources: 25% of every item type (including silver) transferred to the branch
///   • Branch identity: random surname (no parent-link tracking for now — user explicitly
///     skipped that to keep the world from accumulating lineage state)
/// </summary>
public sealed class ClanSplitSystem : ISimulationSystem
{
    private const int SplitThreshold = 1000;
    private const double ResourceShareToBranch = 0.25;

    private readonly int _seed;
    private int _lastTickedYear = int.MinValue;

    public ClanSplitSystem(int seed = 0) { _seed = seed == 0 ? Environment.TickCount : seed; }
    public bool RunDuringWarmup => false;

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        if (to.Year == _lastTickedYear) return;
        if (_lastTickedYear == int.MinValue) { _lastTickedYear = to.Year; return; }
        _lastTickedYear = to.Year;

        // Snapshot to a list — we're going to mutate world.Clans (adding new clans) during iteration.
        var candidates = world.Clans.Values.ToList();
        foreach (var clan in candidates)
        {
            if (clan.Id == world.PlayerClanId) continue;
            if (clan.DissolvedDay.HasValue) continue;
            var living = world.CharactersOf(clan.Id);
            int alive = living.Count(m => m.IsAlive);
            if (alive < SplitThreshold) continue;
            TrySplit(world, clan, to);
        }
    }

    private void TrySplit(GameWorld world, Clan parent, InGameDate today)
    {
        var members = world.CharactersOf(parent.Id);
        // Only idle members can be moved — employed members keep their job in the parent clan.
        var movable = members.Where(c => c.IsAlive && c.Job.Kind == JobKind.Idle).ToList();
        if (movable.Count < 40) return;   // skip if too few idle to make a meaningful split

        // Group into family units (married couple + minor children stay together).
        var units = GroupIntoFamilyUnits(movable);

        // Sort units by oldest member's age descending so alternating produces balanced ages
        // on both sides. Tie-break by total unit size so we mix unit shapes across the split.
        units.Sort((a, b) =>
        {
            int aMax = a.Max(c => c.Age), bMax = b.Max(c => c.Age);
            if (aMax != bMax) return bMax - aMax;
            return b.Count - a.Count;
        });

        // Alternate-assign units to branch vs parent. Branch starts true → odd-indexed (0,2,...)
        // go to branch, evens stay with parent. This gives ~50/50 by family unit count and
        // approximately balanced age + gender distributions on both sides.
        var movingIds = new HashSet<int>();
        for (int i = 0; i < units.Count; i++)
        {
            if (i % 2 == 0)
                foreach (var c in units[i]) movingIds.Add(c.Id);
        }
        if (movingIds.Count == 0) return;

        // Create the branch clan with a random surname seeded by clan id + year.
        var rng = new Random(HashCode.Combine(_seed, parent.Id, today.Year));
        var names = new NameGenerator(rng);
        int branchId = world.NewClanId();
        var branch = new Clan(branchId, names.SurName());
        world.Clans[branchId] = branch;

        // Inherit personality + sentiment so the branch behaves coherently from day one.
        branch.RiskTolerance = parent.RiskTolerance;
        branch.Sentiment = parent.Sentiment;
        branch.HomeRegionId = parent.HomeRegionId;
        branch.StartingRegionName = parent.StartingRegionName;
        branch.RecentPeakPopulationCount = movingIds.Count;   // fresh peak = their starting size

        // Reassign each moving member to the branch. Also rename their surname to match.
        foreach (var c in movable.Where(m => movingIds.Contains(m.Id)))
        {
            int? oldClanId = c.AffiliationClanId;
            c.AffiliationClanId = branchId;
            c.SurName = branch.SurName;
            world.UpdateClanMembership(c, oldClanId, branchId);
        }

        // Transfer 25% of silver + every other item type from parent to branch.
        TransferResources(world, parent, branch);

        world.LogEvent($"{parent.SurName} clan split — {movingIds.Count} members founded the {branch.SurName} clan.");
    }

    /// <summary>Group characters into family units. A unit = a married couple + their minor
    /// children (age &lt; 16). An unmarried adult is a unit of one. We keep these intact
    /// across a split so families aren't ripped apart.</summary>
    private static List<List<Character>> GroupIntoFamilyUnits(List<Character> chars)
    {
        var idLookup = chars.ToDictionary(c => c.Id);
        var grouped = new HashSet<int>();
        var units = new List<List<Character>>();

        foreach (var c in chars)
        {
            if (grouped.Contains(c.Id)) continue;
            var unit = new List<Character> { c };
            grouped.Add(c.Id);

            // Pull spouse in if eligible.
            if (c.SpouseId is int sid && idLookup.TryGetValue(sid, out var spouse) && !grouped.Contains(sid))
            {
                unit.Add(spouse);
                grouped.Add(sid);
            }

            // Pull minor children (age < 16) of either parent in this unit.
            foreach (var maybe in chars)
            {
                if (grouped.Contains(maybe.Id)) continue;
                if (maybe.Age >= 16) continue;
                bool isMyChild = unit.Any(parent =>
                    maybe.FatherId == parent.Id || maybe.MotherId == parent.Id);
                if (isMyChild)
                {
                    unit.Add(maybe);
                    grouped.Add(maybe.Id);
                }
            }
            units.Add(unit);
        }
        return units;
    }

    /// <summary>Move ResourceShareToBranch (25%) of every item the parent holds across all
    /// tiles into the branch's inventory at the parent's anchor tile. Branch literally
    /// "shares" the tile until its members move via the normal AI claim/biz mechanics.</summary>
    private static void TransferResources(GameWorld world, Clan parent, Clan branch)
    {
        int anchorTile = parent.OwnedTileIds.Count > 0
            ? parent.OwnedTileIds.First()
            : parent.InventoriesByTile.Keys.FirstOrDefault();
        if (anchorTile == 0) return;

        // Aggregate parent's holdings by item.
        var totals = new Dictionary<int, int>();
        foreach (var inv in parent.InventoriesByTile.Values)
            foreach (var (item, qty) in inv.Counts)
                totals[item] = totals.GetValueOrDefault(item) + qty;

        var branchInv = branch.GetOrCreateInventoryAt(anchorTile);
        foreach (var (item, total) in totals)
        {
            int toBranch = (int)(total * ResourceShareToBranch);
            if (toBranch <= 0) continue;
            int taken = parent.TryConsumeAggregate(item, toBranch);
            if (taken > 0) branchInv.Add(item, taken);
        }
    }
}
