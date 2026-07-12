using System.IO;
using System.IO.Compression;
using EconomySim.Clans;

namespace EconomySim.Sim;

/// <summary>
/// Append-only binary event archive. Replaces the unbounded in-memory growth of
/// <see cref="Clan.SettlementHistory"/> with a streamed-to-disk format. Solves the long-sim
/// memory leak where 3M+ events would accumulate ~450MB heap by y1000.
///
/// Format: gzipped binary stream of fixed-shape records (see WriteEvent for layout).
///   • ~8 bytes per event after gzip vs ~15 for gzipped JSON
///   • Per-event header carries the clan id so reads can filter without an index
///   • Batched writes — events buffered to a MemoryStream then dumped through GZipStream
///     periodically (FlushInterval) to amortize compression cost
///
/// What goes here:
///   • Every SettlementEvent that previously appended to Clan.SettlementHistory
///   • Includes raids, conquests, surrenders, plague outbreaks, talent discoveries,
///     absorbed/merged-clan events
///
/// What does NOT go here:
///   • world.LogEvent narrative strings (text log, separate stream, already bounded by queue)
///   • Save snapshots (SaveSystem owns those, also gzipped jsonl)
///
/// Clan.SettlementHistory still keeps the last N events in memory for the chart's
/// "recent activity" display. Full history loads from this file on demand.
/// </summary>
public sealed class EventStore : System.IDisposable
{
    private const int BinaryFormatVersion = 1;
    private static readonly byte[] MagicHeader = new byte[] { (byte)'E', (byte)'V', (byte)'T', BinaryFormatVersion };

    /// <summary>Buffer events up to this many bytes before compressing+writing to disk.
    /// 256KB is a good balance: small enough that mid-sim crashes don't lose much, large
    /// enough that gzip gets good compression ratios per chunk.</summary>
    private const int FlushBufferThresholdBytes = 256 * 1024;

    private readonly string _path;
    private readonly object _writeLock = new();
    private MemoryStream _buffer;
    private BinaryWriter _writer;
    private long _totalEventsWritten;
    private bool _disposed;

    /// <summary>Open the event archive. <paramref name="append"/>=false (default) TRUNCATES + writes
    /// a fresh magic header — the file belongs to one fresh run. <paramref name="append"/>=true on an
    /// EXISTING file leaves it intact and appends after its blocks (RESUME path) — the header is
    /// already there, so we don't rewrite it. (append=true with no existing file behaves like fresh.)</summary>
    public EventStore(string path, bool append = false)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        if (!append || !File.Exists(path))
        {
            // Fresh run: truncate any existing file + write the magic header.
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
            using var gz = new GZipStream(fs, CompressionLevel.Fastest, leaveOpen: false);
            gz.Write(MagicHeader, 0, MagicHeader.Length);
        }
        // append + existing file: leave it as-is; new events append after the existing gzip blocks.

        _buffer = new MemoryStream(FlushBufferThresholdBytes);
        _writer = new BinaryWriter(_buffer);
    }

    /// <summary>Append one event. Thread-safe; multiple parallel systems can log
    /// concurrently. Flushes the compressed buffer to disk when threshold reached.</summary>
    public void WriteEvent(int clanId, SettlementEvent ev)
    {
        lock (_writeLock)
        {
            // Encode this event into the in-memory buffer.
            //   [Kind: 1 byte]
            //   [ClanId: 4 bytes]
            //   [Year: 2 bytes ushort]
            //   [SettlementId: 4 bytes]
            //   [CounterpartyClanId: 4 bytes, -1 if null]
            //   [Amount: 8 bytes long]
            //   [CultivatorsLost: 4 bytes]
            //   [PartyClanCount: 1 byte]
            //   [PartyClanIds: 4 bytes each × PartyClanCount]
            _writer.Write((byte)ev.Kind);
            _writer.Write(clanId);
            _writer.Write((ushort)System.Math.Clamp(ev.Year, 0, ushort.MaxValue));
            _writer.Write(ev.SettlementId);
            _writer.Write(ev.CounterpartyClanId ?? -1);
            _writer.Write(ev.Amount);
            _writer.Write(ev.CultivatorsLost);
            byte partyCount = (byte)System.Math.Min(255, ev.PartyClanIds?.Count ?? 0);
            _writer.Write(partyCount);
            if (partyCount > 0 && ev.PartyClanIds is not null)
            {
                for (int i = 0; i < partyCount; i++)
                    _writer.Write(ev.PartyClanIds[i]);
            }
            _totalEventsWritten++;

            if (_buffer.Length >= FlushBufferThresholdBytes)
                FlushLocked();
        }
    }

    /// <summary>Force-flush the in-memory buffer to disk. Called at sim end + periodically
    /// when buffer fills. Caller must hold _writeLock OR call the public Flush() wrapper.</summary>
    private void FlushLocked()
    {
        if (_buffer.Length == 0) return;
        // Append the buffer's bytes as a new gzip block. Concatenated gzip blocks are
        // transparent to gunzip — they decompress as one stream.
        using (var fs = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read))
        using (var gz = new GZipStream(fs, CompressionLevel.Fastest, leaveOpen: false))
            _buffer.WriteTo(gz);
        _buffer.SetLength(0);
        _buffer.Position = 0;
    }

    public void Flush()
    {
        lock (_writeLock) FlushLocked();
    }

    public long TotalEventsWritten { get { lock (_writeLock) return _totalEventsWritten; } }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_writeLock)
        {
            FlushLocked();
            _writer.Dispose();
            _buffer.Dispose();
        }
    }

    /// <summary>Read every event from a saved archive. Returns events with their clan id.
    /// For chart-report use: filter to (clanId == X) to reconstruct one clan's full history.
    /// Streams from disk — doesn't load the whole file into memory.</summary>
    public static System.Collections.Generic.IEnumerable<(int clanId, SettlementEvent ev)> ReadAll(string path)
    {
        if (!File.Exists(path)) yield break;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var br = new BinaryReader(gz);

        // Verify magic header
        byte[] hdr = br.ReadBytes(4);
        if (hdr.Length < 4 || hdr[0] != (byte)'E' || hdr[1] != (byte)'V' || hdr[2] != (byte)'T')
            yield break;
        // hdr[3] is version, currently 1

        while (true)
        {
            byte kindByte;
            try { kindByte = br.ReadByte(); }
            catch (EndOfStreamException) { yield break; }

            int clanId = br.ReadInt32();
            ushort year = br.ReadUInt16();
            int settlementId = br.ReadInt32();
            int counterparty = br.ReadInt32();
            long amount = br.ReadInt64();
            int cultivatorsLost = br.ReadInt32();
            byte partyCount = br.ReadByte();
            System.Collections.Generic.List<int>? partyIds = null;
            if (partyCount > 0)
            {
                partyIds = new(partyCount);
                for (int i = 0; i < partyCount; i++)
                    partyIds.Add(br.ReadInt32());
            }
            var ev = new SettlementEvent(year, settlementId, (SettlementEventKind)kindByte,
                counterparty == -1 ? null : counterparty, amount, cultivatorsLost, partyIds);
            yield return (clanId, ev);
        }
    }
}
