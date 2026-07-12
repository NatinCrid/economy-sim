using EconomySim.Core;
using EconomySim.Sim;
using EconomySim.World;

namespace EconomySim.Persistence;

public sealed class SaveManager
{
    private readonly ISaveSerializer _serializer;

    public SaveManager(ISaveSerializer serializer)
    {
        _serializer = serializer;
    }

    public string DefaultDirectory => Path.Combine(AppContext.BaseDirectory, "saves");

    public string QuickSavePath => Path.Combine(DefaultDirectory, "quicksave" + _serializer.FileExtension);

    public void Save(GameWorld world, GameClock clock, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? DefaultDirectory);
        var bundle = new SaveBundle
        {
            ClockNow = clock.Now,
            ClockSpeed = clock.Speed,
            ClockPaused = clock.Paused,
            World = world,
        };
        _serializer.Save(bundle, path);
    }

    public (GameWorld world, GameClock clock) Load(string path)
    {
        var bundle = _serializer.Load(path);
        var clock = new GameClock(bundle.ClockNow)
        {
            Speed = bundle.ClockSpeed,
            Paused = bundle.ClockPaused,
        };
        return (bundle.World, clock);
    }

    public bool QuickSaveExists() => File.Exists(QuickSavePath);
}
