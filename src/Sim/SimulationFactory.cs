using EconomySim.Core;
using EconomySim.World;

namespace EconomySim.Sim;

public static class SimulationFactory
{
    public static Simulation BuildStandard(GameWorld world, GameClock clock, int seed = 0)
    {
        return new Simulation(world, clock)
            // Fused per-character events: lifecycle aging + hunger + marriage + birth in one
            // shared traversal. Replaced what used to be 4 separate systems doing 4 dictionary
            // walks each tick. Inside the system itself, each phase runs in parallel where safe.
            .AddSystem(new NpcEventSystem(seed))
            // House-level economy (annual): vassals pay sin-scaled tribute to their ruling clan,
            // and a bloodline's branches pool silver + cultivation resources for a soft split
            // (ruler-boosted, combat-weighted). Runs right after NpcEventSystem so it acts on
            // last year's completed cashflow and BEFORE the Cultivation group consumes herbs.
            .AddSystem(new HouseEconomySystem())
            .AddSystem(new DecaySystem())
            .AddSystem(new NpcFamilyAiSystem())
            // ── First concurrent group: ResourceRegen (writes settlement forage pools) and
            // MarketPriceSystem (writes settlement market prices) touch entirely disjoint
            // state — safest possible test of the parallel-system mechanism. Sub-second
            // savings (these are both <2s) but proves the wiring works.
            .AddSystem(new ConcurrentGroupSystem(
                new ResourceRegenSystem(),
                new MarketPriceSystem(seed)))
            // ── Heavy concurrent group: BusinessSystem (writes clan inv, biz state, settlement
            // tax/payroll) + CultivationSystem (writes char cultivation fields, consumes
            // spirit herbs). Audited as concurrent-safe:
            //   • Both write clan inventories — protected by Inventory + Clan aggregate locks.
            //   • CultivationSystem writes char Realm/SubStage/RealmProgress/Talent — BusinessSystem
            //     never reads or writes those fields.
            //   • CultivationSystem kills chars via tribulation — DEFERRED: collected into a
            //     pending list during the parallel tick, processed sequentially after, so
            //     world.Characters dict mutations don't race with BusinessSystem's iteration.
            //   • world.LogEvent is now lock-protected (multiple systems can safely log).
            // BusinessSystem wall ≈ 100s @ 500y, Cultivation wall ≈ 26s @ 500y. Run concurrent,
            // wall becomes max(~100, ~26) = ~100s — saves ~26s.
            .AddSystem(new ConcurrentGroupSystem(
                new BusinessSystem(),
                new CultivationSystem(seed)))
            .AddSystem(new CraftingSystem(seed))
            .AddSystem(new BanditrySystem(seed))
            // Settlement-level plague outbreaks driven by housing density. Replaces the old
            // per-character monthly disease roll. Annual tick; fires when crowding crosses
            // probability thresholds and kills age-weighted residents.
            .AddSystem(new PlagueSystem(seed))
            // .AddSystem(new ClanSplitSystem(seed))   // TEMP: disabled — investigating whether
            //   splits are crippling production by creating no-business branch clans + leaving
            //   parent clans with stale-high planningPop that suppresses food selling.
            // Merge runs BEFORE dissolution so dying clans get a chance to throw in with a
            // surviving host before total dissolution (assets get dispersed to neighbors).
            .AddSystem(new ClanMergeSystem())
            .AddSystem(new ClanDissolutionSystem())
            // Diplomacy: opinion decay every year + decision ticks for clans whose
            // NextDiplomacyTickYear matches the current ring-buffer slot. Runs last so all
            // opinion-mutating events (raids, conquests, marriages) for this year have fired.
            .AddSystem(new ClanDiplomacySystem(seed))
            // Batched demographic engine for abstracted mortals (Clan.MortalPop). Worldgen
            // now seeds MortalPop directly for Mortal-tier population; this system runs
            // annual aging, elder attrition, births, and talent materialization against it.
            // Earth+ talents and cultivators (Realm >= QiRefining) are still individually
            // tracked as Character objects via NpcEventSystem — they're untouched here.
            .AddSystem(new BatchedDemographicsSystem(seed))
            // Earth+ talents who never broke through to QiRefining within their personal
            // deadline (10-20y from spawn) fade back into the abstract MortalPop. Runs
            // SEQUENTIALLY after BatchedDemographicsSystem (not inside a parallel group)
            // because it mutates world.Characters which other systems might be reading.
            .AddSystem(new TalentVoidingSystem())
            // Annual mitosis: Clans that exceed their cultivation-power-based holding
            // capacity (region-relative threshold) split off a branch Clan. Branches keep
            // the same surname, inherit the parent's House membership (as a branch line),
            // and store ParentClanId for "find lost blood relatives" mechanics.
            .AddSystem(new FamilySplitSystem())
            // Annual janitor pass — clans demolish their inactive + dormant (unstaffed) biz.
            // Pairs with the per-kind build gate in NpcFamilyAiSystem.DecideForFamily.
            // A/B verified (seed=42, 1000y): pop unchanged (±0.1%), but cuts sim wall-clock
            // from 64min → 23min by stopping biz-count growth from compounding through
            // BanditrySystem and BusinessSystem.
            .AddSystem(new BusinessCleanupSystem())
            // Political layer above Clan diplomacy: House founding (powerful Clans declare
            // themselves great houses), succession crises (when ruling line dies), vassal
            // loyalty + defection. Runs LAST so it sees the year's deaths/breakthroughs
            // settled.
            .AddSystem(new HousePoliticsSystem())
            // Clan structure (Phase 1): assign patriarch/elder/disciple/steward/member roles from
            // cultivation strength, age, and job. Runs LAST so realms, materializations, and job/
            // governor assignments for the year are settled. PURELY ADDITIVE — nothing reads roles
            // for decisions yet (see CLAN_STRUCTURE_DESIGN.md).
            .AddSystem(new ClanRoleSystem());
            // MortalPopShadowTracker is no longer registered — once worldgen seeds MortalPop
            // directly, the shadow tracker overwrites those seeds with empty per-char counts
            // (since mortal Characters no longer exist). MortalPop is now authoritative.
    }
}
