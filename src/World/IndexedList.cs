namespace EconomySim.World;

/// <summary>
/// Append-only-style list with O(1) Add, O(1) Remove, and O(N) iteration. Backed by a List + a
/// side Dictionary mapping each item to its current index in the list. Removal swaps the item
/// with the last entry and pops, then updates the moved item's index — no linear scan.
///
/// Use this for indices that must support frequent additions, removals, and full-iteration but
/// not random-access. With ~67k living characters and ~1000 deaths/year at carrying capacity,
/// this turns the per-death cost from O(list size) ≈ 10000 comparisons down to ~3 ops.
/// </summary>
/// <typeparam name="T">Reference type (uses reference equality via the dictionary).</typeparam>
public sealed class IndexedList<T> where T : class
{
    private readonly List<T> _items;
    private readonly Dictionary<T, int> _positions;

    public IndexedList(int capacity = 16)
    {
        _items = new List<T>(capacity);
        _positions = new Dictionary<T, int>(capacity);
    }

    public int Count => _items.Count;
    public IReadOnlyList<T> Items => _items;

    public bool Add(T item)
    {
        if (_positions.ContainsKey(item)) return false;
        _positions[item] = _items.Count;
        _items.Add(item);
        return true;
    }

    public bool Remove(T item)
    {
        if (!_positions.TryGetValue(item, out int idx)) return false;
        int last = _items.Count - 1;
        if (idx != last)
        {
            var moved = _items[last];
            _items[idx] = moved;
            _positions[moved] = idx;
        }
        _items.RemoveAt(last);
        _positions.Remove(item);
        return true;
    }

    public bool Contains(T item) => _positions.ContainsKey(item);

    public void Clear()
    {
        _items.Clear();
        _positions.Clear();
    }
}
