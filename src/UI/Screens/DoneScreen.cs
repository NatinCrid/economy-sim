using Raylib_cs;

namespace EconomySim.UI.Screens;

/// <summary>
/// Shown after a Simulate-mode run finishes. Displays the final pop snapshot + the saved
/// report path, and lets the user open the report folder or return to the menu.
/// </summary>
public static class DoneScreen
{
    public enum DoneAction { None, OpenReport, BackToMenu }

    public static DoneAction Draw(int screenW, int screenH, SimProgress p)
    {
        Raylib.ClearBackground(UiTheme.Background);

        string title = p.Failed ? "Simulation Failed" : "Simulation Complete";
        var titleColor = p.Failed ? UiTheme.Danger : UiTheme.Success;
        int titleW = UiFonts.Measure(title, 36);
        UiFonts.Draw(title, (screenW - titleW) / 2, 48, 36, titleColor);

        if (p.Failed)
        {
            string msg = p.FailMessage ?? "(no detail)";
            int mw = UiFonts.Measure(msg, 14);
            UiFonts.Draw(msg, (screenW - mw) / 2, 100, 14, UiTheme.TextDim);
        }
        else
        {
            // Headline outcome line.
            string outcome = $"{p.Chars:N0} living characters across {p.Clans:N0} clans, {p.Bizes:N0} businesses";
            int ow = UiFonts.Measure(outcome, 16);
            UiFonts.Draw(outcome, (screenW - ow) / 2, 100, 16, UiTheme.Text);

            string subline = $"{p.YearsDone:N0} years simulated";
            int sw = UiFonts.Measure(subline, 13);
            UiFonts.Draw(subline, (screenW - sw) / 2, 124, 13, UiTheme.TextDim);
        }

        // Report path panel
        int panelW = 720;
        int panelX = (screenW - panelW) / 2;
        int panelY = 180;
        if (!p.Failed && !string.IsNullOrEmpty(p.ReportHtmlPath))
        {
            var panel = new Rectangle(panelX, panelY, panelW, 120);
            Widgets.Panel(panel);
            UiFonts.Draw("Report saved to:", panelX + 16, panelY + 14, 14, UiTheme.TextDim);
            UiFonts.Draw(p.ReportHtmlPath, panelX + 16, panelY + 34, 12, UiTheme.Text);
            if (!string.IsNullOrEmpty(p.ReportJsonPath))
                UiFonts.Draw(p.ReportJsonPath, panelX + 16, panelY + 54, 12, UiTheme.TextDim);
            UiFonts.Draw("Tip: open the HTML in any browser for the full chart breakdown.",
                panelX + 16, panelY + 86, 12, UiTheme.TextMuted);
        }

        // ── Buttons ──
        int btnW = 220;
        int btnH = 44;
        int btnY = panelY + 140;
        int gap = 20;
        int totalW = (p.Failed ? 1 : 2) * btnW + (p.Failed ? 0 : gap);
        int btnX = (screenW - totalW) / 2;

        DoneAction action = DoneAction.None;
        if (!p.Failed)
        {
            var openRect = new Rectangle(btnX, btnY, btnW, btnH);
            if (Widgets.Button(openRect, "Open Report", textSize: 16)) action = DoneAction.OpenReport;
            btnX += btnW + gap;
        }
        var backRect = new Rectangle(btnX, btnY, btnW, btnH);
        if (Widgets.Button(backRect, "Back to Menu", textSize: 16)) action = DoneAction.BackToMenu;

        return action;
    }
}
