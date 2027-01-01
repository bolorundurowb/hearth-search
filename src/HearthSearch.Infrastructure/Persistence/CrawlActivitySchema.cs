namespace HearthSearch.Infrastructure.Persistence;

internal static class CrawlActivitySchema
{
    internal static readonly string[] Statements =
    [
        """
        CREATE TABLE crawl_activity (
            job_id TEXT PRIMARY KEY, site TEXT NOT NULL, started INTEGER NOT NULL,
            visits INTEGER NOT NULL DEFAULT 0, last_visit INTEGER, first_document TEXT
        )
        """,
        "CREATE INDEX activity_site ON crawl_activity(site, started)",
        """
        CREATE TABLE crawl_failures (
            id INTEGER PRIMARY KEY, job_id TEXT NOT NULL, host TEXT NOT NULL,
            reason TEXT NOT NULL, occurred INTEGER NOT NULL
        )
        """,
        "CREATE INDEX failures_job ON crawl_failures(job_id, id)"
    ];
}
