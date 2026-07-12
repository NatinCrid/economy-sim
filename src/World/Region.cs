using System.Text.Json.Serialization;

namespace EconomySim.World;

public sealed class Region
{
    public int Id { get; }
    public string Name { get; set; }
    public List<int> TileIds { get; set; } = new();

    /// <summary>Region IDs that border this region on the world map. Computed at worldgen
    /// from slot positions (centers within ~380 units of each other). Used by clan systems
    /// to constrain raids, conquests, and other interactions to geographically reachable
    /// targets — no more empires with one settlement here and another across the map.</summary>
    public List<int> NeighborRegionIds { get; set; } = new();

    public List<int> LostTechniqueIds { get; set; } = new();

    // Layout for the World map view (relative to a virtual canvas, painted by the UI). Set at worldgen.
    public float MapX { get; set; }
    public float MapY { get; set; }
    public float MapW { get; set; }
    public float MapH { get; set; }

    // Dominant terrain used for the region's overview color (computed at worldgen).
    public Terrain DominantTerrain { get; set; } = Terrain.Plains;

    // Grid dimensions of this region's tile map (square root of TileIds.Count, set at worldgen).
    public int TileGridW { get; set; }
    public int TileGridH { get; set; }

    [JsonConstructor]
    public Region(int id, string name) { Id = id; Name = name; }
}
