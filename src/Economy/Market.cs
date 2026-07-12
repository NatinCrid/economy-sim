using System.Text.Json.Serialization;

namespace EconomySim.Economy;

public sealed class PriceQuote
{
    public int LocalStock { get; set; }
    public int LocalDemand { get; set; } = 10;
    public int CurrentPrice { get; set; }
    /// <summary>Long-run rolling average price, updated annually via EMA from CurrentPrice.
    /// Acts as the "fair value" reference — buyers refuse to pay more than ~2× this. Stops
    /// price runaway when supply is chronically short. Initialized to BasePrice when the
    /// market quote is first created.</summary>
    public double RollingAvgPrice { get; set; }
}

public sealed class Market
{
    public int SettlementId { get; }
    public Dictionary<int, PriceQuote> Quotes { get; set; } = new();

    /// <summary>Active sell listings posted on this market, INDEXED BY ItemDefId. Items in
    /// listings are in escrow — they've been removed from the seller's tile inventory and live
    /// here until bought or cancelled. The per-item bucketing means BuyFromMarket / DecaySystem
    /// only scan listings for the item they care about, not all listings at the settlement.</summary>
    public Dictionary<int, List<Listing>> SellListingsByItem { get; set; } = new();

    [JsonConstructor]
    public Market(int settlementId) { SettlementId = settlementId; }

    /// <summary>All listings for one item, including zero-qty rows (caller can filter). Returns
    /// the actual list — callers must not mutate during iteration unless intentionally. For
    /// cleanup, prefer Market.RemoveEmpty(itemDefId).</summary>
    public IReadOnlyList<Listing> ListingsFor(int itemDefId) =>
        SellListingsByItem.TryGetValue(itemDefId, out var list) ? list : Array.Empty<Listing>();

    public int AvailableQty(int itemDefId)
    {
        if (!SellListingsByItem.TryGetValue(itemDefId, out var list)) return 0;
        int total = 0;
        foreach (var l in list) if (l.Qty > 0) total += l.Qty;
        return total;
    }

    public int? BestAsk(int itemDefId)
    {
        if (!SellListingsByItem.TryGetValue(itemDefId, out var list)) return null;
        int? best = null;
        foreach (var l in list)
        {
            if (l.Qty <= 0) continue;
            if (best is null || l.AskPrice < best) best = l.AskPrice;
        }
        return best;
    }

    /// <summary>Append a new listing to its item's bucket (creating the bucket if needed).</summary>
    public void AddListing(Listing l)
    {
        if (!SellListingsByItem.TryGetValue(l.ItemDefId, out var bucket))
        {
            bucket = new List<Listing>();
            SellListingsByItem[l.ItemDefId] = bucket;
        }
        bucket.Add(l);
    }

    /// <summary>Remove all zero-qty listings from one item's bucket. Cheaper than scanning every
    /// listing at the settlement.</summary>
    public void RemoveEmpty(int itemDefId)
    {
        if (!SellListingsByItem.TryGetValue(itemDefId, out var list)) return;
        list.RemoveAll(l => l.Qty <= 0);
    }

    /// <summary>Remove a specific listing by id from its item bucket. Used for explicit cancels.
    /// Returns true if found and removed.</summary>
    public bool RemoveListing(Listing l)
    {
        if (!SellListingsByItem.TryGetValue(l.ItemDefId, out var list)) return false;
        return list.Remove(l);
    }

    /// <summary>Convenience: enumerate every listing across all item buckets. Allocates a
    /// SelectMany — DO NOT use in hot paths. Reserved for snapshots, UI counts, save/load.</summary>
    [JsonIgnore]
    public IEnumerable<Listing> AllListings => SellListingsByItem.Values.SelectMany(l => l);

    /// <summary>Convenience: total listing count across all item buckets. Cheap O(buckets).</summary>
    [JsonIgnore]
    public int TotalListingCount
    {
        get
        {
            int n = 0;
            foreach (var list in SellListingsByItem.Values) n += list.Count;
            return n;
        }
    }

    public PriceQuote GetOrInit(int itemDefId, int basePrice)
    {
        if (Quotes.TryGetValue(itemDefId, out var q))
        {
            // Defensive: older saves may have RollingAvgPrice = 0; seed it from BasePrice.
            if (q.RollingAvgPrice <= 0) q.RollingAvgPrice = basePrice;
            return q;
        }
        q = new PriceQuote { CurrentPrice = basePrice, RollingAvgPrice = basePrice };
        Quotes[itemDefId] = q;
        return q;
    }
}
