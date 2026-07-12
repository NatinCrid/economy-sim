using System.Text.Json.Serialization;

namespace EconomySim.Economy;

public sealed class Business
{
    public int Id { get; }
    public int OwnerClanId { get; set; }
    public BusinessKind Kind { get; set; }
    public BusinessLocationKind LocationKind { get; set; }

    // The tile that physically holds the business. For owned-tile businesses this is the clan's
    // tile; for leased-slot businesses this is the settlement's tile (where output / cash lands).
    public int LocationTileId { get; set; }

    // Only set for leased-slot businesses.
    public int? LocationSettlementId { get; set; }
    public int? LocationSlotIndex { get; set; }

    public string Name { get; set; } = "";
    public int Level { get; set; } = 1;
    public bool Active { get; set; } = true;
    public int MonthlyRent { get; set; }

    // Private inventory for the business (raw inputs staged here, outputs accumulate here until
    // delivered to clan storage). For the slice we still deposit outputs into the clan inventory
    // at LocationTileId every tick; this slot is reserved for the future "in-progress" stockpile
    // used by workshops/alchemy.
    public Inventory Inventory { get; set; } = new();

    public int FoundedDayTotal { get; set; }
    public int LastTickedMonthIndex { get; set; } = int.MinValue;

    /// <summary>Month index when this business lost its manager (set by NpcFamilyAiSystem when
    /// it detects a dead manager). BusinessSystem reads this to apply 50% production for that
    /// month — workers carry on at reduced efficiency until a replacement is appointed.</summary>
    public int LastManagerLossMonth { get; set; } = int.MinValue;

    // Staffing
    public int? ManagerCharacterId { get; set; }
    public List<int> WorkerCharacterIds { get; set; } = new();

    // Bills (RimWorld-style): ordered list of recipe ids, top of list has highest priority.
    // Each tick the business iterates the list and tries to craft as many of each recipe as possible.
    public List<int> BillRecipeIds { get; set; } = new();

    [JsonConstructor]
    public Business(int id) { Id = id; }
}
