namespace EconomySim.UI;

/// <summary>
/// Setup options chosen on the menu screen. Replaces what GameSession.NewGame used to hardcode,
/// so the user controls worldgen knobs without editing source. Used by both Play mode (boots
/// into game with these settings) and Simulate mode (runs headless with these settings + the
/// SimYears duration).
/// </summary>
public sealed class AppConfig
{
    public AppMode Mode { get; set; } = AppMode.Play;

    // Worldgen
    public int RegionCount { get; set; } = 30;
    public int FamiliesMin { get; set; } = 3;
    public int FamiliesMax { get; set; } = 7;
    // Bumped 100/150 → 1500/2250 to match WorldGenerator defaults for the 100M-pop target.
    // GUI sims previously started at ~120k mortals because of these stale config defaults.
    public int MembersMin { get; set; } = 1500;
    public int MembersMax { get; set; } = 2250;
    public int EliteFamilies { get; set; } = 6;
    public int EliteFamilySize { get; set; } = 70;
    public int WarmupYears { get; set; } = 5;

    // Simulation-mode only
    public int SimYears { get; set; } = 500;

    // Resume (Simulate mode): continue a prior run from its resume.sav.json instead of generating a
    // fresh world. When ResumeFromSave is on, ResumeSaveFolder names the run folder under saves/
    // (e.g. "2000y_seed42") and ResumeAddYears is how many more years to run. Worldgen knobs +
    // SimYears are ignored on resume (the world is loaded).
    public bool ResumeFromSave { get; set; } = false;
    public string? ResumeSaveFolder { get; set; }
    public int ResumeAddYears { get; set; } = 500;

    /// <summary>If true, the sim run captures per-system wall time, per-window timing
    /// breakdowns, and sub-phase deltas — same data the headless test produces. Toggle is
    /// shown on the menu screen when Mode == Simulate. Off by default since the capture
    /// adds a small reflection cost per period boundary and 99% of casual runs don't need it.</summary>
    public bool CaptureSystemPerf { get; set; } = false;

    // Determinism control
    public int Seed { get; set; } = 42;
    public bool RandomSeed { get; set; } = true;

    /// <summary>Final seed to use — generates a random one when RandomSeed is set.</summary>
    public int ResolveSeed()
    {
        if (!RandomSeed) return Seed;
        var fresh = new Random().Next(1, int.MaxValue);
        Seed = fresh;   // record what we used so the UI can display it later
        return fresh;
    }
}

public enum AppMode
{
    Play,
    Simulate,
}

public enum AppState
{
    Menu,
    Settings,
    Loading,
    InGame,
    Done,
}
