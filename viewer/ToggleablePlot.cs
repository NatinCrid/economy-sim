using ScottPlot.WinForms;
using static EconomyViewer.PlotUtil;

namespace EconomyViewer;

/// <summary>Plot with a side panel of color-coded checkboxes for show/hide of each series.
/// Mimics Chart.js click-to-toggle behavior (which ScottPlot's built-in legend doesn't have).
/// Use anywhere we'd otherwise call PlotUtil.DrawMulti on a plain FormsPlot.</summary>
public sealed class ToggleablePlot : UserControl
{
    private readonly FormsPlot _plot = NewPlot();
    private readonly FlowLayoutPanel _toggles = new()
    {
        FlowDirection = FlowDirection.TopDown,
        Dock = DockStyle.Fill,
        AutoScroll = true,
        BackColor = System.Drawing.Color.FromArgb(0x1a, 0x1a, 0x22),
        Padding = new Padding(6),
        WrapContents = false,
    };
    private readonly TableLayoutPanel _layout = new()
    {
        Dock = DockStyle.Fill,
        ColumnCount = 2,
        RowCount = 1,
    };

    public ToggleablePlot()
    {
        Dock = DockStyle.Fill;
        _layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        _layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 160f));
        _layout.Controls.Add(_plot, 0, 0);
        _layout.Controls.Add(_toggles, 1, 0);
        Controls.Add(_layout);
    }

    public void DrawMulti(string title, int[] xs, IEnumerable<(string label, double[] ys, string color)> series)
    {
        _plot.Plot.Clear();
        _toggles.Controls.Clear();

        var xsd = xs.Select(x => (double)x).ToArray();
        bool first = true;
        foreach (var (label, ys, color) in series)
        {
            if (ys.Length == 0) continue;
            var scatter = _plot.Plot.Add.Scatter(xsd, ys);
            scatter.Color = Hex(color);
            scatter.LineWidth = 1.8f;
            scatter.MarkerSize = 0;
            scatter.LegendText = label;

            if (first)
            {
                _toggles.Controls.Add(new System.Windows.Forms.Label
                {
                    Text = "Series:",
                    ForeColor = System.Drawing.Color.FromArgb(0x9b, 0xbb, 0xdd),
                    Font = new Font("Segoe UI", 9, FontStyle.Bold),
                    AutoSize = true,
                    Margin = new Padding(0, 0, 0, 4),
                });
                first = false;
            }

            var cb = new CheckBox
            {
                Text = label,
                Checked = true,
                ForeColor = HexToWinFormsColor(color),
                BackColor = System.Drawing.Color.Transparent,
                AutoSize = true,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9),
                Margin = new Padding(0, 2, 0, 2),
            };
            var seriesRef = scatter;
            cb.CheckedChanged += (_, _) =>
            {
                seriesRef.IsVisible = cb.Checked;
                _plot.Refresh();
            };
            _toggles.Controls.Add(cb);
        }

        _plot.Plot.Title(title);
        _plot.Plot.XLabel("Year");
        _plot.Plot.HideLegend();   // We have our own checkbox panel
        _plot.Refresh();
    }

    /// <summary>Same as DrawMulti but for single-source data (no series). Renders a plain
    /// line chart with no toggle panel — checkbox column collapses to 0px.</summary>
    public void DrawSingle(string title, int[] xs, double[] ys, string color)
    {
        _plot.Plot.Clear();
        _toggles.Controls.Clear();
        var line = _plot.Plot.Add.Scatter(xs.Select(x => (double)x).ToArray(), ys);
        line.Color = Hex(color);
        line.LineWidth = 2.0f;
        line.MarkerSize = 0;
        _plot.Plot.Title(title);
        _plot.Plot.XLabel("Year");
        _plot.Refresh();
    }

    private static System.Drawing.Color HexToWinFormsColor(string s)
    {
        s = s.TrimStart('#');
        if (s.Length == 3) s = $"{s[0]}{s[0]}{s[1]}{s[1]}{s[2]}{s[2]}";
        int r = Convert.ToInt32(s.Substring(0, 2), 16);
        int g = Convert.ToInt32(s.Substring(2, 2), 16);
        int b = Convert.ToInt32(s.Substring(4, 2), 16);
        return System.Drawing.Color.FromArgb(r, g, b);
    }
}
