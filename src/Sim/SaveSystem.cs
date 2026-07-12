using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using EconomySim.World;
using EconomySim.Clans;

namespace EconomySim.Sim;

/// <summary>
/// Periodic full-world snapshots written to a single appendable file. The file is a
/// concatenation of independent gzip blocks; each block contains one snapshot's JSON
/// followed by a newline. gunzip decompresses concatenated gzip blocks transparently,
/// so the result is a clean JSONL stream — one snapshot per line.
///
/// Format: <c>econ_save_seed{seed}.jsonl.gz</c>
///   line 1 (gzip block 1): {"_year":1000, "_seed":42, "world":{...}}
///   line 2 (gzip block 2): {"_year":2000, ...}
///   ...
///
/// Use cases:
///   1. Crash backup — if a long sim dies at year 7500, the previous saves are intact.
///   2. Post-sim analysis — extraction tools can read snapshot-by-snapshot.
///   3. Memory pressure relief (future) — old in-memory history can be cleared after a
///      successful save without losing data.
///
/// NOT a load/resume system. We never reconstruct a world from these files (yet).
/// </summary>
public static class SaveSystem
{
    private static readonly JsonSerializerOptions _opts = new()
    {
        // The world graph has dictionary->object->list cycles. IgnoreCycles writes a $ref
        // marker for back-edges instead of throwing. Tradeoff: read tools must handle it.
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        IncludeFields = false,
        WriteIndented = false,
        // Skip uncapped history lists when writing snapshots. These accumulators are kept
        // in-memory for the end-of-sim HTML report (ChartReport reads them directly) but
        // they're useless for save-as-archive purposes and blow the file size to multi-GB
        // per snapshot. Without skipping these, a 10000y sim wrote 50GB of saves; with the
        // skip the saves are 10-50MB each (live state only).
        //   Clan.SettlementHistory  — uncapped per-clan event log (40k+ entries per clan)
        //   Clan.DeceasedMembers    — accumulated dead-character stubs (grows monotonically)
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers = { SkipHeavyHistoryFields },
        },
    };

    /// <summary>JsonTypeInfo modifier that marks heavy uncapped history lists as
    /// non-serializing. Applied to <see cref="Clan"/>. The in-memory data still exists
    /// (other code paths can read it); only this serializer skips it.</summary>
    private static void SkipHeavyHistoryFields(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Type != typeof(Clan)) return;
        foreach (var prop in typeInfo.Properties)
        {
            if (prop.Name == "SettlementHistory" || prop.Name == "DeceasedMembers")
                prop.ShouldSerialize = static (_, _) => false;
        }
    }

    /// <summary>CLEAN-ROOM a per-run output folder before a new sim writes into it: if the folder
    /// already exists (a prior run of the same {years}y_seed{seed} config), delete it so the new
    /// run's cold saves — world snapshot, dissolved-clan archive, event store, report — can't mix
    /// with stale files from the old run. Scoped to EXACTLY this one folder. Best-effort: if a file
    /// is locked (e.g. report.html open in a browser), we log+skip the wipe and let the run's own
    /// overwrites/truncates cover it rather than crash.</summary>
    public static void PrepareRunFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (System.Exception ex) when (ex is IOException or System.UnauthorizedAccessException)
        {
            System.Console.WriteLine($"  [run-folder] could not fully clear {folder} ({ex.GetType().Name}); reusing + overwriting.");
        }
        Directory.CreateDirectory(folder);
    }

    /// <summary>Append one snapshot (year, seed, full world) as a gzip block to the
    /// shared save file. Safe to call repeatedly — each call adds a new block. Returns
    /// the path that was written to.</summary>
    public static string AppendSnapshot(GameWorld world, int year, int seed, string outDir)
    {
        Directory.CreateDirectory(outDir);
        string path = Path.Combine(outDir, $"econ_save_seed{seed}.jsonl.gz");

        // FileMode.Append lets the gzip blocks accumulate. Each block is independent —
        // it ends when the GZipStream is disposed, flushing the trailing CRC + isize.
        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        using var gz = new GZipStream(fs, CompressionLevel.Fastest, leaveOpen: false);

        // Write the snapshot envelope: meta fields first, then the world payload.
        // Newline at end so post-gunzip the file reads as JSONL.
        var envelope = new SnapshotEnvelope
        {
            Year = year,
            Seed = seed,
            UtcNow = System.DateTime.UtcNow.ToString("o"),
            World = world,
        };
        JsonSerializer.Serialize(gz, envelope, _opts);
        // Manual newline so gunzip output is JSONL-compatible.
        gz.WriteByte((byte)'\n');
        return path;
    }

    /// <summary>Load the LATEST snapshot's world + year from a gzipped-JSONL save file (last block
    /// wins). Returns null if missing/empty/unreadable. The world is live state MINUS the skipped
    /// heavy history (DeceasedMembers/SettlementHistory) — fine for RESUME (lore, not needed to
    /// continue). Caller must RebuildIndices() before use. This makes the formerly "write-only"
    /// snapshot loadable: the world graph is ID-based (no object cycles), so the IgnoreCycles
    /// serializer dropped nothing structural — only the two explicitly-skipped lore lists.</summary>
    public static (GameWorld world, int year)? LoadLatestSnapshot(string path)
    {
        if (!File.Exists(path)) return null;
        string? lastLine = null;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var gz = new GZipStream(fs, CompressionMode.Decompress))
        using (var reader = new StreamReader(gz))
        {
            string? line;
            while ((line = reader.ReadLine()) is not null)
                if (line.Length > 0) lastLine = line;   // keep only the most recent snapshot block
        }
        if (lastLine is null) return null;
        SnapshotEnvelope? env;
        try { env = JsonSerializer.Deserialize<SnapshotEnvelope>(lastLine, _opts); }
        catch (JsonException) { return null; }
        return env?.World is null ? null : (env.World, env.Year);
    }

    /// <summary>Envelope written per snapshot. Keys prefixed with _ so they sort to the
    /// top of any JSON viewer and don't collide with the World's own fields.</summary>
    private sealed class SnapshotEnvelope
    {
        [JsonPropertyName("_year")]    public int Year { get; set; }
        [JsonPropertyName("_seed")]    public int Seed { get; set; }
        [JsonPropertyName("_utcNow")]  public string UtcNow { get; set; } = "";
        [JsonPropertyName("world")]    public GameWorld? World { get; set; }
    }
}
