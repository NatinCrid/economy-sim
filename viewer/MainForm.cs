using EconomyViewer.Pages;

namespace EconomyViewer;

/// <summary>Top-level shell. Toolbar at top with Open + status, main area is a TabControl
/// with one page per data scope (Global / Clans / Settlements / Region / Performance).</summary>
public sealed class MainForm : Form
{
    private Report? _report;

    private readonly ToolStrip _toolbar = new()
    {
        BackColor = System.Drawing.Color.FromArgb(0x22, 0x22, 0x2b),
        ForeColor = System.Drawing.Color.FromArgb(0xdd, 0xdd, 0xee),
        Renderer = new ToolStripProfessionalRenderer(new DarkColorTable()),
    };
    private readonly ToolStripButton _openBtn = new("Open report...")
    {
        ForeColor = System.Drawing.Color.FromArgb(0xdd, 0xdd, 0xee),
    };
    private readonly ToolStripLabel _statusLabel = new("(no file loaded)")
    {
        ForeColor = System.Drawing.Color.FromArgb(0x9b, 0xbb, 0xdd),
    };

    private readonly TabControl _mainTabs = new() { Dock = DockStyle.Fill };
    private readonly GlobalPage _globalPage = new();
    private readonly ClansPage _clansPage = new();
    private readonly SettlementsPage _settlementsPage = new();
    private readonly RegionPage _regionPage = new();
    private readonly PerformancePage _perfPage = new();

    public MainForm(string? initialReportPath)
    {
        Text = "Economy Viewer";
        Size = new Size(1500, 950);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = System.Drawing.Color.FromArgb(0x1a, 0x1a, 0x22);
        ForeColor = System.Drawing.Color.FromArgb(0xdd, 0xdd, 0xee);

        BuildToolbar();
        BuildTabs();

        Controls.Add(_mainTabs);
        Controls.Add(_toolbar);

        if (!string.IsNullOrEmpty(initialReportPath) && File.Exists(initialReportPath))
            LoadReport(initialReportPath);
    }

    private void BuildToolbar()
    {
        _openBtn.Click += (_, _) => OpenReportDialog();
        _toolbar.Items.AddRange(new ToolStripItem[]
        {
            _openBtn,
            new ToolStripSeparator(),
            _statusLabel,
        });
    }

    private void BuildTabs()
    {
        _mainTabs.TabPages.Add(MakePage("Global", _globalPage));
        _mainTabs.TabPages.Add(MakePage("Clans", _clansPage));
        _mainTabs.TabPages.Add(MakePage("Settlements", _settlementsPage));
        _mainTabs.TabPages.Add(MakePage("Region", _regionPage));
        _mainTabs.TabPages.Add(MakePage("Performance", _perfPage));
    }

    private static TabPage MakePage(string title, UserControl content)
    {
        var tab = new TabPage(title);
        content.Dock = DockStyle.Fill;
        tab.Controls.Add(content);
        return tab;
    }

    private void OpenReportDialog()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Open chart report JSON",
            Filter = "Chart report (*.json)|econ_report_*.json|JSON files (*.json)|*.json|All files|*.*",
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
            LoadReport(dlg.FileName);
    }

    private void LoadReport(string path)
    {
        Cursor = Cursors.WaitCursor;
        try
        {
            _report = ReportLoader.Load(path);
            _statusLabel.Text = $"{Path.GetFileName(path)} — {_report.Clans.Count} clans, {_report.Settlements.Count} settlements, {_report.Global.Years.Length}y";
            _globalPage.Render(_report);
            _clansPage.Render(_report);
            _settlementsPage.Render(_report);
            _regionPage.Render(_report);
            _perfPage.Render(_report);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to load report:\n{ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            Cursor = Cursors.Default;
        }
    }
}

/// <summary>Dark color palette for the toolbar so it doesn't render as a white strip
/// against the dark form background.</summary>
internal sealed class DarkColorTable : ProfessionalColorTable
{
    public override System.Drawing.Color ToolStripGradientBegin => System.Drawing.Color.FromArgb(0x22, 0x22, 0x2b);
    public override System.Drawing.Color ToolStripGradientMiddle => System.Drawing.Color.FromArgb(0x22, 0x22, 0x2b);
    public override System.Drawing.Color ToolStripGradientEnd => System.Drawing.Color.FromArgb(0x22, 0x22, 0x2b);
    public override System.Drawing.Color ToolStripBorder => System.Drawing.Color.FromArgb(0x33, 0x33, 0x3f);
    public override System.Drawing.Color SeparatorDark => System.Drawing.Color.FromArgb(0x33, 0x33, 0x3f);
    public override System.Drawing.Color SeparatorLight => System.Drawing.Color.FromArgb(0x33, 0x33, 0x3f);
    public override System.Drawing.Color ButtonSelectedHighlight => System.Drawing.Color.FromArgb(0x33, 0x33, 0x44);
    public override System.Drawing.Color ButtonSelectedGradientBegin => System.Drawing.Color.FromArgb(0x33, 0x33, 0x44);
    public override System.Drawing.Color ButtonSelectedGradientEnd => System.Drawing.Color.FromArgb(0x33, 0x33, 0x44);
}
