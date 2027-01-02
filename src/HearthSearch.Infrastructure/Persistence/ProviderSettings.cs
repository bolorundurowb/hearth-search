using HearthSearch.Core.Configuration;

namespace HearthSearch.Infrastructure.Persistence;

public sealed record ProviderState(Engine Engine, bool Enabled, string Revision);

// A single writer publishes a new snapshot only after Turso commits. Searches never wait on database I/O.
public sealed class ProviderSettings(DatabaseOptions database, BrowserOptions browser) : IAsyncDisposable
{
    private readonly DatabaseWorkerQueue worker = new(1, database.QueueCapacity);
    private volatile ProviderState[] current = [];
    public IReadOnlyList<ProviderState> Current => current;

    public Task LoadAsync(CancellationToken token) => worker.ExecuteAsync(() =>
    {
        if (!browser.AllowForwarding) return false;
        current = DatabaseTransaction.Read(database.Path, connection =>
        {
            var providers = new List<ProviderState>();
            foreach (var engine in browser.Engines)
            {
                token.ThrowIfCancellationRequested();
                using var command = DatabaseConnection.Command(connection,
                    "SELECT enabled, revision FROM provider_settings WHERE name = $name", ("$name", engine.Name));
                using var row = command.ExecuteReader();
                providers.Add(row.Read() ? new(engine, row.GetInt32(0) != 0, row.GetString(1)) : new(engine, true, ""));
            }
            return providers.ToArray();
        }, token);
        return true;
    }, token);

    public Task<bool> SetAsync(string name, bool enabled, CancellationToken token) => worker.ExecuteAsync(() =>
    {
        var snapshot = current;
        int index = Array.FindIndex(snapshot, p => p.Engine.Name == name);
        if (index < 0) return false;
        if (snapshot[index].Enabled == enabled) return true;
        var next = snapshot.ToArray();
        var revision = Guid.NewGuid().ToString("N");
        next[index] = snapshot[index] with { Enabled = enabled, Revision = revision };
        DatabaseTransaction.Write(database.Path, connection =>
        {
            DatabaseConnection.Execute(connection, """
                INSERT INTO provider_settings(name, enabled, revision) VALUES ($name, $enabled, $revision)
                ON CONFLICT(name) DO UPDATE SET enabled = excluded.enabled, revision = excluded.revision
                """, ("$name", name), ("$enabled", enabled ? 1 : 0), ("$revision", revision));
            return true;
        }, token);
        current = next;
        return true;
    }, token);

    public ValueTask DisposeAsync() => worker.DisposeAsync();
}
