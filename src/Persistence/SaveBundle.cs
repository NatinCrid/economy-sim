using EconomySim.Core;
using EconomySim.World;

namespace EconomySim.Persistence;

public sealed class SaveBundle
{
    public int SaveVersion { get; set; } = 1;
    public InGameDate ClockNow { get; set; }
    public float ClockSpeed { get; set; }
    public bool ClockPaused { get; set; }
    public GameWorld World { get; set; } = new();
}
