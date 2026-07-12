using EconomySim.Cultivation;
using Raylib_cs;

namespace EconomySim.UI.Screens;

/// <summary>
/// Drawn while the background sim is crunching years. Two-column layout below the progress
/// bar: left column shows World totals + Cultivation tiers + Talent tiers; right column
/// lists the biggest regions by population. All numbers come from SimProgress snapshots
/// (sim thread publishes them every ~5 years; UI just reads).
/// </summary>
public static class LoadingScreen
{
    public static void Draw(int screenW, int screenH, SimProgress p)
    {
        Raylib.ClearBackground(UiTheme.Background);

        const string Title = "Running Simulation";
        int titleW = UiFonts.Measure(Title, 36);
        UiFonts.Draw(Title, (screenW - titleW) / 2, 48, 36, UiTheme.Accent);

        // ── Progress bar ──
        double frac = p.TotalYears > 0 ? (double)p.YearsDone / p.TotalYears : 0;
        int barW = 760;
        int barH = 34;
        int barX = (screenW - barW) / 2;
        int barY = 130;
        string barLabel = $"Year {p.YearsDone:N0} / {p.TotalYears:N0}  ({frac * 100:F1}%)";
        Widgets.ProgressBar(new Rectangle(barX, barY, barW, barH), frac, barLabel);

        // ── Elapsed time + ETA ──
        string elapsed = FormatHms(p.Elapsed);
        string etaText;
        if (frac > 0.01)
        {
            var totalEst = TimeSpan.FromSeconds(p.Elapsed.TotalSeconds / frac);
            var remaining = totalEst - p.Elapsed;
            if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
            etaText = $"Elapsed {elapsed}    ETA est. {FormatHms(remaining)}";
        }
        else
        {
            etaText = $"Elapsed {elapsed}";
        }
        int etaW = UiFonts.Measure(etaText, 14);
        UiFonts.Draw(etaText, (screenW - etaW) / 2, barY + barH + 8, 14, UiTheme.TextDim);

        // ── Two-column body: left = totals/tiers, right = regions ──
        int bodyTop = barY + barH + 48;
        int gap = 32;
        int colW = (barW - gap) / 2;
        int leftX = barX;
        int rightX = barX + colW + gap;

        // ── LEFT: World totals + Cultivation tiers + Talent tiers ──
        int y = bodyTop;
        UiFonts.Draw("World", leftX, y, 18, UiTheme.Text);
        y += 28;
        DrawStatRow(leftX, ref y, colW, "Mortals (abstract pop)", p.Mortals.ToString("N0"));
        DrawStatRow(leftX, ref y, colW, "Living characters", p.Chars.ToString("N0"));
        DrawStatRow(leftX, ref y, colW, "Total alive", (p.Mortals + p.Chars).ToString("N0"));
        DrawStatRow(leftX, ref y, colW, "Active clans", p.Clans.ToString("N0"));
        DrawStatRow(leftX, ref y, colW, "Businesses", p.Bizes.ToString("N0"));

        y += 12;
        UiFonts.Draw("Cultivation tiers", leftX, y, 18, UiTheme.Text);
        y += 28;
        var realmCounts = p.RealmCountsSnapshot();
        if (realmCounts.Count == 0)
        {
            UiFonts.Draw("(no cultivators yet)", leftX, y, 13, UiTheme.TextDim);
            y += 20;
        }
        else
        {
            foreach (var realm in Enum.GetValues<CultivationRealm>())
            {
                int n = realmCounts.GetValueOrDefault(realm);
                if (n == 0) continue;
                DrawStatRow(leftX, ref y, colW, realm.ToString(), n.ToString("N0"));
            }
        }

        y += 12;
        UiFonts.Draw("Talent tiers", leftX, y, 18, UiTheme.Text);
        y += 28;
        var talentCounts = p.TalentCountsSnapshot();
        if (talentCounts.Count == 0)
        {
            UiFonts.Draw("(no data yet)", leftX, y, 13, UiTheme.TextDim);
            y += 20;
        }
        else
        {
            // Sort by talent enum order so order is stable across snapshots. Mortal first,
            // Divine/Saint last — descending rarity reads naturally top-to-bottom.
            foreach (var tier in Enum.GetValues<TalentTier>())
            {
                int n = talentCounts.GetValueOrDefault(tier);
                if (n == 0) continue;
                DrawStatRow(leftX, ref y, colW, tier.ToString(), n.ToString("N0"));
            }
        }

        // ── RIGHT: Region populations ──
        int ry = bodyTop;
        UiFonts.Draw("Regions (by population)", rightX, ry, 18, UiTheme.Text);
        ry += 28;
        var pops = p.RegionPopsSnapshot();
        if (pops.Count == 0)
        {
            UiFonts.Draw("(populating regions...)", rightX, ry, 13, UiTheme.TextDim);
        }
        else
        {
            // Show up to ~20 regions before clipping the column. The list is pre-sorted
            // descending by pop, so the top 20 already covers the biggest ones — anything
            // truncated is small fry. If you need to see all of them, the report HTML has it.
            int maxRows = 20;
            for (int i = 0; i < pops.Count && i < maxRows; i++)
            {
                var (name, pop) = pops[i];
                DrawStatRow(rightX, ref ry, colW, name, pop.ToString("N0"));
            }
            if (pops.Count > maxRows)
            {
                UiFonts.Draw($"...+{pops.Count - maxRows} more regions", rightX, ry, 12, UiTheme.TextMuted);
            }
        }

        // ── Hint at the bottom ──
        string hint = "Sim runs on a background thread — UI stays responsive. Don't close the window.";
        int hintW = UiFonts.Measure(hint, 12);
        UiFonts.Draw(hint, (screenW - hintW) / 2, screenH - 32, 12, UiTheme.TextMuted);
    }

    private static void DrawStatRow(int x, ref int y, int w, string label, string value)
    {
        UiFonts.Draw(label, x, y, 14, UiTheme.TextDim);
        int valW = UiFonts.Measure(value, 14);
        UiFonts.Draw(value, x + w - valW, y, 14, UiTheme.Text);
        y += 20;
    }

    /// <summary>Format a TimeSpan as "Hh MMm SSs" (e.g. "0h 02m 34s", "1h 23m 45s"). Always
    /// shows all three units so the display has a stable width — UI doesn't jump around as
    /// hours/minutes/seconds tick up.</summary>
    private static string FormatHms(TimeSpan t)
    {
        int totalSec = (int)t.TotalSeconds;
        int h = totalSec / 3600;
        int m = (totalSec % 3600) / 60;
        int s = totalSec % 60;
        return $"{h}h {m:D2}m {s:D2}s";
    }
}
