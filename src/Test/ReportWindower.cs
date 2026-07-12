using System;
using System.IO;
using EconomySim.World;

namespace EconomySim.Test;

/// <summary>
/// Splits a run's chart report into capped-length WINDOWS so no single report.html grows too big to
/// open/read. Each segment covers up to <see cref="WindowYears"/> sim-years and is written as
/// <c>report_y{startYear}-{endYear}.html/.json</c> (absolute clock years). When a segment fills, it's
/// finalized and a fresh one begins. Used by BOTH fresh runs and resume: because segments are
/// span-named, a resumed run's new segments sit ALONGSIDE the prior run's (never overwriting) — so
/// "keep both reports" + "cap report size" are the same mechanism.
///
/// The owner calls <see cref="Tick"/> once per sim-year (absolute clock year) and <see cref="Finish"/>
/// at the end. Perf data, when captured, is attached to the FINAL segment via the Finish callback.
/// </summary>
public sealed class ReportWindower
{
    /// <summary>Max sim-years per report segment. Static so a test can lower it to exercise splitting
    /// without running thousands of years. Default 2000 keeps each report a manageable size.</summary>
    public static int WindowYears = 2000;

    private readonly string _runFolder;
    private readonly string _dissolvedArchivePath;
    private readonly int _strideYears;
    private ChartReport? _chart;
    private int _segStartAbs;
    private int _lastAbs;
    private int _segmentsStarted;

    /// <summary>Path of the most recently WRITTEN segment (for "Open Report").</summary>
    public string? LastHtmlPath { get; private set; }
    public string? LastJsonPath { get; private set; }

    /// <param name="isContinuation">True when this windower extends an EARLIER run (resume): no
    /// segment is the genuine first window of history, so houses must not re-dump their pre-window
    /// log. Seeds the segment counter so even the first resumed segment is treated as "not first".</param>
    public ReportWindower(string runFolder, bool isContinuation = false)
    {
        _runFolder = runFolder;
        _dissolvedArchivePath = Path.Combine(runFolder, "dissolved_clans.jsonl.gz");
        _strideYears = Math.Max(1, WindowYears / 500);   // ~500 snapshot points per segment
        _segmentsStarted = isContinuation ? 1 : 0;       // resume: first segment is already "not first"
    }

    /// <summary>Advance the report by one sim-year. Starts the first segment, rolls to a new segment
    /// when the window cap is reached, and records a snapshot on the stride. <paramref name="absYear"/>
    /// is the absolute clock year (so segment spans + the year axis are continuous across resumes).</summary>
    public void Tick(int absYear, GameWorld world)
    {
        if (_chart is null)
        {
            StartSegment(absYear, world);
        }
        else if (absYear - _segStartAbs >= WindowYears)
        {
            // Mid-run close: do NOT resolve dissolved-clan names — the dissolved archive is still
            // open/unflushed during the run, so reading it now would be incomplete. (Only the final
            // segment, closed after the caller flushes the archive, resolves names.)
            CloseSegment(world, applyPerf: null, resolveDissolved: false);
            StartSegment(absYear, world);
        }
        int off = absYear - _segStartAbs;
        if (off % _strideYears == 0) _chart!.Record(off, world);
        _lastAbs = absYear;
    }

    private void StartSegment(int absYear, GameWorld world)
    {
        _chart = new ChartReport { ClockYearAtReportStart = absYear, IsFirstWindow = _segmentsStarted == 0 };
        _segmentsStarted++;
        _segStartAbs = absYear;
        _lastAbs = absYear;
        _chart.SnapshotRegions(world);
        _chart.Record(0, world);
    }

    /// <summary>Write + close the FINAL (current) segment. <paramref name="applyPerf"/>, if given,
    /// is invoked on the segment's chart before writing (attaches captured perf to the last report).
    /// Call AFTER flushing the cold archives — this resolves dissolved-clan names from the archive.</summary>
    public void Finish(GameWorld world, Action<ChartReport>? applyPerf = null)
        => CloseSegment(world, applyPerf, resolveDissolved: true);

    private void CloseSegment(GameWorld world, Action<ChartReport>? applyPerf, bool resolveDissolved)
    {
        if (_chart is null) return;
        applyPerf?.Invoke(_chart);
        if (resolveDissolved) _chart.FinalizeDissolvedClans(world, _dissolvedArchivePath);
        string baseName = Path.Combine(_runFolder, $"report_y{_segStartAbs}-{_lastAbs}");
        LastHtmlPath = baseName + ".html";
        LastJsonPath = baseName + ".json";
        _chart.WriteHtml(LastHtmlPath);
        _chart.WriteJson(LastJsonPath);
        _chart = null;
    }
}
