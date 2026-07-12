using Raylib_cs;

namespace EconomySim.UI.Screens;

/// <summary>
/// Display settings: fullscreen, windowed resolution, and UI zoom level. UI zoom is the
/// important one for readability — multiplies text + widget sizes proportionally.
/// </summary>
public static class SettingsScreen
{
    public static bool Draw(int screenW, int screenH)
    {
        Raylib.ClearBackground(UiTheme.Background);

        const string Title = "SETTINGS";
        int titleW = UiFonts.Measure(Title, 36);
        UiFonts.Draw(Title, (screenW - titleW) / 2, 60, 36, UiTheme.Accent);

        int panelW = 560;
        int panelH = 440;
        int panelX = (screenW - panelW) / 2;
        int panelY = 140;
        var panel = new Rectangle(panelX, panelY, panelW, panelH);
        Widgets.Panel(panel);

        int contentX = panelX + 24;
        int contentY = panelY + 24;
        int contentW = panelW - 48;
        int y = contentY;

        // ── UI Scale (the important one — bigger = bigger text + widgets) ──
        UiFonts.Draw("UI Scale", contentX, y, 14, UiTheme.TextDim);
        y += 20;
        int sBtnW = (contentW - (UiSettings.UiScalePresets.Length - 1) * 8) / UiSettings.UiScalePresets.Length;
        int sBtnH = 34;
        for (int i = 0; i < UiSettings.UiScalePresets.Length; i++)
        {
            float val = UiSettings.UiScalePresets[i];
            string label = $"{val:0.##}x";
            var rect = new Rectangle(contentX + i * (sBtnW + 8), y, sBtnW, sBtnH);
            bool active = Math.Abs(UiSettings.UiScale - val) < 0.01f;
            if (Widgets.Button(rect, label, active: active, textSize: 14))
            {
                UiSettings.UiScale = val;
            }
        }
        y += sBtnH + 20;

        // ── Fullscreen toggle ──
        UiFonts.Draw("Fullscreen", contentX, y + 6, 14, UiTheme.TextDim);
        var fsToggle = new Rectangle(contentX + contentW - 120, y, 120, 30);
        bool newFs = Widgets.Toggle(fsToggle, UiSettings.Fullscreen ? "On" : "Off", UiSettings.Fullscreen, textSize: 14);
        if (newFs != UiSettings.Fullscreen)
        {
            UiSettings.Fullscreen = newFs;
            Raylib.ToggleFullscreen();
        }
        y += 44;

        // ── Window size presets (only meaningful when not fullscreen) ──
        UiFonts.Draw("Window size", contentX, y, 14, UiTheme.TextDim);
        if (UiSettings.Fullscreen)
        {
            UiFonts.Draw("(disabled in fullscreen)", contentX + 110, y + 1, 11, UiTheme.TextMuted);
        }
        y += 20;

        int btnW = (contentW - 24) / 4;
        int btnH = 34;
        for (int i = 0; i < UiSettings.WindowSizePresets.Length; i++)
        {
            var (w, h) = UiSettings.WindowSizePresets[i];
            string label = $"{w}x{h}";
            var rect = new Rectangle(contentX + i * (btnW + 8), y, btnW, btnH);
            bool active = UiSettings.WindowedSize.W == w && UiSettings.WindowedSize.H == h;
            if (!UiSettings.Fullscreen)
            {
                if (Widgets.Button(rect, label, active: active, textSize: 14))
                {
                    UiSettings.WindowedSize = (w, h);
                    Raylib.SetWindowSize(w, h);
                }
            }
            else
            {
                // Disabled-looking preset chip via Panel (handles its own scaling).
                Widgets.Panel(rect);
                int lw = UiFonts.Measure(label, 14);
                UiFonts.Draw(label, (int)(rect.X + (rect.Width - lw) / 2), (int)(rect.Y + (rect.Height - 14) / 2), 14, UiTheme.TextMuted);
            }
        }
        y += btnH + 16;

        // Hints
        UiFonts.Draw("Tip: F11 toggles fullscreen anytime.", contentX, y, 12, UiTheme.TextMuted);
        y += 22;
        UiFonts.Draw("UI Scale applies immediately. Above 2x, some panels may clip past the screen edge.",
            contentX, y, 12, UiTheme.TextMuted);

        // ── Back button ──
        int backW = 160;
        int backH = 40;
        var backRect = new Rectangle(panelX + (panelW - backW) / 2, panelY + panelH - backH - 18, backW, backH);
        return Widgets.Button(backRect, "Back", textSize: 16);
    }
}
