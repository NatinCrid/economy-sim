using System.Text.Json.Serialization;
using EconomySim.Economy;

namespace EconomySim.World;

public enum Terrain { Plains, Forest, Mountain, River, Coast }

public sealed class Tile
{
    public int Id { get; }
    public int RegionId { get; }
    public int X { get; }
    public int Y { get; }
    public Terrain Terrain { get; set; } = Terrain.Plains;
    public List<int> SettlementIds { get; set; } = new();
    public int? OwnerClanId { get; set; }
    public List<ResourceNode> Nodes { get; set; } = new();

    [JsonConstructor]
    public Tile(int id, int regionId, int x, int y) { Id = id; RegionId = regionId; X = x; Y = y; }
}
