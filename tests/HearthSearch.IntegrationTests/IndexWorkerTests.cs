using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Persistence;
using HearthSearch.Indexing.Lucene;
using HearthSearch.Infrastructure.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace HearthSearch.IntegrationTests;

public sealed class IndexWorkerTests
{
    [Fact]
    public async Task ReplaysCommittedChangesSkipsStaleDeleteAndAcknowledgesAfterRefresh()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var database = new DatabaseOptions { Path = Path.Combine(directory.FullName, "test.db") };
            SchemaMigrator.Migrate(database.Path, token);
            var options = new IndexingOptions
            {
                Path = Path.Combine(directory.FullName, "index"),
                RefreshInterval = TimeSpan.FromMilliseconds(50),
                CommitInterval = TimeSpan.FromSeconds(30)
            };
            var storage = new DocumentStorage(database.Path);
            var doc = new StoredDocument("one", "https://a.test/", "a.test", "title", "body", "hash", 3, 1, 1);
            storage.Upsert(doc, token);
            await using var outbox = new IndexOutbox(database);
            using (var first = new LuceneIndex(options))
            {
                first.Upsert(Assert.Single((await outbox.ReadAsync(token)).Changes).Document!, token);
                first.Commit(token);
            }
            using var connection = DatabaseConnection.Open(database.Path);
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO index_changes(document_id,document_version,operation) VALUES ('one',2,'delete')";
            command.ExecuteNonQuery();
            using var index = new LuceneIndex(options);
            using var worker = new IndexWorker(outbox, index, Options.Create(options), TimeProvider.System,
                NullLogger<IndexWorker>.Instance);
            await worker.StartAsync(token);
            while (worker.Status.Pending != 2)
                await Task.Delay(20, token);
            await worker.StopAsync(token);
            Assert.Equal(1, worker.Status.Stale);
            Assert.Equal(1, index.Search(searcher => searcher.IndexReader.NumDocs, token));
            Assert.Empty((await outbox.ReadAsync(token)).Changes);
            command.CommandText = "INSERT INTO index_changes(document_id,document_version,operation) VALUES ('one',4,'delete')";
            command.ExecuteNonQuery();
            using var deletion = new IndexWorker(outbox, index, Options.Create(options), TimeProvider.System,
                NullLogger<IndexWorker>.Instance);
            await deletion.StartAsync(token);
            while (index.Search(searcher => searcher.IndexReader.NumDocs, token) != 0)
                await Task.Delay(20, token);
            Assert.Equal(1, (await outbox.ReadAsync(token)).Pending);
            await deletion.StopAsync(token);
            Assert.Equal(3, deletion.Status.Checkpoint);
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
