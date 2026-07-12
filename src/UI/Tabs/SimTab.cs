using EconomySim.Cultivation;
using EconomySim.Sim;
using Raylib_cs;

namespace EconomySim.UI.Tabs;

/// <summary>
/// Debug / observation tab: shows the WHOLE world's scale (not just the player clan) plus
/// cumulative system timings. Useful for correlating perf hiccups with sim growth — when
/// FPS drops, this is where you find out whether it's "300k chars now" or "memory pressure"
/// or "one specific system suddenly expensive".
/// </summary>
public static class SimTab
{
    public static void Draw(Rectangle area, GameSession session)
    {
        var world = session.World;
        var sim = session.Sim;
        Widgets.Panel(area, UiTheme.Panel);

        int x = (int)area.X + 16;
        int y = (int)area.Y + 12;
        int colW = (int)((area.Width - 48) / 2);
        int rightX = x + colW + 16;

        UiFonts.Draw("Simulation State", x, y, 22, UiTheme.Accent);
        y += 32;

        // ── LEFT COLUMN: World scale ──
        int leftY = y;
        UiFonts.Draw("World scale", x, leftY, 16, UiTheme.Text);
        leftY += 22;

        int chars = world.LivingCharacterCount;
        int clansAlive = 0;
        foreach (var c in world.Clans.Values) if (!c.DissolvedDay.HasValue) clansAlive++;
        int clansTotal = world.Clans.Count;
        int settsOwned = 0;
        foreach (var s in world.Settlements.Values) if (s.OwnerClanId is not null) settsOwned++;
        int settsTotal = world.Settlements.Count;

        DrawStat(x, ref leftY, "Living characters", $"{chars:N0}");
        DrawStat(x, ref leftY, "Active clans",     $"{clansAlive} / {clansTotal}");
        DrawStat(x, ref leftY, "Settlements (owned/total)", $"{settsOwned} / {settsTotal}");
        DrawStat(x, ref leftY, "Businesses",       $"{world.Businesses.Count:N0}");
        DrawStat(x, ref leftY, "Tiles",            $"{world.Tiles.Count:N0}");
        DrawStat(x, ref leftY, "Regions",          $"{world.Regions.Count}");
        DrawStat(x, ref leftY, "Market listings",  $"{CountMarketListings(world):N0}");
        leftY += 8;

        // Cultivation breakdown — useful because Foundation+ cultivators bypass food and live
        // long, so they're a different perf class from the Mortal majority.
        UiFonts.Draw("Cultivation tiers", x, leftY, 16, UiTheme.Text);
        leftY += 22;
        var tierCounts = new Dictionary<CultivationRealm, int>();
        foreach (var c in world.LivingCharacters)
            tierCounts[c.Realm] = tierCounts.GetValueOrDefault(c.Realm) + 1;
        foreach (var realm in Enum.GetValues<CultivationRealm>())
        {
            int n = tierCounts.GetValueOrDefault(realm);
            if (n == 0) continue;
            string label = realm.ToString();
            DrawStat(x, ref leftY, label, $"{n:N0}");
        }
        leftY += 8;

        // Resource snapshot — handy when debugging "world ran out of food" or silver issues.
        UiFonts.Draw("World resources", x, leftY, 16, UiTheme.Text);
        leftY += 22;
        long totalFood = 0, totalSilver = 0, totalCloth = 0, totalHerb = 0, totalPills = 0;
        foreach (var clan in world.Clans.Values)
        {
            if (clan.DissolvedDay.HasValue) continue;
            totalFood   += clan.TotalOf(world.Core.Food);
            totalSilver += clan.TotalCash(world.Core.Silver, world.Core.Gold);
            totalCloth  += clan.TotalOf(world.Core.Cloth);
            totalHerb   += clan.TotalOf(world.Core.CommonHerb);
            totalPills  += clan.TotalOf(world.Core.MortalPill);
        }
        DrawStat(x, ref leftY, "Total food",   $"{totalFood:N0}");
        DrawStat(x, ref leftY, "Total silver", $"{totalSilver:N0}");
        DrawStat(x, ref leftY, "Total cloth",  $"{totalCloth:N0}");
        DrawStat(x, ref leftY, "Total herb",   $"{totalHerb:N0}");
        DrawStat(x, ref leftY, "Total pills",  $"{totalPills:N0}");
        leftY += 8;

        // Memory — managed heap. Big runs can creep into multi-GB; useful early warning.
        long memMB = GC.GetTotalMemory(false) / (1024 * 1024);
        DrawStat(x, ref leftY, "Managed memory", $"{memMB:N0} MB");
        DrawStat(x, ref leftY, "Date",           session.Clock.Now.ToString());

        // ── RIGHT COLUMN: Per-system cumulative wall time ──
        int rightY = y;
        UiFonts.Draw("System cumulative wall-time (ms)", rightX, rightY, 16, UiTheme.Text);
        rightY += 22;
        UiFonts.Draw("(running totals since process start)", rightX, rightY, 11, UiTheme.TextDim);
        rightY += 18;

        // Sort systems by descending time so the hot ones stay on top.
        var sysTimings = sim.SystemTimingsMs
            .Where(kv => kv.Value > 0.1)
            .OrderByDescending(kv => kv.Value)
            .ToList();
        if (sysTimings.Count == 0)
        {
            UiFonts.Draw("(no timing data yet — let the sim run for a few ticks)", rightX, rightY, 13, UiTheme.TextDim);
            rightY += 20;
        }
        else
        {
            double maxMs = sysTimings[0].Value;
            foreach (var kv in sysTimings)
            {
                // Bar chart row: label | numeric | bar
                UiFonts.Draw(kv.Key, rightX, rightY, 13, UiTheme.Text);
                string numText = kv.Value >= 1000
                    ? $"{kv.Value / 1000:F1} s"
                    : $"{kv.Value:F0} ms";
                int numW = UiFonts.Measure(numText, 13);
                UiFonts.Draw(numText, rightX + colW - numW - 4, rightY, 13, UiTheme.TextDim);
                rightY += 18;
                // Bar
                int barMax = colW - 8;
                int barW = maxMs > 0 ? (int)(barMax * kv.Value / maxMs) : 0;
                Raylib.DrawRectangle(rightX, rightY, barMax, 4, UiTheme.Border);
                Raylib.DrawRectangle(rightX, rightY, Math.Max(1, barW), 4, UiTheme.Accent);
                rightY += 12;
            }
        }
    }

    private static void DrawStat(int x, ref int y, string label, string value)
    {
        UiFonts.Draw(label, x, y, 13, UiTheme.TextDim);
        int valW = UiFonts.Measure(value, 13);
        // Right-align value within ~260px column
        UiFonts.Draw(value, x + 260 - valW, y, 13, UiTheme.Text);
        y += 18;
    }

    private static int CountMarketListings(EconomySim.World.GameWorld world)
    {
        int total = 0;
        foreach (var s in world.Settlements.Values) total += s.Market.TotalListingCount;
        return total;
    }
}
