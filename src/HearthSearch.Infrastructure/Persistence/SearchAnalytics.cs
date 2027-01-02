using System.Data.Common;
using HearthSearch.Core.Configuration;

namespace HearthSearch.Infrastructure.Persistence;

/// <param name="Day">UTC day, or null for the total of a period.</param>
/// <param name="AverageMs">Mean latency, or null when nothing was recorded.</param>
/// <param name="MedianUpToMs">Upper limit of the latency band holding the median, or null above the highest limit.</param>
/// <param name="SlowestUpToMs">Upper limit of the latency band holding the 95th percentile, or null above the highest limit.</param>
public sealed record SearchActivity(DateOnly? Day, long Searches, long ZeroResults, double? AverageMs,
    int? MedianUpToMs, int? SlowestUpToMs, long TopClicks, long OtherClicks);

public sealed record SearchActivityReport(SearchActivity Total, IReadOnlyList<SearchActivity> Days);

/// <summary>
/// Keeps daily totals of searches. Callers can only supply counts and durations, so queries, addresses
/// and visitor details cannot reach storage.
/// </summary>
public sealed class SearchAnalytics(DatabaseOptions database, BrowserOptions options, TimeProvider clock) : IAsyncDisposable
{
    private const int Searches = 0, ZeroResults = 1, LatencyMicroseconds = 2, TopClicks = 3, OtherClicks = 4, Bands = 5;
    internal static readonly int[] LatencyLimits = [10, 25, 50, 100, 250, 500, 1000, 2500, 10000];

    private static readonly string[] Measures =
        ["searches", "zero_results", "latency_us", "clicks_top3", "clicks_other",
            .. LatencyLimits.Select(limit => "latency_up_to_" + limit), "latency_above"];

    private readonly DatabaseWorkerQueue queue = new(1, database.QueueCapacity);
    private readonly SemaphoreSlim gate = new(1);
    private readonly Lock sync = new();
    private Dictionary<int, long[]> pending = [];
    private int expired;

    private int Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime).DayNumber;

    private int FirstRetained => Today - options.AnalyticsRetentionDays + 1;

    public void RecordSearch(double elapsedMs, bool empty)
    {
        if (!options.SearchAnalytics) return;
        int band = 0;
        while (band < LatencyLimits.Length && elapsedMs > LatencyLimits[band]) band++;
        lock (sync)
        {
            var counts = Current();
            counts[Searches]++;
            if (empty) counts[ZeroResults]++;
            counts[LatencyMicroseconds] += (long)(elapsedMs * 1000);
            counts[Bands + band]++;
        }
    }

    public void RecordClick(bool top)
    {
        if (!options.SearchAnalytics) return;
        lock (sync) Current()[top ? TopClicks : OtherClicks]++;
    }

    private long[] Current()
    {
        int today = Today;
        if (!pending.TryGetValue(today, out var counts))
            pending[today] = counts = new long[Measures.Length];
        return counts;
    }

    /// <summary>Saves pending totals and removes expired days.</summary>
    public async Task FlushAsync(CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try { await SaveAsync(token).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    public async Task<SearchActivityReport> ReadAsync(int days, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await SaveAsync(token).ConfigureAwait(false);
            int first = Math.Max(Today - days + 1, FirstRetained);
            var stored = await queue.ExecuteAsync(() => DatabaseTransaction.Read(database.Path, connection =>
            {
                using var command = DatabaseConnection.Command(connection,
                    "SELECT day, measure, value FROM search_analytics WHERE day >= $first", ("$first", first));
                using var reader = command.ExecuteReader();
                var found = new SortedDictionary<int, long[]>();
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    int measure = Array.IndexOf(Measures, reader.GetString(1));
                    if (measure < 0) continue;
                    int day = (int)reader.GetInt64(0);
                    if (!found.TryGetValue(day, out var counts)) found[day] = counts = new long[Measures.Length];
                    counts[measure] = reader.GetInt64(2);
                }
                return found;
            }, token), token).ConfigureAwait(false);

            var total = new long[Measures.Length];
            foreach (var counts in stored.Values) Add(total, counts);
            return new(Summarise(null, total), stored.Reverse()
                .Select(day => Summarise(DateOnly.FromDayNumber(day.Key), day.Value)).ToArray());
        }
        finally { gate.Release(); }
    }

    public async Task DeleteAsync(CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (sync) pending = [];
            await queue.ExecuteAsync(() => DatabaseTransaction.Write(database.Path, connection =>
            {
                DatabaseConnection.Execute(connection, "DELETE FROM search_analytics");
                return true;
            }, token), token).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private async Task SaveAsync(CancellationToken token)
    {
        int first = FirstRetained;
        Dictionary<int, long[]> batch;
        lock (sync)
        {
            if (pending.Count == 0 && expired == first) return;
            (batch, pending) = (pending, []);
        }
        try
        {
            await queue.ExecuteAsync(() => DatabaseTransaction.Write(database.Path, connection =>
            {
                DatabaseConnection.Execute(connection, "DELETE FROM search_analytics WHERE day < $first", ("$first", first));
                foreach (var (day, counts) in batch)
                    for (int i = 0; i < counts.Length; i++)
                    {
                        if (counts[i] == 0 || day < first) continue;
                        token.ThrowIfCancellationRequested();
                        DatabaseConnection.Execute(connection, """
                            INSERT INTO search_analytics(day, measure, value) VALUES ($day, $measure, $value)
                            ON CONFLICT(day, measure) DO UPDATE SET value = value + excluded.value
                            """, ("$day", day), ("$measure", Measures[i]), ("$value", counts[i]));
                    }
                return true;
            }, token), token).ConfigureAwait(false);
            expired = first;
        }
        catch
        {
            // The transaction did not commit, so keep the totals for the next attempt.
            lock (sync)
                foreach (var (day, counts) in batch)
                    if (day < first) continue;
                    else if (pending.TryGetValue(day, out var newer)) Add(newer, counts);
                    else pending[day] = counts;
            throw;
        }
    }

    private static void Add(long[] target, long[] counts)
    {
        for (int i = 0; i < target.Length; i++) target[i] += counts[i];
    }

    private static SearchActivity Summarise(DateOnly? day, long[] counts)
    {
        long searches = counts[Searches];
        return new(day, searches, counts[ZeroResults],
            searches == 0 ? null : counts[LatencyMicroseconds] / 1000d / searches,
            Limit(0.5), Limit(0.95), counts[TopClicks], counts[OtherClicks]);

        int? Limit(double share)
        {
            long seen = 0;
            for (int i = 0; i < LatencyLimits.Length; i++)
                if ((seen += counts[Bands + i]) >= searches * share && searches > 0) return LatencyLimits[i];
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await queue.DisposeAsync().ConfigureAwait(false);
        gate.Dispose();
    }
}
