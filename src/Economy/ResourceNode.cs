using System.Text.Json.Serialization;

namespace EconomySim.Economy;

public enum ResourceNodeKind
{
    HerbPatch,
    OreVein,
    SpiritHerbField,
    SpiritStoneMine,
    Quarry,
    Farm,
    TimberStand,
}

public sealed class ResourceNode
{
    public int Id { get; }
    public int TileId { get; }
    public ResourceNodeKind Kind { get; set; }
    public int ProducedItemDefId { get; set; }
    public int Stock { get; set; }
    public int StockCap { get; set; }
    public int RegenPerMonth { get; set; }
    public bool IsInfinite { get; set; }

    public int? OwnerClanId { get; set; }

    public int DevelopmentSlots { get; set; } = 1;

    [JsonConstructor]
    public ResourceNode(int id, int tileId, ResourceNodeKind kind, int producedItemDefId)
    {
        Id = id;
        TileId = tileId;
        Kind = kind;
        ProducedItemDefId = producedItemDefId;
    }
}
