using EconomySim.Core;
using EconomySim.Sim;
using EconomySim.UI.Tabs;
using EconomySim.World;
using Raylib_cs;
using System.Numerics;

namespace EconomySim.UI;

public sealed class Shell
{
    public UiState State { get; } = new();

    private const int TopBarHeight = 36;
    private const int TabBarHeight = 32;

    // Rolling sim-rate tracker — measures how many in-game days advance per real second.
    // Useful as a perf gauge: at speed N, ideal is N × 10 days/sec (since SecondsPerDayAt1X
    // = 0.1). When the sim can't keep up with the clock, days/sec falls below that ideal.
    private double _lastSampleRealTime = -1;
    private int _lastSampleGameDay = -1;
    private double _cachedDaysPerSec = 0;

    public void Draw(int screenW, int screenH, GameSession session)
    {
        var world = session.World;
        var clock = session.Clock;
        Raylib.ClearBackground(UiTheme.Background);
        DrawTopBar(screenW, session);
        DrawTabBar(screenW);
        var content = new Rectangle(8, TopBarHeight + TabBarHeight + 4, screenW - 16, screenH - TopBarHeight - TabBarHeight - 12);
        switch (State.ActiveTab)
        {
            case TabId.Clan:   ClanTab.Draw(content, session, State); break;
            case TabId.Family: FamilyTab.Draw(content, world, clock, State); break;
            case TabId.World:  WorldTab.Draw(content, session, State); break;
            case TabId.Sim:    SimTab.Draw(content, session); break;
        }
    }

    private void DrawTopBar(int screenW, GameSession session)
    {
        var world = session.World;
        var clock = session.Clock;
        var bar = new Rectangle(0, 0, screenW, TopBarHeight);
        Raylib.DrawRectangleRec(bar, UiTheme.PanelDeep);
        Raylib.DrawLine(0, TopBarHeight, screenW, TopBarHeight, UiTheme.Border);

        var clan = world.PlayerClan;
        string leftText = $"Clan {clan.SurName}   |   {clock.Now}";
        UiFonts.Draw(leftText, 10, 9, 18, UiTheme.Text);

        int btnY = 4;
        int btnH = TopBarHeight - 8;
        int saveBtnX = screenW - 280;
        if (Widgets.Button(new Rectangle(saveBtnX, btnY, 70, btnH), "Save (F5)"))
        {
            session.QuickSave();
        }
        if (Widgets.Button(new Rectangle(saveBtnX + 76, btnY, 70, btnH), "Load (F9)"))
        {
            session.QuickLoad();
        }

        // Update sim-rate every 0.5 real seconds — sampling more often makes the number twitchy.
        double realNow = Raylib.GetTime();
        int gameDayNow = clock.Now.TotalDays;
        if (_lastSampleRealTime < 0)
        {
            _lastSampleRealTime = realNow;
            _lastSampleGameDay = gameDayNow;
        }
        else if (realNow - _lastSampleRealTime >= 0.5)
        {
            double elapsed = realNow - _lastSampleRealTime;
            int daysAdvanced = gameDayNow - _lastSampleGameDay;
            _cachedDaysPerSec = elapsed > 0 ? daysAdvanced / elapsed : 0;
            _lastSampleRealTime = realNow;
            _lastSampleGameDay = gameDayNow;
        }

        // Right-side perf readout: speed × FPS × days-per-sec.
        // Speed formatted to drop ".0" on whole values (1x not 1.0x), keep ".5" on fractional.
        string speedLabel = clock.Paused ? "PAUSED" : (clock.Speed == (int)clock.Speed ? $"{(int)clock.Speed}x" : $"{clock.Speed:F1}x");
        int fps = Raylib.GetFPS();
        // Color the days/sec readout: green if we're at least 80% of ideal (sim keeping up),
        // yellow 40-80%, red below 40% (sim choking on heavy late-game ticks).
        double idealDaysPerSec = clock.Paused ? 0 : clock.Speed * 10.0;  // 1× → 10 d/s at 0.1s/day
        double simHealth = idealDaysPerSec > 0 ? _cachedDaysPerSec / idealDaysPerSec : 1.0;
        var rateColor = clock.Paused ? UiTheme.TextMuted
                       : simHealth >= 0.8 ? UiTheme.Success
                       : simHealth >= 0.4 ? UiTheme.Warning
                       : UiTheme.Danger;
        var speedColor = clock.Paused ? UiTheme.Warning : UiTheme.Success;

        string fpsText = $"{fps} fps";
        string rateText = $"{_cachedDaysPerSec:F1} d/s";

        int padRight = 14;
        int gap = 10;
        int speedW = UiFonts.Measure(speedLabel, 18);
        int fpsW = UiFonts.Measure(fpsText, 14);
        int rateW = UiFonts.Measure(rateText, 14);
        int x2 = screenW - padRight - speedW;
        UiFonts.Draw(speedLabel, x2, 9, 18, speedColor);
        int x1 = x2 - gap - fpsW;
        UiFonts.Draw(fpsText, x1, 13, 14, UiTheme.TextMuted);
        int x0 = x1 - gap - rateW;
        UiFonts.Draw(rateText, x0, 13, 14, rateColor);

        if (!string.IsNullOrEmpty(session.LastMessage))
        {
            int mw = UiFonts.Measure(session.LastMessage, 12);
            UiFonts.Draw(session.LastMessage, screenW / 2 - mw / 2, 12, 12, UiTheme.TextMuted);
        }
    }

    private void DrawTabBar(int screenW)
    {
        int tabW = 140;
        var tabs = new (TabId id, string label)[]
        {
            (TabId.Clan, "Clan"),
            (TabId.Family, "Family"),
            (TabId.World, "World"),
            (TabId.Sim, "Sim"),
        };
        int x = 8;
        int y = TopBarHeight + 4;
        foreach (var (id, label) in tabs)
        {
            bool active = State.ActiveTab == id;
            var rect = new Rectangle(x, y, tabW, TabBarHeight - 4);
            if (Widgets.Button(rect, label, active))
            {
                State.ActiveTab = id;
            }
            x += tabW + 6;
        }
    }
}
