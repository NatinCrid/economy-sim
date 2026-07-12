using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using EconomySim.Characters;
using EconomySim.Clans;

namespace EconomySim.Sim;

/// <summary>
/// Append-only COLD archive of dissolved clans. Fixes the long-sim heap leak where every dissolved
/// clan stayed in <c>world.DissolvedClans</c> FOREVER carrying its full payload — up to 100
/// <see cref="DeceasedStub"/>s plus per-tile inventories and ~15 relationship/history dicts. That
/// pile grows with CUMULATIVE dissolutions (independent of the living-pop cap): invisible at y1000
/// but compounding past it, which is why the heap "runs away" only in very long runs.
///
/// On dissolution (<see cref="EconomySim.World.GameWorld.RetireClan"/>) the clan's permanent record
/// (identity + final deceased roster) is FLUSHED here as a flat gzipped-JSON line, then the heavy
/// collections are cleared from the in-memory object. Memory keeps only a slim identity stub for
/// <c>GetAnyClan</c> lookups; the lore lives on disk, retrievable via <see cref="ReadAll"/>.
///
/// Mirrors <see cref="EventStore"/> (which already streams Clan.SettlementHistory to disk for the
/// same reason). Format: gzipped JSONL — one record per line. Concatenated gzip blocks decompress
/// as a single stream, so buffered appends are transparent to readers.
/// </summary>
public sealed class DissolvedClanArchive : System.IDisposable
{
    /// <summary>Buffer records up to this many bytes before compressing + appending to disk —
    /// small enough that a mid-sim crash loses little, large enough for good gzip ratios.</summary>
    private const int FlushBufferThresholdBytes = 256 * 1024;

    private readonly string _path;
    private readonly object _writeLock = new();
    private readonly MemoryStream _buffer;
    private long _totalWritten;
    private bool _disposed;

    /// <summary>Open the archive. <paramref name="append"/>=false (default) TRUNCATES any existing
    /// file — it belongs to one fresh run. <paramref name="append"/>=true on an EXISTING file leaves
    /// it intact and appends after its records (RESUME path), so a resumed sim keeps the dissolved
    /// clans archived before the checkpoint. (append=true with no existing file behaves like fresh.)</summary>
    public DissolvedClanArchive(string path, bool append = false)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!append || !File.Exists(path))
            using (File.Create(path)) { }   // fresh run: truncate
        // append + existing: leave as-is; new records append after the existing gzip blocks.
        _buffer = new MemoryStream(FlushBufferThresholdBytes);
    }

    /// <summary>Serialize one dissolved clan's permanent record into the buffer (thread-safe;
    /// dissolutions can fire from parallel systems). Flushes to disk when the buffer fills.
    /// Call BEFORE the caller clears the clan's collections — this reads them synchronously.</summary>
    public void WriteClan(Clan clan)
    {
        var record = new DissolvedClanRecord
        {
            Id = clan.Id,
            SurName = clan.SurName,
            DissolvedDay = clan.DissolvedDay,
            Deceased = clan.DeceasedMembers,
        };
        byte[] line = JsonSerializer.SerializeToUtf8Bytes(record);
        lock (_writeLock)
        {
            _buffer.Write(line, 0, line.Length);
            _buffer.WriteByte((byte)'\n');
            _totalWritten++;
            if (_buffer.Length >= FlushBufferThresholdBytes) FlushLocked();
        }
    }

    private void FlushLocked()
    {
        if (_buffer.Length == 0) return;
        // Append the buffer as a new gzip block (concatenated members decompress as one stream).
        using (var fs = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read))
        using (var gz = new GZipStream(fs, CompressionLevel.Fastest, leaveOpen: false))
            _buffer.WriteTo(gz);
        _buffer.SetLength(0);
        _buffer.Position = 0;
    }

    public void Flush() { lock (_writeLock) FlushLocked(); }

    public long TotalWritten { get { lock (_writeLock) return _totalWritten; } }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_writeLock) { FlushLocked(); _buffer.Dispose(); }
    }

    /// <summary>Stream every archived dissolved-clan record back from disk (for reports that want
    /// the full lineage of extinct clans). Does not load the whole file into memory at once.</summary>
    public static IEnumerable<DissolvedClanRecord> ReadAll(string path)
    {
        if (!File.Exists(path)) yield break;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var reader = new StreamReader(gz);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            DissolvedClanRecord? rec = null;
            try { rec = JsonSerializer.Deserialize<DissolvedClanRecord>(line); }
            catch (JsonException) { /* skip a torn trailing line from a crash mid-flush */ }
            if (rec is not null) yield return rec;
        }
    }

    /// <summary>Flat, on-disk record for one dissolved clan. NOT a live object graph — just the
    /// permanent identity + deceased roster we keep for posterity once the clan leaves memory.</summary>
    public sealed class DissolvedClanRecord
    {
        public int Id { get; set; }
        public string SurName { get; set; } = "";
        public int? DissolvedDay { get; set; }
        public List<DeceasedStub> Deceased { get; set; } = new();
    }
}
