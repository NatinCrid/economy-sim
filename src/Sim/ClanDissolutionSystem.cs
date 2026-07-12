using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Detects clans with zero living members and dissolves them:
///   - Marks the clan with a `DissolvedDay` (history kept; clan record persists)
///   - Distributes inventory assets equally to up to 4 surviving neighbour clans
///   - Demolishes the dead clan's businesses (workers freed)
///   - Releases the dead clan's owned tiles (open for claiming) and leased slots
///   - Logs an event so the player sees it
/// </summary>
public sealed class ClanDissolutionSystem : ISimulationSystem
{
    public bool RunDuringWarmup => false;

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        foreach (var clan in world.Clans.Values.ToList())
        {
            if (clan.Id == world.PlayerClanId) continue;
            if (clan.DissolvedDay.HasValue) continue;
            bool anyAlive = world.CharactersOf(clan.Id).Any(c => c.IsAlive);
            // Abstracted-mortal layer: a clan with no individual Character objects can still
            // be alive if its MortalPop holds people. The clan continues to exist as a
            // political entity; talented descendants will eventually emerge to be individually
            // tracked. Only dissolve when BOTH the named cultivators are gone AND the abstract
            // pop is empty.
            if (anyAlive) continue;
            if (clan.MortalPop.Total > 0) continue;

            DissolveClan(world, clan, to);
        }
    }

    private static void DissolveClan(GameWorld world, Clan dead, InGameDate today)
    {
        dead.DissolvedDay = today.TotalDays;

        // 1. Aggregate ALL of the dead clan's inventory across its tiles.
        var assets = new Dictionary<int, int>();
        foreach (var inv in dead.InventoriesByTile.Values)
        {
            foreach (var (item, qty) in inv.Counts)
                assets[item] = assets.GetValueOrDefault(item) + qty;
        }
        // Wipe the dead clan's inventories.
        foreach (var inv in dead.InventoriesByTile.Values) inv.Counts.Clear();

        // 2. Find up to 4 beneficiary clans (nearest by region of any of the dead clan's tiles,
        // falling back to any living clan).
        var beneficiaries = FindBeneficiaries(world, dead, max: 4);

        if (assets.Count > 0 && beneficiaries.Count > 0)
        {
            foreach (var (itemId, total) in assets)
            {
                int share = total / beneficiaries.Count;
                int remainder = total % beneficiaries.Count;
                int i = 0;
                foreach (var b in beneficiaries)
                {
                    int amount = share + (i < remainder ? 1 : 0);
                    if (amount > 0)
                    {
                        var anchor = world.CharactersOf(b.Id).FirstOrDefault(m => m.IsAlive);
                        if (anchor is not null)
                        {
                            b.GetOrCreateInventoryAt(anchor.LocationTileId).Add(itemId, amount);
                            // Only track silver inheritance (other inherited items don't show in
                            // the cashflow display — they show in inventory naturally).
                            if (itemId == world.Core.Silver)
                                b.CumulativeSilverInherited += amount;
                        }
                    }
                    i++;
                }
            }
        }

        // 3. Demolish the dead clan's businesses (their workers go Idle via ClearJobAssignment).
        foreach (var biz in world.BusinessesOf(dead.Id).ToList())
        {
            EvictAllStaff(world, biz);
            world.UnregisterBusiness(biz);
        }

        // 4. Free owned tiles.
        foreach (var tid in dead.OwnedTileIds.ToList())
        {
            if (world.Tiles.TryGetValue(tid, out var t) && t.OwnerClanId == dead.Id)
                t.OwnerClanId = null;
        }
        dead.OwnedTileIds.Clear();

        // 5. Release leased settlement slots, owned settlements, and fire dead clan's staff.
        foreach (var s in world.Settlements.Values)
        {
            var slotsToRemove = s.LeasedSlots
                .Where(kv => kv.Value == dead.Id)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var slot in slotsToRemove) s.LeasedSlots.Remove(slot);

            // Owned settlements become unowned — the dead clan's governor/workers are fired
            // (their characters are already dead, but clear the job slots and references).
            if (s.OwnerClanId == dead.Id)
            {
                if (s.GovernorCharacterId is int govId && world.Characters.TryGetValue(govId, out var gov))
                    gov.Job = Job.Idle;
                foreach (var wid in s.WorkerCharacterIds.ToList())
                    if (world.Characters.TryGetValue(wid, out var w)) w.Job = Job.Idle;
                s.GovernorCharacterId = null;
                s.WorkerCharacterIds.Clear();
                s.OwnerClanId = null;
            }
        }

        string heirNote = beneficiaries.Count > 0
            ? $"; assets split among {string.Join(", ", beneficiaries.Take(3).Select(b => b.SurName))}{(beneficiaries.Count > 3 ? ", ..." : "")}"
            : "; no heirs, assets lost";
        world.LogEvent($"The {dead.SurName} family went extinct{heirNote}.");

        // Move the clan out of the LIVING Clans dict into the DissolvedClans archive so per-tick
        // scans of Clans.Values no longer have to walk it. Historical access via GetAnyClan.
        ClanMergeSystem.RecordRetire("dissolved-extinct", world.CharactersOf(dead.Id).Count(m => m.IsAlive), dead.MortalPop.Total);
        world.RetireClan(dead.Id);
    }

    private static List<Clan> FindBeneficiaries(GameWorld world, Clan dead, int max)
    {
        // Try clans in the same regions as the dead clan's owned tiles first, then any living clan.
        var deadRegions = dead.OwnedTileIds
            .Select(tid => world.Tiles.TryGetValue(tid, out var t) ? t.RegionId : -1)
            .Where(r => r >= 0)
            .ToHashSet();

        IEnumerable<Clan> Filter(IEnumerable<Clan> source) => source
            .Where(c => c.Id != dead.Id)
            .Where(c => c.Id != world.PlayerClanId || true) // player CAN inherit (small worlds may have no NPC heirs)
            .Where(c => !c.DissolvedDay.HasValue)
            .Where(c => world.CharactersOf(c.Id).Any(m => m.IsAlive));

        var preferred = new List<Clan>();
        if (deadRegions.Count > 0)
        {
            foreach (var c in Filter(world.Clans.Values))
            {
                var anchor = world.CharactersOf(c.Id).FirstOrDefault(m => m.IsAlive);
                if (anchor is null) continue;
                if (!world.Tiles.TryGetValue(anchor.LocationTileId, out var t)) continue;
                if (deadRegions.Contains(t.RegionId)) preferred.Add(c);
                if (preferred.Count >= max) break;
            }
        }
        if (preferred.Count < max)
        {
            foreach (var c in Filter(world.Clans.Values))
            {
                if (preferred.Contains(c)) continue;
                preferred.Add(c);
                if (preferred.Count >= max) break;
            }
        }
        return preferred;
    }

    private static void EvictAllStaff(GameWorld world, EconomySim.Economy.Business b)
    {
        if (b.ManagerCharacterId is int mid && world.Characters.TryGetValue(mid, out var mgr))
            mgr.Job = Job.Idle;
        foreach (var wid in b.WorkerCharacterIds.ToList())
            if (world.Characters.TryGetValue(wid, out var w)) w.Job = Job.Idle;
        b.ManagerCharacterId = null;
        b.WorkerCharacterIds.Clear();
    }
}
