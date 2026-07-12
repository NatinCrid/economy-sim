namespace EconomySim.Economy;

public sealed class Inventory
{
    public Dictionary<int, int> Counts { get; set; } = new();
    public List<int> UniqueItemIds { get; set; } = new();

    // Per-instance lock for thread-safe mutations. Each clan has many Inventory instances
    // (one per tile they hold stock at), so contention is naturally split — concurrent writes
    // by different systems to the SAME inventory serialize through this lock, but writes to
    // DIFFERENT inventories run in parallel. Lock overhead per Add/TryRemove is ~50ns;
    // negligible vs the per-tick work. [JsonIgnore] keeps it out of save files.
    [System.Text.Json.Serialization.JsonIgnore]
    private readonly object _lock = new();

    public int Of(int itemDefId)
    {
        // Read can race with concurrent write; for an int dict-lookup, worst case is reading
        // a slightly-stale value. Callers that need consistency take the lock themselves.
        return Counts.TryGetValue(itemDefId, out var c) ? c : 0;
    }

    public void Add(int itemDefId, int qty)
    {
        if (qty <= 0) return;
        lock (_lock)
        {
            Counts[itemDefId] = (Counts.TryGetValue(itemDefId, out var c) ? c : 0) + qty;
        }
    }

    public bool TryRemove(int itemDefId, int qty)
    {
        if (qty <= 0) return true;
        lock (_lock)
        {
            int have = Counts.TryGetValue(itemDefId, out var c) ? c : 0;
            if (have < qty) return false;
            int remaining = have - qty;
            if (remaining == 0) Counts.Remove(itemDefId);
            else Counts[itemDefId] = remaining;
            return true;
        }
    }

    public int Total() => Counts.Values.Sum();
    public int UniqueCount() => UniqueItemIds.Count;

    public void AddUnique(int instanceId)
    {
        lock (_lock)
        {
            if (!UniqueItemIds.Contains(instanceId)) UniqueItemIds.Add(instanceId);
        }
    }

    public bool RemoveUnique(int instanceId)
    {
        lock (_lock) return UniqueItemIds.Remove(instanceId);
    }
}
