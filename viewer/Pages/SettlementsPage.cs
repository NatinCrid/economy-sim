using ScottPlot.WinForms;
using static EconomyViewer.PlotUtil;
using Orientation = System.Windows.Forms.Orientation;

namespace EconomyViewer.Pages;

/// <summary>Per-settlement view — left pane lists settlements, right pane shows ownership
/// history + market activity for the selected one.</summary>
public sealed class SettlementsPage : UserControl
{
    private Report? _report;

    private readonly ToolStrip _filterBar = new();
    private readonly ToolStripComboBox _sortBox = new() { Size = new Size(180, 24) };

    private readonly SplitContainer _split = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Vertical,
        SplitterDistance = 280,
        FixedPanel = FixedPanel.Panel1,
    };
    private readonly ListBox _settList = new()
    {
        Dock = DockStyle.Fill,
        IntegralHeight = false,
        Font = new Font("Segoe UI", 9),
        HorizontalScrollbar = true,
    };
    private readonly System.Windows.Forms.Label _summary = new()
    {
        Dock = DockStyle.Top,
        Height = 50,
        Padding = new Padding(8),
        Font = new Font("Segoe UI", 9),
    };
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };

    private readonly ToggleablePlot _staffingPlot = new();
    private readonly ToggleablePlot _tenantsPlot = new();
    private readonly ToggleablePlot _foragePlot = new();
    private readonly FormsPlot _cashflowPlot = NewPlot();
    private readonly ToggleablePlot _marketQtyPlot = new();
    private readonly ToggleablePlot _marketPricePlot = new();
    private readonly TextBox _ownershipLog = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        Font = new Font("Consolas", 9),
        WordWrap = false,
    };

    public SettlementsPage()
    {
        Dock = DockStyle.Fill;
        _sortBox.Items.AddRange(new object[] { "Cash flow (peak)", "Name (A-Z)", "Kind (City→Village)", "Tenants (final)" });
        _sortBox.SelectedIndex = 0;
        _filterBar.Items.AddRange(new ToolStripItem[] { new ToolStripLabel("Sort:"), _sortBox });

        BuildTabs();
        Controls.Add(_split);
        Controls.Add(_filterBar);
        _split.Panel1.Controls.Add(_settList);
        _split.Panel2.Controls.Add(_tabs);
        _split.Panel2.Controls.Add(_summary);
        _settList.SelectedIndexChanged += (_, _) => RenderSelected();
        _sortBox.SelectedIndexChanged += (_, _) => PopulateList();
    }

    private void BuildTabs()
    {
        var t1 = new TabPage("Staffing / Tenants / Forage");
        var l1 = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1 };
        for (int i = 0; i < 3; i++) l1.RowStyles.Add(new RowStyle(SizeType.Percent, 33.33f));
        l1.Controls.Add(_staffingPlot, 0, 0);
        l1.Controls.Add(_tenantsPlot, 0, 1);
        l1.Controls.Add(_foragePlot, 0, 2);
        t1.Controls.Add(l1);
        _tabs.TabPages.Add(t1);

        var t2 = new TabPage("Market");
        var l2 = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1 };
        for (int i = 0; i < 3; i++) l2.RowStyles.Add(new RowStyle(SizeType.Percent, 33.33f));
        l2.Controls.Add(_cashflowPlot, 0, 0);
        l2.Controls.Add(_marketQtyPlot, 0, 1);
        l2.Controls.Add(_marketPricePlot, 0, 2);
        t2.Controls.Add(l2);
        _tabs.TabPages.Add(t2);

        var t3 = new TabPage("Ownership history");
        t3.Controls.Add(_ownershipLog);
        _tabs.TabPages.Add(t3);
    }

    public void Render(Report report)
    {
        _report = report;
        PopulateList();
    }

    private static readonly Dictionary<string, int> KindOrder = new()
    {
        ["City"] = 0, ["Town"] = 1, ["Village"] = 2,
    };

    private void PopulateList()
    {
        if (_report is null) return;
        var entries = _report.Settlements.Select(kv => (Id: kv.Key, Data: kv.Value));
        entries = _sortBox.SelectedIndex switch
        {
            1 => entries.OrderBy(e => e.Data.Name),
            2 => entries.OrderBy(e => KindOrder.GetValueOrDefault(e.Data.Kind, 99)).ThenBy(e => e.Data.Name),
            3 => entries.OrderByDescending(e => e.Data.TenantBiz.Length > 0 ? e.Data.TenantBiz[^1] : 0),
            _ => entries.OrderByDescending(e => e.Data.CumMarketSilverFlow.Length > 0 ? e.Data.CumMarketSilverFlow[^1] : 0L),
        };

        _settList.BeginUpdate();
        _settList.Items.Clear();
        foreach (var e in entries)
        {
            long cf = e.Data.CumMarketSilverFlow.Length > 0 ? e.Data.CumMarketSilverFlow[^1] : 0L;
            _settList.Items.Add(new SettListItem(e.Id, $"{e.Data.Name} ({e.Data.Kind}) — {cf:N0}s flow"));
        }
        _settList.EndUpdate();
        if (_settList.Items.Count > 0) _settList.SelectedIndex = 0;
    }

    private void RenderSelected()
    {
        if (_report is null || _settList.SelectedItem is not SettListItem item) return;
        if (!_report.Settlements.TryGetValue(item.Id, out var s)) return;
        if (s.Years.Length == 0) return;
        int last = s.Years.Length - 1;

        string allies = s.CurrentAllyNames.Count == 0 ? "none" : string.Join(", ", s.CurrentAllyNames);
        _summary.Text =
            $"{s.Name} ({s.Kind}) — owner: {(last < s.OwnerName.Count ? s.OwnerName[last] : "?")}, " +
            $"governor: {(s.Governor[last] != 0 ? "yes" : "no")}, " +
            $"workers: {s.Workers[last]}, tenants: {s.TenantBiz[last]}, " +
            $"silver mine: {(s.SilverMine[last] != 0 ? "yes" : "no")}, allies: {allies}";

        _staffingPlot.DrawMulti("Staffing — governor + workers", s.Years, new[] {
            ("Governor present", s.Governor.Select(v => (double)v).ToArray(), "#7d8"),
            ("Workers",          s.Workers.Select(v => (double)v).ToArray(),  "#fa6"),
        });
        _tenantsPlot.DrawMulti("Tenants + silver mine flag", s.Years, new[] {
            ("Tenant biz",  s.TenantBiz.Select(v => (double)v).ToArray(),  "#9bd"),
            ("Silver mine", s.SilverMine.Select(v => (double)v).ToArray(), "#dca"),
        });
        _foragePlot.DrawMulti("Forage pool fullness", s.Years, new[] {
            ("Forage pool",     s.ForagePool.Select(v => (double)v).ToArray(),     "#bf8"),
            ("Forage capacity", s.ForageCapacity.Select(v => (double)v).ToArray(), "#666"),
        });
        DrawLineL(_cashflowPlot, "Cumulative market silver flow", s.Years, s.CumMarketSilverFlow, "#9fd");
        _marketQtyPlot.DrawMulti("Market listings by item", s.Years, new[] {
            ("Food",  s.FoodMarketQty.Select(v => (double)v).ToArray(),  "#cd6"),
            ("Cloth", s.ClothMarketQty.Select(v => (double)v).ToArray(), "#88f"),
            ("Pills", s.PillMarketQty.Select(v => (double)v).ToArray(),  "#fa6"),
            ("Herbs", s.HerbMarketQty.Select(v => (double)v).ToArray(),  "#9fd"),
        });
        _marketPricePlot.DrawMulti("Average market prices", s.Years, new[] {
            ("Food",  s.AvgFoodPrice.Select(v => (double)v).ToArray(),  "#cd6"),
            ("Cloth", s.AvgClothPrice.Select(v => (double)v).ToArray(), "#88f"),
            ("Pills", s.AvgPillPrice.Select(v => (double)v).ToArray(),  "#fa6"),
            ("Herbs", s.AvgHerbPrice.Select(v => (double)v).ToArray(),  "#9fd"),
        });

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== Ownership history ===");
        if (s.OwnershipHistory.Count == 0) sb.AppendLine("(no transitions)");
        foreach (var line in s.OwnershipHistory) sb.AppendLine(line);
        _ownershipLog.Text = sb.ToString();
    }

    private sealed record SettListItem(string Id, string Display)
    {
        public override string ToString() => Display;
    }
}
