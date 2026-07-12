using System.Text.Json.Serialization;

namespace EconomySim.Economy;

/// <summary>
/// A sell listing on a settlement's market. The seller has put items into escrow (removed from
/// their tile inventory) at an asking price. Anyone can buy from the listing at that price until
/// the qty is depleted. Cancelling returns the escrowed items to the seller.
/// </summary>
public sealed class Listing
{
    public int Id { get; }
    public int SellerClanId { get; set; }
    public int SettlementId { get; set; }
    public int ItemDefId { get; set; }
    public int Qty { get; set; }
    public int AskPrice { get; set; }
    public int PostedOnDay { get; set; }

    [JsonConstructor]
    public Listing(int id) { Id = id; }
}
