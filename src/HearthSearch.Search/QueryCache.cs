using System.Diagnostics.CodeAnalysis;
using HearthSearch.Core.Search;

namespace HearthSearch.Search;

internal sealed record QueryCacheKey(
    string Query, SearchType Type, int Page, bool SafeSearch, string? Language, string? PrivacyScope, string Source, SearchFilters? Filters = null);

// Holds responses for the newest index generation only. Older responses are dropped as soon as
// a newer generation is seen, so they cannot occupy capacity until they expire.
internal sealed class QueryCache(int capacity, TimeSpan duration, TimeProvider timeProvider)
{
    private readonly Lock gate = new();
    private readonly LeastRecentlyUsedCache<QueryCacheKey, (SearchResponse Response, long StoredAt)> responses = new(capacity);
    private long currentGeneration;

    public bool TryGet(long generation, QueryCacheKey key, [NotNullWhen(true)] out SearchResponse? response)
    {
        lock (gate)
        {
            response = null;
            if (!IsCurrent(generation) || !responses.TryGet(key, out var entry))
                return false;
            if (timeProvider.GetElapsedTime(entry.StoredAt) >= duration)
            {
                responses.Remove(key);
                return false;
            }

            response = entry.Response;
            return true;
        }
    }

    public void Set(long generation, QueryCacheKey key, SearchResponse response)
    {
        lock (gate)
        {
            if (IsCurrent(generation))
                responses.Set(key, (response, timeProvider.GetTimestamp()));
        }
    }

    private bool IsCurrent(long generation)
    {
        if (generation > currentGeneration)
        {
            responses.Clear();
            currentGeneration = generation;
        }

        return generation == currentGeneration;
    }
}
