namespace HearthSearch.Search;

// Recent successful queries, kept in memory and separated by privacy scope.
internal sealed class QueryHistory
{
    private const int MaximumScopes = 1000;
    private const int MaximumQueriesPerScope = 50;

    private readonly Lock gate = new();
    private readonly LeastRecentlyUsedCache<string, List<string>> scopes = new(MaximumScopes);

    public void Record(string scope, string query)
    {
        lock (gate)
        {
            if (!scopes.TryGet(scope, out var queries))
            {
                queries = [];
                scopes.Set(scope, queries);
            }

            queries.Remove(query);
            queries.Insert(0, query);
            if (queries.Count > MaximumQueriesPerScope)
                queries.RemoveAt(queries.Count - 1);
        }
    }

    /// <summary>Returns matching queries with the most recent first.</summary>
    public IReadOnlyList<string> Find(string? scope, string prefix)
    {
        if (scope is null)
            return [];
        lock (gate)
        {
            return scopes.TryGet(scope, out var queries)
                ? queries.Where(query => query.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray()
                : [];
        }
    }
}
