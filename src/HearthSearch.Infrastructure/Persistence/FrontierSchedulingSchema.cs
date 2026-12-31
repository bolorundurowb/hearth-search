namespace HearthSearch.Infrastructure.Persistence;

internal static class FrontierSchedulingSchema
{
    internal static readonly string[] Statements =
    [
        "CREATE INDEX frontier_host ON crawl_frontier(status, host, priority DESC, due_at)",
        "ALTER TABLE crawl_jobs ADD COLUMN accepted_urls INTEGER NOT NULL DEFAULT 0"
    ];
}
