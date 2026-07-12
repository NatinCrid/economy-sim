using ScottPlot.WinForms;
using static EconomyViewer.PlotUtil;
using Orientation = System.Windows.Forms.Orientation;

namespace EconomyViewer.Pages;

/// <summary>Per-clan view — left pane is a filterable/sortable clan list, right pane is a
/// tabbed set of chart panels for the selected clan.</summary>
public sealed class ClansPage : UserControl
{
    private Report? _report;

    private readonly ToolStrip _filterBar = new();
    private readonly ToolStripLabel _filterLabel = new("Filter:");
    private readonly ToolStripTextBox _filterBox = new() { Size = new Size(180, 24) };
    private readonly ToolStripLabel _sortLabel = new("Sort:");
    private readonly ToolStripComboBox _sortBox = new() { Size = new Size(160, 24) };

    private readonly SplitContainer _split = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Vertical,
        SplitterDistance = 280,
        FixedPanel = FixedPanel.Panel1,
    };

    private readonly ListBox _clanList = new()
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

    private readonly FormsPlot _membersPlot = NewPlot();
    private readonly ToggleablePlot _foodPlot = new();
    private readonly FormsPlot _sentimentPlot = NewPlot();
    private readonly FormsPlot _silverPlot = NewPlot();
    private readonly ToggleablePlot _cashflowPlot = new();
    private readonly ToggleablePlot _cultivatorsPlot = new();
    private readonly ToggleablePlot _bizPlot = new();
    private readonly TextBox _settlementLog = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        Font = new Font("Consolas", 9),
        WordWrap = false,
    };

    public ClansPage()
    {
        Dock = DockStyle.Fill;
        BuildFilterBar();
        BuildTabs();
        Controls.Add(_split);
        Controls.Add(_filterBar);
        _split.Panel1.Controls.Add(_clanList);
        _split.Panel2.Controls.Add(_tabs);
        _split.Panel2.Controls.Add(_summary);
        _clanList.SelectedIndexChanged += (_, _) => RenderSelected();
        _filterBox.TextChanged += (_, _) => PopulateList();
        _sortBox.SelectedIndexChanged += (_, _) => PopulateList();
    }

    private void BuildFilterBar()
    {
        _sortBox.Items.AddRange(new object[] { "Surname", "Members (final)", "Silver (peak)", "Sentiment (avg)" });
        _sortBox.SelectedIndex = 0;
        _filterBar.Items.AddRange(new ToolStripItem[]
        {
            _filterLabel, _filterBox,
            new ToolStripSeparator(),
            _sortLabel, _sortBox,
        });
    }

    private void BuildTabs()
    {
        var t1 = new TabPage("Population / Food / Sentiment");
        var l1 = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1 };
        for (int i = 0; i < 3; i++) l1.RowStyles.Add(new RowStyle(SizeType.Percent, 33.33f));
        l1.Controls.Add(_membersPlot, 0, 0);
        l1.Controls.Add(_foodPlot, 0, 1);
        l1.Controls.Add(_sentimentPlot, 0, 2);
        t1.Controls.Add(l1);
        _tabs.TabPages.Add(t1);

        var t2 = new TabPage("Silver / Cashflow");
        var l2 = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
        l2.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
        l2.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
        l2.Controls.Add(_silverPlot, 0, 0);
        l2.Controls.Add(_cashflowPlot, 0, 1);
        t2.Controls.Add(l2);
        _tabs.TabPages.Add(t2);

        var t3 = new TabPage("Cultivators by realm");
        t3.Controls.Add(_cultivatorsPlot);
        _tabs.TabPages.Add(t3);

        var t4 = new TabPage("Businesses");
        t4.Controls.Add(_bizPlot);
        _tabs.TabPages.Add(t4);

        var t5 = new TabPage("Settlement events");
        t5.Controls.Add(_settlementLog);
        _tabs.TabPages.Add(t5);
    }

    public void Render(Report report)
    {
        _report = report;
        PopulateList();
    }

    private void PopulateList()
    {
        if (_report is null) return;
        string filter = _filterBox.Text.Trim().ToLowerInvariant();
        var entries = _report.Clans
            .Select(kv => (Id: kv.Key, Data: kv.Value))
            .Where(e => filter.Length == 0 || e.Data.Surname.ToLowerInvariant().Contains(filter));

        entries = (_sortBox.SelectedIndex switch
        {
            1 => entries.OrderByDescending(e => e.Data.Members.Length > 0 ? e.Data.Members[^1] : 0),
            2 => entries.OrderByDescending(e => e.Data.Silver.Length > 0 ? e.Data.Silver.Max() : 0L),
            3 => entries.OrderByDescending(e => e.Data.Sentiment.Length > 0 ? e.Data.Sentiment.Average() : 0.0),
            _ => entries.OrderBy(e => e.Data.Surname),
        });

        _clanList.BeginUpdate();
        _clanList.Items.Clear();
        foreach (var e in entries)
        {
            int finalMem = e.Data.Members.Length > 0 ? e.Data.Members[^1] : 0;
            string origin = string.IsNullOrEmpty(e.Data.StartingRegionName) ? "?" : e.Data.StartingRegionName;
            _clanList.Items.Add(new ClanListItem(e.Id, $"{e.Data.Surname} (id {e.Id}) — {origin} — pop {finalMem}"));
        }
        _clanList.EndUpdate();
        if (_clanList.Items.Count > 0) _clanList.SelectedIndex = 0;
    }

    private void RenderSelected()
    {
        if (_report is null || _clanList.SelectedItem is not ClanListItem item) return;
        if (!_report.Clans.TryGetValue(item.Id, out var c)) return;
        int last = c.Members.Length - 1;
        if (last < 0) return;

        string origin = string.IsNullOrEmpty(c.StartingRegionName) ? "?" : c.StartingRegionName;
        _summary.Text =
            $"{c.Surname} (id {item.Id}) — origin: {origin}  |  " +
            $"final: {c.Members[last]:N0} members, {c.Silver[last]:N0} silver, " +
            $"{c.Food[last]:N0} food, sentiment {c.Sentiment[last]:F0}, " +
            $"{c.CultivatorCount[last]:N0} cultivators, {c.Karma[last]:+0;-0;0} karma";

        DrawLine(_membersPlot, "Members over time", c.Years, c.Members, "#7bd");
        _foodPlot.DrawMulti("Food: held vs target", c.Years, new[] {
            ("Food held", c.Food.Select(v => (double)v).ToArray(),       "#bf8"),
            ("Target",    c.FoodDemand.Select(v => (double)v).ToArray(), "#666"),
        });
        DrawLineD(_sentimentPlot, "Sentiment (0-100)", c.Years, c.Sentiment, "#fa6");

        DrawLineL(_silverPlot, "Silver over time", c.Years, c.Silver, "#dca");
        DrawCashflow(_cashflowPlot, c);
        DrawCultivators(_cultivatorsPlot, c);
        DrawBusinesses(_bizPlot, c);

        if (c.SettlementEvents.Count == 0)
            _settlementLog.Text = "(no settlement events for this clan)";
        else
        {
            var sb = new System.Text.StringBuilder();
            if (c.SettlementEventsDropped > 0)
                sb.AppendLine($"({c.SettlementEventsDropped} earlier event(s) not shown — log capped at 50)\r\n");
            foreach (var ev in c.SettlementEvents) sb.AppendLine(ev);
            _settlementLog.Text = sb.ToString();
        }
    }

    private static void DrawCashflow(ToggleablePlot p, ClanData c)
    {
        p.DrawMulti("Cumulative cashflow streams", c.Years, new[] {
            ("Selling earned",     c.CumEarnedSelling.Select(v => (double)v).ToArray(),     "#7d8"),
            ("Wage income",        c.CumWageIncome.Select(v => (double)v).ToArray(),         "#bf8"),
            ("Tax in (owner)",     c.CumTaxIn.Select(v => (double)v).ToArray(),              "#9bd"),
            ("Market tax in 7%",   c.CumMarketTaxIn.Select(v => (double)v).ToArray(),        "#5fa"),
            ("Silver mined",       c.CumSilverMined.Select(v => (double)v).ToArray(),        "#dca"),
            ("Rent received",      c.CumRentReceived.Select(v => (double)v).ToArray(),       "#5cc"),
            ("Banditry loot",      c.CumBanditryLootIn.Select(v => (double)v).ToArray(),     "#fc8"),
            ("Buying spent",       c.CumSpentBuying.Select(v => (double)v).ToArray(),        "#e87"),
            ("Biz wages paid",     c.CumBusinessWagesPaid.Select(v => (double)v).ToArray(),  "#c66"),
            ("Tax paid (tenant)",  c.CumTaxPaid.Select(v => (double)v).ToArray(),            "#a8a"),
            ("Market tax paid",    c.CumMarketTaxOut.Select(v => (double)v).ToArray(),       "#a55"),
            ("Rent paid",          c.CumRentPaid.Select(v => (double)v).ToArray(),           "#d77"),
            ("Build/upgrade fees", c.CumFeePaidOut.Select(v => (double)v).ToArray(),         "#b86"),
            ("Banditry losses",    c.CumBanditryLossOut.Select(v => (double)v).ToArray(),    "#c44"),
        });
    }

    private static void DrawCultivators(ToggleablePlot p, ClanData c)
    {
        p.DrawMulti("Cultivators by realm", c.Years, new[] {
            ("Mortal",          c.AtMortal.Select(v => (double)v).ToArray(),             "#888"),
            ("Qi Refining",     c.AtQiRefining.Select(v => (double)v).ToArray(),         "#fa6"),
            ("Foundation",      c.AtFoundation.Select(v => (double)v).ToArray(),         "#cd6"),
            ("Core Formation",  c.AtCoreFormation.Select(v => (double)v).ToArray(),      "#7d8"),
            ("Nascent Soul",    c.AtNascentSoul.Select(v => (double)v).ToArray(),        "#8be"),
            ("Spirit Severing", c.AtSpiritSevering.Select(v => (double)v).ToArray(),     "#88f"),
            ("Dao Seeking",     c.AtDaoSeeking.Select(v => (double)v).ToArray(),         "#c8d"),
            ("Immortal Asc.",   c.AtImmortalAscension.Select(v => (double)v).ToArray(),  "#fac"),
            ("True Immortal",   c.AtTrueImmortal.Select(v => (double)v).ToArray(),       "#dca"),
            ("Dao Lord",        c.AtDaoLord.Select(v => (double)v).ToArray(),            "#fff"),
        });
    }

    private static void DrawBusinesses(ToggleablePlot p, ClanData c)
    {
        p.DrawMulti("Businesses by kind", c.Years, new[] {
            ("Farms",        c.Farms.Select(v => (double)v).ToArray(),        "#cd6"),
            ("Weavers",      c.Weavers.Select(v => (double)v).ToArray(),      "#88f"),
            ("HerbGardens",  c.HerbGardens.Select(v => (double)v).ToArray(),  "#bf8"),
            ("SpiritFarms",  c.SpiritFarms.Select(v => (double)v).ToArray(),  "#9fd"),
            ("Storefronts",  c.Storefronts.Select(v => (double)v).ToArray(),  "#7d8"),
            ("TradingPosts", c.TradingPosts.Select(v => (double)v).ToArray(), "#fac"),
            ("Caravans",     c.Caravans.Select(v => (double)v).ToArray(),     "#fa6"),
            ("SilverMines",  c.SilverMines.Select(v => (double)v).ToArray(),  "#dca"),
            ("AlchemyShops", c.AlchemyShops.Select(v => (double)v).ToArray(), "#c8d"),
        });
    }

    private sealed record ClanListItem(string Id, string Display)
    {
        public override string ToString() => Display;
    }
}
