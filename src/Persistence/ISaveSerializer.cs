namespace EconomySim.Persistence;

public interface ISaveSerializer
{
    string FileExtension { get; }
    void Save(SaveBundle bundle, string path);
    SaveBundle Load(string path);
}
