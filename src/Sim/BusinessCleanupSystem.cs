using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Economy;
using EconomySim.World;

namespace EconomySim.Sim;

/// <summary>
/// Annual janitor pass — clans demolish their own businesses that aren't pulling weight.
/// Replaces the previous "build forever, never clean up" pattern that grew the world to
/// 72k+ zombie businesses by y450 (each one paying monthly tick cost in BusinessSystem).
///
/// Demolish rules (the only two we use for now — kept narrow on purpose):
///   1. Active=false (already disabled) → demolish
///   2. Dormant — no manager AND no workers — demolish
///
/// Both checks are objective signals already on the Business: a biz with no manager and
/// no workers literally cannot produce anything, so deleting it costs nothing.
///
/// Safety rails:
///   • Singleton-of-kind protected — never demolish the last Farm/Weaver/etc. a clan owns
///   • Player clan skipped — never touch the player's biz
///   • Per-clan cap: at most 10% of fleet demolished per year (min 1) so clans don't suddenly
///     collapse and so a temporarily-unstaffed kind gets a chance to be staffed again
///
/// What we DELIBERATELY do NOT do (yet, may add later):
///   • Stockpile-based demolish (food/cloth surplus) — too easy to misjudge with sin-driven
///     hoarding behavior; user wants to see whether the simple rules are enough first.
///   • List-for-sale before demolish — would need a full inter-clan biz marketplace, which is
///     its own feature.
/// </summary>
public sealed class BusinessCleanupSystem : ISimulationSystem
{
    public bool RunDuringWarmup => false;
    private int _lastYearRun = int.MinValue;

    public static int TotalDemolishedAcrossSim;
    public static int LastYearDemolished;

    public void Advance(InGameDate from, InGameDate to, GameWorld world)
    {
        if (to.Year == _lastYearRun) return;
        _lastYearRun = to.Year;

        int demolishedThisYear = 0;
        foreach (var clan in world.Clans.Values.ToList())
        {
            if (clan.DissolvedDay.HasValue) continue;
            if (clan.Id == world.PlayerClanId) continue;   // never auto-demolish player biz

            var bizList = world.BusinessesOf(clan.Id).ToList();
            if (bizList.Count == 0) continue;

            // Count by kind so singleton protection is correct.
            var countByKind = new Dictionary<BusinessKind, int>();
            foreach (var b in bizList)
                countByKind[b.Kind] = countByKind.GetValueOrDefault(b.Kind) + 1;

            // Maximum biz removed for THIS clan this year — at least 1, at most 10% of fleet.
            int maxRemoveThisClan = System.Math.Max(1, bizList.Count / 10);
            int removedThisClan = 0;

            // Demolish-inactive pass first (those are unambiguous), then dormant pass.
            for (int phase = 0; phase < 2 && removedThisClan < maxRemoveThisClan; phase++)
            {
                foreach (var biz in bizList)
                {
                    if (removedThisClan >= maxRemoveThisClan) break;
                    if (biz.OwnerClanId != clan.Id) continue;   // already demolished

                    bool inactive = !biz.Active;
                    bool dormant = biz.ManagerCharacterId is null && biz.WorkerCharacterIds.Count == 0;

                    bool match = phase == 0 ? inactive : (!inactive && dormant);
                    if (!match) continue;

                    // Singleton protection — never demolish the last of a kind.
                    if (countByKind.GetValueOrDefault(biz.Kind) <= 1) continue;

                    PlayerActions.DemolishBusiness(world, clan.Id, biz.Id);
                    countByKind[biz.Kind] = countByKind[biz.Kind] - 1;
                    removedThisClan++;
                    demolishedThisYear++;
                }
            }
        }

        LastYearDemolished = demolishedThisYear;
        TotalDemolishedAcrossSim += demolishedThisYear;
    }
}
