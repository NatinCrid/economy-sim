using System.Text.Json;
using System.Text.Json.Serialization;

namespace EconomySim.Persistence;

public sealed class JsonSaveSerializer : ISaveSerializer
{
    public string FileExtension => ".sav.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,   // State-2 save is a machine artifact, not for reading — keep it compact.
        PropertyNameCaseInsensitive = true,
        IncludeFields = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public void Save(SaveBundle bundle, string path)
    {
        // STREAM straight to the file (UTF-8) rather than building the whole JSON as one in-memory
        // string. A large world (e.g. a 1000y sim) serializes to hundreds of MB; the old
        // Serialize-to-string → WriteAllText path allocated an ~2x-larger UTF-16 string and OOM'd /
        // threw on big saves, which silently lost the resume.sav.json. Streaming is bounded by the
        // live object graph + a small write buffer, so it scales to arbitrarily large worlds.
        using var fs = File.Create(path);
        JsonSerializer.Serialize(fs, bundle, Options);
    }

    public SaveBundle Load(string path)
    {
        // Stream the read too — ReadAllText on a multi-hundred-MB save would hit the same string blowup.
        using var fs = File.OpenRead(path);
        var bundle = JsonSerializer.Deserialize<SaveBundle>(fs, Options)
            ?? throw new InvalidOperationException("Save file deserialized as null.");
        return bundle;
    }
}
