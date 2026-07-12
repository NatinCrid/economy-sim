using EconomySim.Core;
using EconomySim.Persistence;
using EconomySim.World;
using EconomySim.Worldgen;

namespace EconomySim.Sim;

public sealed class GameSession
{
    public GameWorld World { get; private set; } = null!;
    public GameClock Clock { get; private set; } = null!;
    public Simulation Sim { get; private set; } = null!;
    public SaveManager Saves { get; }

    public string? LastMessage { get; private set; }

    public void SetMessage(string msg) => LastMessage = msg;

    public GameSession(SaveManager saves)
    {
        Saves = saves;
    }

    public void NewGame(int seed = 0, int warmupYears = 5, string playerSurName = "Zhao")
    {
        NewGameWithConfig(BuildDefaultConfig(seed, warmupYears), playerSurName);
    }

    /// <summary>Start a new game with explicit worldgen settings (drives the menu screen).
    /// Replaces the old hardcoded NewGame defaults so the user can dial up/down the world
    /// without editing source.</summary>
    public void NewGameWithConfig(UI.AppConfig cfg, string playerSurName = "Zhao")
    {
        Clock = new GameClock(new InGameDate(1, 1, 1));
        int seed = cfg.ResolveSeed();
        var generator = new WorldGenerator(seed)
        {
            RegionCount = cfg.RegionCount,
            TilesPerRegionSide = 10,
            FamiliesPerSettlementMin = cfg.FamiliesMin,
            FamiliesPerSettlementMax = cfg.FamiliesMax,
            MembersPerFamilyMin = cfg.MembersMin,
            MembersPerFamilyMax = cfg.MembersMax,
            EliteFamilyCount = cfg.EliteFamilies,
            EliteFamilyMemberCount = cfg.EliteFamilySize,
        };
        World = generator.GenerateWorld(Clock.Now);
        Sim = SimulationFactory.BuildStandard(World, Clock, seed);
        Sim.Warmup(days: InGameDate.DaysPerYear * cfg.WarmupYears);
        generator.AddPlayerClan(World, Clock.Now, playerSurName);
        LastMessage = "New game started.";
    }

    private static UI.AppConfig BuildDefaultConfig(int seed, int warmupYears) => new UI.AppConfig
    {
        Mode = UI.AppMode.Play,
        Seed = seed == 0 ? 42 : seed,
        RandomSeed = seed == 0,
        WarmupYears = warmupYears,
    };

    public void QuickSave()
    {
        try
        {
            Saves.Save(World, Clock, Saves.QuickSavePath);
            LastMessage = $"Saved: {Saves.QuickSavePath}";
        }
        catch (Exception ex)
        {
            LastMessage = $"Save failed: {ex.Message}";
        }
    }

    public string SelfTestSaveLoad()
    {
        try
        {
            var tmp = Path.Combine(Path.GetTempPath(), "econsim_selftest" + Saves.QuickSavePath[Saves.QuickSavePath.LastIndexOf('.')..]);
            int beforeChars = World.Characters.Count;
            int beforeClans = World.Clans.Count;
            int beforeRegions = World.Regions.Count;
            int beforeItems = World.ItemDefs.Count;
            int beforeTech = World.Techniques.Count;
            int playerClan = World.PlayerClanId;
            var beforeDate = Clock.Now;

            Saves.Save(World, Clock, tmp);
            var (w, c) = Saves.Load(tmp);
            File.Delete(tmp);

            if (w.Characters.Count != beforeChars) return $"FAIL: char count {beforeChars} -> {w.Characters.Count}";
            if (w.Clans.Count != beforeClans) return $"FAIL: clan count {beforeClans} -> {w.Clans.Count}";
            if (w.Regions.Count != beforeRegions) return $"FAIL: region count {beforeRegions} -> {w.Regions.Count}";
            if (w.ItemDefs.Count != beforeItems) return $"FAIL: itemdef count {beforeItems} -> {w.ItemDefs.Count}";
            if (w.Techniques.Count != beforeTech) return $"FAIL: tech count {beforeTech} -> {w.Techniques.Count}";
            if (w.PlayerClanId != playerClan) return $"FAIL: player clan id {playerClan} -> {w.PlayerClanId}";
            if (!w.Clans.ContainsKey(playerClan)) return $"FAIL: player clan {playerClan} missing after load";
            if (c.Now != beforeDate) return $"FAIL: clock date {beforeDate} -> {c.Now}";
            return "OK";
        }
        catch (Exception ex)
        {
            return $"FAIL: {ex.GetType().Name}: {ex.Message}";
        }
    }

    public bool QuickLoad()
    {
        if (!Saves.QuickSaveExists())
        {
            LastMessage = "No quicksave found.";
            return false;
        }
        try
        {
            var (world, clock) = Saves.Load(Saves.QuickSavePath);
            // Recipes are a static catalog; rebuild them after load using the saved core item ids.
            EconomySim.Economy.RecipeLibrary.Populate(world);
            // Living/business indices aren't persisted — rebuild from the just-loaded dicts.
            world.RebuildIndices();
            World = world;
            Clock = clock;
            Sim = SimulationFactory.BuildStandard(World, Clock);
            OnWorldReplaced?.Invoke();
            LastMessage = $"Loaded: {Saves.QuickSavePath}";
            return true;
        }
        catch (Exception ex)
        {
            LastMessage = $"Load failed: {ex.Message}";
            return false;
        }
    }

    /// <summary>Fired whenever the World reference is replaced (load, new game). Subscribers
    /// (e.g. UI state) use this to drop selections that may no longer reference valid IDs.</summary>
    public event Action? OnWorldReplaced;
}
