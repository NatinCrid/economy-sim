using ScottPlot;
using ScottPlot.WinForms;
using Color = ScottPlot.Color;

namespace EconomyViewer;

/// <summary>Shared chart styling + drawing helpers. All pages reuse these so charts have a
/// consistent look (dark theme, 6-char hex colors, axis styling).</summary>
internal static class PlotUtil
{
    public static FormsPlot NewPlot()
    {
        var p = new FormsPlot { Dock = DockStyle.Fill };
        p.Plot.FigureBackground.Color = Hex("#1a1a22");
        p.Plot.DataBackground.Color = Hex("#22222b");
        p.Plot.Axes.Color(Hex("#9bbbdd"));
        p.Plot.Grid.MajorLineColor = Hex("#333344");
        return p;
    }

    /// <summary>Expand a 3- or 6-character hex (with optional leading #) into a ScottPlot Color.
    /// ScottPlot.Color.FromHex only accepts 6-char; CSS-style 3-char shorthand needs expansion.</summary>
    public static Color Hex(string s)
    {
        s = s.TrimStart('#');
        if (s.Length == 3) s = $"{s[0]}{s[0]}{s[1]}{s[1]}{s[2]}{s[2]}";
        return Color.FromHex(s);
    }

    public static void DrawLine(FormsPlot p, string title, int[] xs, int[] ys, string colorHex)
    {
        p.Plot.Clear();
        var line = p.Plot.Add.Scatter(xs.Select(x => (double)x).ToArray(), ys.Select(y => (double)y).ToArray());
        line.Color = Hex(colorHex);
        line.LineWidth = 2.0f;
        line.MarkerSize = 0;
        p.Plot.Title(title);
        p.Plot.XLabel("Year");
        p.Refresh();
    }

    public static void DrawLineL(FormsPlot p, string title, int[] xs, long[] ys, string colorHex)
    {
        p.Plot.Clear();
        var line = p.Plot.Add.Scatter(xs.Select(x => (double)x).ToArray(), ys.Select(y => (double)y).ToArray());
        line.Color = Hex(colorHex);
        line.LineWidth = 2.0f;
        line.MarkerSize = 0;
        p.Plot.Title(title);
        p.Plot.XLabel("Year");
        p.Refresh();
    }

    public static void DrawLineD(FormsPlot p, string title, int[] xs, double[] ys, string colorHex)
    {
        p.Plot.Clear();
        var line = p.Plot.Add.Scatter(xs.Select(x => (double)x).ToArray(), ys);
        line.Color = Hex(colorHex);
        line.LineWidth = 2.0f;
        line.MarkerSize = 0;
        p.Plot.Title(title);
        p.Plot.XLabel("Year");
        p.Refresh();
    }

    public static void DrawMulti(FormsPlot p, string title, int[] xs, IEnumerable<(string label, double[] ys, string color)> series)
    {
        p.Plot.Clear();
        var xsd = xs.Select(x => (double)x).ToArray();
        foreach (var (label, ys, color) in series)
        {
            if (ys.Length == 0) continue;
            var line = p.Plot.Add.Scatter(xsd, ys);
            line.Color = Hex(color);
            line.LineWidth = 1.8f;
            line.MarkerSize = 0;
            line.LegendText = label;
        }
        p.Plot.Title(title);
        p.Plot.XLabel("Year");
        p.Plot.ShowLegend();
        p.Refresh();
    }
}
