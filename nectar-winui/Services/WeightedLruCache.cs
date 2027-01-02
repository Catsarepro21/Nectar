namespace Nectar.WinUI.Services;

/// <summary>Bound both count and estimated retained bytes. Owned by the UI thread.</summary>
internal sealed class WeightedLruCache<TKey, TValue>(int maxCount, long maxWeight, IEqualityComparer<TKey>? comparer = null)
    where TKey : notnull
{
    private readonly LinkedList<(TKey Key, TValue Value, long Weight)> _recency = new();
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value, long Weight)>> _entries = new(comparer);
    public int Count => _entries.Count;
    public long Weight { get; private set; }

    public bool TryGetValue(TKey key, out TValue value)
    {
        if (_entries.TryGetValue(key, out var node))
        {
            _recency.Remove(node);
            _recency.AddFirst(node);
            value = node.Value.Value;
            return true;
        }
        value = default!;
        return false;
    }

    public void Put(TKey key, TValue value, long weight)
    {
        if (_entries.TryGetValue(key, out var existing)) Remove(existing);
        if (weight < 0 || weight > maxWeight || maxCount <= 0) return;
        while (_recency.Last is { } oldest && (Count >= maxCount || Weight > maxWeight - weight))
            Remove(oldest);
        _entries.Add(key, _recency.AddFirst((key, value, weight)));
        Weight += weight;
    }

    private void Remove(LinkedListNode<(TKey Key, TValue Value, long Weight)> node)
    {
        _entries.Remove(node.Value.Key);
        _recency.Remove(node);
        Weight -= node.Value.Weight;
    }
}
