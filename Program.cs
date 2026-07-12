using EconomySim.Core;
using EconomySim.Persistence;
using EconomySim.Sim;
using EconomySim.UI;
using EconomySim.UI.Screens;
using Raylib_cs;
using System.Numerics;

// Note: tried ThreadPool.SetMinThreads(ProcessorCount) — regressed by ~10% even on a clean
// machine. .NET's default ramp-on-demand ThreadPool behavior is correctly tuned for our
// Parallel.ForEach workload; oversubscribing with warm workers added context-switching cost
// without unlocking more parallelism. Default behavior kept.

// Headless modes (no window)
if (args.Length > 0 && args[0] == "--econ-test")
{
    int years = args.Length > 1 && int.TryParse(args[1], out var y) ? y : 20;
    int seed = args.Length > 2 && int.TryParse(args[2], out var s) ? s : 42;
    EconomySim.Test.EconomyTest.Run(seed: seed, simulateYears: years);
    return;
}

// Save round-trip verification (Phase-1 data refactor): run → save → reload → RebuildIndices →
// assert derived state + T2 totals match, and the save excludes derived fields.
//   --save-roundtrip [years] [seed]
if (args.Length > 0 && args[0] == "--save-roundtrip")
{
    int years = args.Length > 1 && int.TryParse(args[1], out var ry) ? ry : 150;
    int rseed = args.Length > 2 && int.TryParse(args[2], out var rs) ? rs : 42;
    EconomySim.Test.SaveRoundtripTest.Run(seed: rseed, simulateYears: years);
    return;
}

// Resume mode — load a prior run's resume.sav.json and continue it for more years (append archives).
//   --econ-resume <fromYears> <addYears> [seed]   e.g. `--econ-resume 60 40 42` → 60y run + 40y = 100y
if (args.Length > 0 && args[0] == "--econ-resume")
{
    int fromYears = args.Length > 1 && int.TryParse(args[1], out var fy) ? fy : 0;
    int addYears = args.Length > 2 && int.TryParse(args[2], out var ay) ? ay : 0;
    int rseed = args.Length > 3 && int.TryParse(args[3], out var rs) ? rs : 42;
    EconomySim.Test.EconomyResume.Run(fromYears, addYears, rseed);
    return;
}

// Benchmark mode — same sim, run N times, report median + variance.
//   --econ-bench <runs> [years] [seed]   e.g. `--econ-bench 5 500`
if (args.Length > 0 && args[0] == "--econ-bench")
{
    int runs = args.Length > 1 && int.TryParse(args[1], out var r) ? r : 5;
    int years = args.Length > 2 && int.TryParse(args[2], out var by) ? by : 500;
    int bseed = args.Length > 3 && int.TryParse(args[3], out var bs) ? bs : 42;
    EconomySim.Test.EconomyBench.Run(seed: bseed, runs: runs, years: years);
    return;
}

// Open a small window first so Raylib can detect which monitor we're on, then call
// AutoConfigureForMonitor to size up to whatever fits. Avoids the "window opens bigger
// than monitor" problem on small displays.
Raylib.SetConfigFlags(ConfigFlags.ResizableWindow | ConfigFlags.VSyncHint);
Raylib.InitWindow(UiSettings.WindowedSize.W, UiSettings.WindowedSize.H, "Economy Sim - Xianxia Clan");
UiSettings.AutoConfigureForMonitor();
Raylib.SetWindowSize(UiSettings.WindowedSize.W, UiSettings.WindowedSize.H);
Raylib.SetTargetFPS(60);

UiFonts.Load();

// Render texture sized at (Internal × Supersample). All draws multiply by UiScale × Supersample,
// so at UiScale=1 the UI fills the RT at supersampled resolution (sharper text), and at
// UiScale > 1 the UI extends past the RT edges (some content clips). The RT then stretches
// to the window with letterboxing.
var rt = Raylib.LoadRenderTexture(
    (int)(UiSettings.InternalW * UiSettings.Supersample),
    (int)(UiSettings.InternalH * UiSettings.Supersample));
Raylib.SetTextureFilter(rt.Texture, TextureFilter.Bilinear);

// ── State machine ──
var state = AppState.Menu;
var config = new AppConfig();
GameSession? session = null;
Shell? shell = null;
SimProgress? simProgress = null;
SaveManager? saves = null;

while (!Raylib.WindowShouldClose())
{
    // F11 always toggles fullscreen — most users expect this hotkey.
    if (Raylib.IsKeyPressed(KeyboardKey.F11))
    {
        UiSettings.Fullscreen = !UiSettings.Fullscreen;
        Raylib.ToggleFullscreen();
    }


    // Compute window-to-internal mouse mapping. SetMouseOffset/SetMouseScale apply
    // automatically to all subsequent Raylib.GetMousePosition() calls, so widgets
    // continue to compare against the internal (1280×720) coord space.
    int winW = Raylib.GetScreenWidth();
    int winH = Raylib.GetScreenHeight();
    float sx = (float)winW / UiSettings.InternalW;
    float sy = (float)winH / UiSettings.InternalH;
    float scale = MathF.Min(sx, sy);                   // uniform scaling — preserves 16:9
    int destW = (int)(UiSettings.InternalW * scale);
    int destH = (int)(UiSettings.InternalH * scale);
    int destX = (winW - destW) / 2;
    int destY = (winH - destH) / 2;
    Raylib.SetMouseOffset(-destX, -destY);
    Raylib.SetMouseScale(1f / scale, 1f / scale);

    // Render UI to the internal-resolution RT.
    Raylib.BeginTextureMode(rt);
    switch (state)
    {
        case AppState.Menu:
        {
            var act = MenuScreen.Draw(UiSettings.InternalW, UiSettings.InternalH, config);
            if (act == MenuScreen.MenuAction.OpenSettings) state = AppState.Settings;
            else if (act == MenuScreen.MenuAction.Start)
            {
                if (config.Mode == AppMode.Play)
                {
                    saves ??= new SaveManager(new JsonSaveSerializer());
                    session = new GameSession(saves);
                    session.NewGameWithConfig(config);
                    shell = new Shell();
                    var capturedShell = shell;
                    session.OnWorldReplaced += () =>
                    {
                        capturedShell.State.SelectedCharacterId = null;
                        capturedShell.State.SelectedSettlementId = null;
                        capturedShell.State.SelectedRegionId = null;
                        capturedShell.State.SelectedTileId = null;
                        capturedShell.State.SelectedItemDefId = null;
                        capturedShell.State.WorldView = WorldViewMode.Overview;
                        capturedShell.State.WorldSidebar = WorldSidebarMode.TileInfo;
                    };
                    state = AppState.InGame;
                }
                else
                {
                    simProgress = new SimProgress();
                    _ = SimRunner.Start(config, simProgress);   // fire-and-forget
                    state = AppState.Loading;
                }
            }
            break;
        }

        case AppState.Settings:
        {
            if (SettingsScreen.Draw(UiSettings.InternalW, UiSettings.InternalH))
                state = AppState.Menu;
            break;
        }

        case AppState.Loading:
        {
            LoadingScreen.Draw(UiSettings.InternalW, UiSettings.InternalH, simProgress!);
            if (simProgress!.Finished) state = AppState.Done;
            break;
        }

        case AppState.Done:
        {
            var action = DoneScreen.Draw(UiSettings.InternalW, UiSettings.InternalH, simProgress!);
            if (action == DoneScreen.DoneAction.OpenReport && !string.IsNullOrEmpty(simProgress!.ReportHtmlPath))
            {
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo(simProgress.ReportHtmlPath!)
                    { UseShellExecute = true };
                    System.Diagnostics.Process.Start(psi);
                }
                catch { /* best effort */ }
            }
            else if (action == DoneScreen.DoneAction.BackToMenu)
            {
                simProgress = null;
                state = AppState.Menu;
            }
            break;
        }

        case AppState.InGame:
        {
            HandleInput(session!);
            session!.Sim.Step(Raylib.GetFrameTime());
            while (session.World.EventLog.Count > 0)
                session.SetMessage(session.World.EventLog.Dequeue());
            shell!.Draw(UiSettings.InternalW, UiSettings.InternalH, session);
            break;
        }
    }
    Raylib.EndTextureMode();

    // Blit the RT to the window, letterboxed and scaled to fit. Negative source-height flips
    // the texture vertically — render textures are y-flipped vs the rest of Raylib's API.
    // Source rect must cover the FULL RT (which is sized internal × UiScale, not just internal).
    Raylib.BeginDrawing();
    Raylib.ClearBackground(Color.Black);
    Raylib.DrawTexturePro(
        rt.Texture,
        new Rectangle(0, 0, rt.Texture.Width, -rt.Texture.Height),
        new Rectangle(destX, destY, destW, destH),
        Vector2.Zero, 0, Color.White);
    Raylib.EndDrawing();
}

Raylib.UnloadRenderTexture(rt);
UiFonts.Unload();
Raylib.CloseWindow();
return;

static void HandleInput(GameSession session)
{
    if (Raylib.IsKeyPressed(KeyboardKey.Space)) session.Clock.Paused = !session.Clock.Paused;
    if (Raylib.IsKeyPressed(KeyboardKey.One))   session.Clock.Speed = 1f;
    if (Raylib.IsKeyPressed(KeyboardKey.Two))   session.Clock.Speed = 2f;
    if (Raylib.IsKeyPressed(KeyboardKey.Three)) session.Clock.Speed = 4f;
    if (Raylib.IsKeyPressed(KeyboardKey.Four))  session.Clock.Speed = 8f;
    if (Raylib.IsKeyPressed(KeyboardKey.Five))  session.Clock.Speed = 16f;
    if (Raylib.IsKeyPressed(KeyboardKey.Six))   session.Clock.Speed = 32f;
    if (Raylib.IsKeyPressed(KeyboardKey.Seven)) session.Clock.Speed = 64f;
    if (Raylib.IsKeyPressed(KeyboardKey.Eight)) session.Clock.Speed = 128f;
}
