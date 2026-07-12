using ScottPlot.WinForms;
using static EconomyViewer.PlotUtil;

namespace EconomyViewer.Pages;

/// <summary>World-level snapshot — population, deaths/births, total resources, market activity,
/// settlement events. All multi-series charts have click-to-toggle legends.</summary>
public sealed class GlobalPage : UserControl
{
    private readonly FormsPlot _popPlot = NewPlot();
    private readonly ToggleablePlot _vitalPlot = new();
    private readonly ToggleablePlot _resourcesPlot = new();
    private readonly ToggleablePlot _marketPlot = new();
    private readonly FormsPlot _cultivatorsPlot = NewPlot();
    private readonly ToggleablePlot _settEventsPlot = new();

    public GlobalPage()
    {
        Dock = DockStyle.Fill;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 2 };
        for (int i = 0; i < 3; i++) layout.RowStyles.Add(new RowStyle(SizeType.Percent, 33.33f));
        for (int i = 0; i < 2; i++) layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        layout.Controls.Add(_popPlot,         0, 0);
        layout.Controls.Add(_vitalPlot,       1, 0);
        layout.Controls.Add(_resourcesPlot,   0, 1);
        layout.Controls.Add(_marketPlot,      1, 1);
        layout.Controls.Add(_cultivatorsPlot, 0, 2);
        layout.Controls.Add(_settEventsPlot,  1, 2);
        Controls.Add(layout);
    }

    public void Render(Report report)
    {
        var g = report.Global;
        if (g.Years.Length == 0) return;

        DrawLine(_popPlot, "World population", g.Years, g.Population, "#7bd");

        _vitalPlot.DrawMulti("Vital events / year", g.Years, new[] {
            ("Births",        g.NewBirths.Select(v => (double)v).ToArray(),        "#7d8"),
            ("Hunger deaths", g.NewDeathsHunger.Select(v => (double)v).ToArray(),  "#e87"),
            ("Disease",       g.NewDeathsDisease.Select(v => (double)v).ToArray(), "#c8d"),
            ("Old age",       g.NewDeathsOldAge.Select(v => (double)v).ToArray(),  "#aaa"),
        });

        _resourcesPlot.DrawMulti("Total resources held", g.Years, new[] {
            ("Food",   g.TotalFood.Select(v => (double)v).ToArray(),   "#cd6"),
            ("Cloth",  g.TotalCloth.Select(v => (double)v).ToArray(),  "#88f"),
            ("Silver", g.TotalSilver.Select(v => (double)v).ToArray(), "#dca"),
        });

        // Annual UNITS traded — the meaningful market-activity metric. Replaces the previous
        // "listings" chart which under-counted fast-turnover goods (cultivators eating herbs
        // immediately, etc.). True market flow is volume CHANGING HANDS per year.
        _marketPlot.DrawMulti("Units traded per year (real market activity)", g.Years, new[] {
            ("Food",        g.AnnualFoodTraded.Select(v => (double)v).ToArray(),       "#cd6"),
            ("Cloth",       g.AnnualClothTraded.Select(v => (double)v).ToArray(),      "#88f"),
            ("Pills",       g.AnnualPillTraded.Select(v => (double)v).ToArray(),       "#fa6"),
            ("Common herb", g.AnnualCommonHerbTraded.Select(v => (double)v).ToArray(), "#bf8"),
            ("Spirit herb", g.AnnualSpiritHerbTraded.Select(v => (double)v).ToArray(), "#9fd"),
        });

        DrawLine(_cultivatorsPlot, "Total living cultivators", g.Years, g.TotalCultivators, "#9fd");

        _settEventsPlot.DrawMulti("Settlement ownership events per year", g.Years, new[] {
            ("First-claims", g.AnnualFirstClaims.Select(v => (double)v).ToArray(), "#7d8"),
            ("Resales",      g.AnnualResales.Select(v => (double)v).ToArray(),     "#7bd"),
            ("Conquests",    g.AnnualConquests.Select(v => (double)v).ToArray(),   "#e54"),
        });
    }
}
