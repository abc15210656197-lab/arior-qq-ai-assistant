namespace QqAiAssistant.SourceProbe;

/// <summary>Bounded LRU state; repeated updates do not accumulate stale queue nodes.</summary>
internal sealed class BoundedTraceMap<TKey, TValue>(int capacity) where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _entries = [];
    private readonly LinkedList<(TKey Key, TValue Value)> _order = [];

    public long Evictions { get; private set; }
    public int Count => _entries.Count;

    public void Set(TKey key, TValue value)
    {
        if (_entries.TryGetValue(key, out var existing))
        {
            existing.Value = (key, value);
            _order.Remove(existing);
            _order.AddLast(existing);
            return;
        }
        if (_entries.Count == capacity)
        {
            var oldest = _order.First!;
            _entries.Remove(oldest.Value.Key);
            _order.RemoveFirst();
            Evictions++;
        }
        _entries.Add(key, _order.AddLast((key, value)));
    }

    public bool TryGet(TKey key, out TValue value)
    {
        if (!_entries.TryGetValue(key, out var entry))
        {
            value = default!;
            return false;
        }
        _order.Remove(entry);
        _order.AddLast(entry);
        value = entry.Value.Value;
        return true;
    }

    public void Remove(TKey key)
    {
        if (_entries.Remove(key, out var node)) _order.Remove(node);
    }
}
