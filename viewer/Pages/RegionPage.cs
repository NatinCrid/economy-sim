namespace EconomyViewer.Pages;

/// <summary>Placeholder — per-region aggregate data isn't yet captured by ChartReport. When
/// implemented, this page would show region-level breakdowns: pop per region, food production
/// per region, market activity per region, settlement count per region, etc.</summary>
public sealed class RegionPage : UserControl
{
    private readonly System.Windows.Forms.Label _placeholder = new()
    {
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        Font = new Font("Segoe UI", 11),
        ForeColor = System.Drawing.Color.FromArgb(0x9b, 0xbb, 0xdd),
        Text = "Region data not yet captured by ChartReport.\n\n" +
               "When wired, this page would show per-region aggregates:\n" +
               "population, food production, market activity, settlement count, etc.",
    };

    public RegionPage()
    {
        Dock = DockStyle.Fill;
        Controls.Add(_placeholder);
    }

    public void Render(Report report)
    {
        // No-op until region data is added to ChartReport.
    }
}
