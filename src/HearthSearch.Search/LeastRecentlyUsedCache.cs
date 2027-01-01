using System.Diagnostics.CodeAnalysis;

namespace HearthSearch.Search;

// Not thread-safe. Owners synchronise access.
internal sealed class LeastRecentlyUsedCache<TKey, TValue>(int capacity) where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> entries = [];
    private readonly LinkedList<(TKey Key, TValue Value)> usage = [];

    public bool TryGet(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        if (!entries.TryGetValue(key, out var node))
        {
            value = default;
            return false;
        }

        usage.Remove(node);
        usage.AddFirst(node);
        value = node.Value.Value;
        return true;
    }

    public void Set(TKey key, TValue value)
    {
        if (capacity == 0)
            return;
        Remove(key);
        if (entries.Count == capacity)
            Remove(usage.Last!.Value.Key);
        entries[key] = usage.AddFirst((key, value));
    }

    public void Remove(TKey key)
    {
        if (entries.Remove(key, out var node))
            usage.Remove(node);
    }

    public void Clear()
    {
        entries.Clear();
        usage.Clear();
    }
}
