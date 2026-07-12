using ScottPlot.WinForms;
using static EconomyViewer.PlotUtil;
using Color = ScottPlot.Color;

namespace EconomyViewer.Pages;

/// <summary>Performance breakdown — system wall-clock + sub-phase timings as horizontal bars,
/// plus per-window ms/year so you can see if costs grow with sim age.</summary>
public sealed class PerformancePage : UserControl
{
    private readonly FormsPlot _systemPlot = NewPlot();
    private readonly FormsPlot _subPhasePlot = NewPlot();
    private readonly FormsPlot _windowPlot = NewPlot();

    public PerformancePage()
    {
        Dock = DockStyle.Fill;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1 };
        for (int i = 0; i < 3; i++) layout.RowStyles.Add(new RowStyle(SizeType.Percent, 33.33f));
        layout.Controls.Add(_systemPlot, 0, 0);
        layout.Controls.Add(_subPhasePlot, 0, 1);
        layout.Controls.Add(_windowPlot, 0, 2);
        Controls.Add(layout);
    }

    public void Render(Report report)
    {
        var p = report.Perf;

        // System timings — horizontal bar chart
        _systemPlot.Plot.Clear();
        var sysSorted = p.SystemTimings.OrderByDescending(kv => kv.Value).ToList();
        if (sysSorted.Count > 0)
        {
            // Classify each row so the bars are honest about wall vs CPU (matches the HTML report):
            //   green  = a parallel group's wall (what you actually wait for)
            //   amber  = a system that runs INSIDE a group (overlapping CPU — not additive to wall)
            //   blue   = a sequential system (its CPU is its wall)
            var groupInner = new HashSet<string>();
            foreach (var kv in sysSorted)
                if (kv.Key.StartsWith(GroupPrefix))
                    foreach (var n in kv.Key.Substring(GroupPrefix.Length).Split(" + "))
                        groupInner.Add(n.Trim());
            Color ColorFor(string name)
                => name.StartsWith(GroupPrefix) ? Hex("#6c6")
                 : groupInner.Contains(name) ? Hex("#e94")
                 : Hex("#7bd");

            var bars = sysSorted.Select((kv, i) => new ScottPlot.Bar
            {
                Position = i,
                Value = kv.Value / 1000.0,    // ms → seconds
                FillColor = ColorFor(kv.Key),
            }).ToList();
            _systemPlot.Plot.Add.Bars(bars);
            _systemPlot.Plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual(
                sysSorted.Select((kv, i) => (double)i).ToArray(),
                sysSorted.Select(kv => kv.Key).ToArray());
            _systemPlot.Plot.Axes.Bottom.TickLabelStyle.Rotation = -30;
            _systemPlot.Plot.Title("System time (s) — green=group wall, amber=grouped CPU, blue=sequential wall");
        }
        _systemPlot.Refresh();

        // Sub-phase timings — top 15 only (else too crowded)
        _subPhasePlot.Plot.Clear();
        var subSorted = p.SubPhaseTimings.OrderByDescending(kv => kv.Value).Take(15).ToList();
        if (subSorted.Count > 0)
        {
            var bars = subSorted.Select((kv, i) => new ScottPlot.Bar
            {
                Position = i,
                Value = kv.Value / 1000.0,
                FillColor = Hex("#fa6"),
            }).ToList();
            _subPhasePlot.Plot.Add.Bars(bars);
            _subPhasePlot.Plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual(
                subSorted.Select((kv, i) => (double)i).ToArray(),
                subSorted.Select(kv => ShortName(kv.Key)).ToArray());
            _subPhasePlot.Plot.Axes.Bottom.TickLabelStyle.Rotation = -30;
            _subPhasePlot.Plot.Title("Sub-phase timings (top 15, seconds)");
        }
        _subPhasePlot.Refresh();

        // Per-window ms/year — line chart showing scaling with sim age
        _windowPlot.Plot.Clear();
        if (p.PeriodTimings.Count > 0)
        {
            var xs = p.PeriodTimings.Select(t => (double)t.Start).ToArray();
            var ys = p.PeriodTimings.Select(t =>
            {
                int span = t.End - t.Start;
                return span > 0 ? (t.Seconds * 1000.0) / span : 0;
            }).ToArray();
            var line = _windowPlot.Plot.Add.Scatter(xs, ys);
            line.Color = Hex("#bf8");
            line.LineWidth = 2.0f;
            line.MarkerSize = 4;
            _windowPlot.Plot.Title("ms/year per simulation window (does cost scale with sim age?)");
            _windowPlot.Plot.XLabel("Window start year");
        }
        _windowPlot.Refresh();
    }

    /// <summary>Marker prefix Simulation uses for a parallel group's wall-time row.</summary>
    private const string GroupPrefix = "[parallel group] ";

    /// <summary>Trim "category/" prefix from sub-phase names for chart readability.</summary>
    private static string ShortName(string fullName)
    {
        int slash = fullName.IndexOf('/');
        return slash >= 0 ? fullName.Substring(slash + 1).Trim() : fullName;
    }
}
