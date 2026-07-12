using Raylib_cs;

namespace EconomySim.UI.Screens;

/// <summary>
/// Entry-point menu. User picks Play-vs-Simulate, configures worldgen knobs, and starts.
/// Returns a MenuAction telling the caller which transition to take.
/// </summary>
public static class MenuScreen
{
    public enum MenuAction { None, Start, OpenSettings }

    public static MenuAction Draw(int screenW, int screenH, AppConfig cfg)
    {
        Raylib.ClearBackground(UiTheme.Background);

        // ── Title ──
        const string Title = "ECONOMY SIM";
        int titleW = UiFonts.Measure(Title, 42);
        UiFonts.Draw(Title, (screenW - titleW) / 2, 40, 42, UiTheme.Accent);
        const string Subtitle = "xianxia clan, family, and economy simulator";
        int subW = UiFonts.Measure(Subtitle, 14);
        UiFonts.Draw(Subtitle, (screenW - subW) / 2, 92, 14, UiTheme.TextDim);

        // Panel that holds the form. Height is sized to the active mode's content so nothing gets
        // pushed under the Start/Settings buttons (the menu doesn't scroll): Simulate-fresh is the
        // tallest (worldgen rows + sim duration + perf + seed + the resume toggle), Simulate-resume
        // is shorter (worldgen hidden, replaced by the save picker), Play is shortest.
        int panelW = 560;
        int panelH = cfg.Mode != AppMode.Simulate ? 460
                   : cfg.ResumeFromSave ? 510
                   : 548;
        int panelX = (screenW - panelW) / 2;
        int panelY = 130;
        var panel = new Rectangle(panelX, panelY, panelW, panelH);
        Widgets.Panel(panel);

        int contentX = panelX + 24;
        int contentY = panelY + 18;
        int contentW = panelW - 48;
        int y = contentY;

        // ── Mode toggle ──
        UiFonts.Draw("Mode", contentX, y, 16, UiTheme.Text);
        y += 22;
        int modeBtnW = (contentW - 12) / 2;
        var playRect = new Rectangle(contentX, y, modeBtnW, 36);
        var simRect = new Rectangle(contentX + modeBtnW + 12, y, modeBtnW, 36);
        if (Widgets.Button(playRect, "Play Game", active: cfg.Mode == AppMode.Play, textSize: 16))
            cfg.Mode = AppMode.Play;
        if (Widgets.Button(simRect, "Run Simulation", active: cfg.Mode == AppMode.Simulate, textSize: 16))
            cfg.Mode = AppMode.Simulate;
        y += 50;

        // ── Resume toggle (Simulate mode only) — continue a prior run instead of generating fresh ──
        bool simResume = false;
        if (cfg.Mode == AppMode.Simulate)
        {
            UiFonts.Draw("Resume from save", contentX, y, 14, UiTheme.Text);
            var resumeToggleRect = new Rectangle(contentX + 160, y - 4, 90, 24);
            cfg.ResumeFromSave = Widgets.Toggle(resumeToggleRect, cfg.ResumeFromSave ? "On" : "Off", cfg.ResumeFromSave, textSize: 13);
            UiFonts.Draw("(continue a run; worldgen ignored)", contentX + 262, y + 2, 11, UiTheme.TextMuted);
            y += 30;
            simResume = cfg.ResumeFromSave;
        }

        if (simResume)
        {
            // ── Save picker — run folders under saves/ that have a resume.sav.json ──
            UiFonts.Draw("Pick a saved run", contentX, y, 14, UiTheme.Text);
            y += 22;
            var saves = SimRunner.ListResumableSaves();
            if (saves.Count == 0)
            {
                UiFonts.Draw("(no resumable runs found — run a sim first)", contentX, y, 12, UiTheme.TextMuted);
                y += 22;
            }
            else
            {
                int shown = System.Math.Min(saves.Count, 6);
                for (int i = 0; i < shown; i++)
                {
                    bool sel = cfg.ResumeSaveFolder == saves[i];
                    if (Widgets.Button(new Rectangle(contentX, y, contentW, 24), saves[i], active: sel, textSize: 13))
                        cfg.ResumeSaveFolder = saves[i];
                    y += 28;
                }
                if (saves.Count > shown)
                {
                    UiFonts.Draw($"(+{saves.Count - shown} more not shown)", contentX, y, 11, UiTheme.TextMuted);
                    y += 18;
                }
            }
            y += 6;
            cfg.ResumeAddYears = DrawRow(contentX, ref y, contentW, "Additional years", cfg.ResumeAddYears, 10, 50000);

            UiFonts.Draw("Capture per-system perf", contentX, y, 14, UiTheme.TextDim);
            var perfToggleR = new Rectangle(contentX + 220, y - 4, 100, 24);
            cfg.CaptureSystemPerf = Widgets.Toggle(perfToggleR, cfg.CaptureSystemPerf ? "On" : "Off", cfg.CaptureSystemPerf, textSize: 13);
            y += 32;
        }
        else
        {
            // ── World setup ──
            UiFonts.Draw("World setup", contentX, y, 16, UiTheme.Text);
            UiFonts.Draw("(click number to type; Shift +/- for 10x step)", contentX + 130, y + 3, 11, UiTheme.TextDim);
            y += 22;

            cfg.RegionCount = DrawRow(contentX, ref y, contentW, "Regions", cfg.RegionCount, 1, 30, "max — limited by world canvas slots");
            cfg.FamiliesMin = DrawRow(contentX, ref y, contentW, "Families/settlement  min", cfg.FamiliesMin, 1, cfg.FamiliesMax);
            cfg.FamiliesMax = DrawRow(contentX, ref y, contentW, "Families/settlement  max", cfg.FamiliesMax, cfg.FamiliesMin, 20);
            cfg.MembersMin = DrawRow(contentX, ref y, contentW, "Members/family  min", cfg.MembersMin, 1, cfg.MembersMax);
            cfg.MembersMax = DrawRow(contentX, ref y, contentW, "Members/family  max", cfg.MembersMax, cfg.MembersMin, 5000);
            cfg.EliteFamilies = DrawRow(contentX, ref y, contentW, "Elite families", cfg.EliteFamilies, 0, 50);
            cfg.WarmupYears = DrawRow(contentX, ref y, contentW, "Warmup years", cfg.WarmupYears, 0, 50);

            if (cfg.Mode == AppMode.Simulate)
            {
                cfg.SimYears = DrawRow(contentX, ref y, contentW, "Simulation duration (yrs)", cfg.SimYears, 10, 50000);

                // Perf capture toggle — when on, the chart report's Performance tab is populated
                // with per-system wall times, per-window phase deltas, and the period timing matrix.
                UiFonts.Draw("Capture per-system perf", contentX, y, 14, UiTheme.TextDim);
                var perfToggleRect = new Rectangle(contentX + 220, y - 4, 100, 24);
                cfg.CaptureSystemPerf = Widgets.Toggle(perfToggleRect, cfg.CaptureSystemPerf ? "On" : "Off", cfg.CaptureSystemPerf, textSize: 13);
                y += 32;
            }

            // ── Seed ──
            y += 8;
            UiFonts.Draw("Seed", contentX, y, 14, UiTheme.TextDim);
            var randomToggleRect = new Rectangle(contentX + 100, y - 4, 100, 24);
            cfg.RandomSeed = Widgets.Toggle(randomToggleRect, cfg.RandomSeed ? "Random" : "Fixed", cfg.RandomSeed, textSize: 13);
            if (!cfg.RandomSeed)
            {
                var seedStepperRect = new Rectangle(contentX + 220, y - 4, contentW - 220, 24);
                cfg.Seed = Widgets.NumberStepper(seedStepperRect, cfg.Seed, 1, 999999, step: 1, id: "Seed");
            }
            else
            {
                UiFonts.Draw($"(new seed each run; last = {cfg.Seed})", contentX + 220, y, 12, UiTheme.TextDim);
            }
            y += 36;
        }

        // ── Start + Settings buttons (side by side at the bottom of the panel) ──
        int btnH = 44;
        int startBtnW = 240;
        int settingsBtnW = 140;
        int gap = 16;
        int totalW = startBtnW + gap + settingsBtnW;
        int rowX = panelX + (panelW - totalW) / 2;
        int rowY = panelY + panelH - btnH - 18;
        var startRect = new Rectangle(rowX, rowY, startBtnW, btnH);
        var settingsRect = new Rectangle(rowX + startBtnW + gap, rowY, settingsBtnW, btnH);
        string startLabel = cfg.Mode == AppMode.Play ? "Start Game"
            : (cfg.ResumeFromSave ? "Resume Run" : "Run Simulation");
        bool startClicked = Widgets.Button(startRect, startLabel, textSize: 18);
        bool settingsClicked = Widgets.Button(settingsRect, "Settings", textSize: 15);

        if (startClicked) return MenuAction.Start;
        if (settingsClicked) return MenuAction.OpenSettings;
        return MenuAction.None;
    }

    /// <summary>One form row: label on the left, stepper on the right. Advances `y`. The
    /// label doubles as the stepper's focus id (assumed unique within this screen).</summary>
    private static int DrawRow(int x, ref int y, int w, string label, int value, int min, int max, string? hint = null)
    {
        int rowH = 26;
        UiFonts.Draw(label, x, y + 4, 14, UiTheme.TextDim);
        int stepperW = 140;
        var stepperRect = new Rectangle(x + w - stepperW, y, stepperW, rowH);
        int newValue = Widgets.NumberStepper(stepperRect, value, min, max, id: label);
        if (!string.IsNullOrEmpty(hint))
        {
            UiFonts.Draw(hint, x + w - stepperW - UiFonts.Measure(hint, 11) - 8, y + 7, 11, UiTheme.TextMuted);
        }
        y += rowH + 4;
        return newValue;
    }
}
