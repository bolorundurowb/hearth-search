using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Persistence;
using HearthSearch.Indexing.Lucene;
using HearthSearch.Infrastructure.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using OmniAssert;

namespace HearthSearch.IntegrationTests;

public sealed class IndexWorkerTests
{
    [Fact]
    public async Task ConfirmedRemovalSurvivesReplayAndRebuild()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var database = new DatabaseOptions { Path = Path.Combine(directory.FullName, "test.db") };
            SchemaMigrator.Migrate(database.Path, token);
            await using var storage = new AsyncDocumentStorage(database);
            var page = new StoredDocument("a", "https://a.test/", "a.test", "title", "body", "hash", 2, 1, 1);
            var target = page with { Id = "b", CanonicalUrl = "https://b.test/" };
            await storage.UpsertBatchAsync([page, target], token);
            using (var connection = DatabaseConnection.Open(database.Path))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    INSERT INTO links(source_document_id, destination_url, anchor_text)
                    VALUES ('a', 'https://b.test/', 'reference')
                    """;
                command.ExecuteNonQuery();
            }
            var summary = await storage.InspectAsync(page.CanonicalUrl, token);
            Ensure.Must(summary!.Version).Be(2L);
            Ensure.Must(await storage.RemoveAsync(page.CanonicalUrl, page.Id, 1, token)).BeFalse();
            Ensure.Must(await storage.RemoveAsync(page.CanonicalUrl, "other", 2, token)).BeFalse();
            Ensure.Must(await storage.RemoveAsync(page.CanonicalUrl, page.Id, 2, token)).BeTrue();
            Ensure.Must(await storage.RemoveAsync(page.CanonicalUrl, page.Id, 2, token)).BeFalse();
            Ensure.Must((object?)await storage.InspectAsync(page.CanonicalUrl, token)).BeNull();
            await using var outbox = new IndexOutbox(database);
            var changes = (await outbox.ReadAsync(token)).Changes;
            var deletion = changes.Single(change => !change.Stale && change.Id == "a");
            Ensure.Must((object?)deletion.Document).BeNull();
            Ensure.Must(changes.Single(change => !change.Stale && change.Id == "b").Document!.Version).Be(3L);
            await outbox.AcknowledgeAsync([.. changes.Select(change => change.Sequence)], token);
            var rebuilt = await outbox.ScanAsync("", await outbox.LastIdAsync(token), token);
            Ensure.Must(rebuilt.RequireSingle().Id).Be("b");
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task ReplayIncludesWritesBehindScanCursorAndStopsAtWatermark()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var database = new DatabaseOptions { Path = Path.Combine(directory.FullName, "test.db"), BatchSize = 1 };
            SchemaMigrator.Migrate(database.Path, token);
            var storage = new DocumentStorage(database.Path);
            var doc = new StoredDocument("b", "https://b.test/", "b.test", "title", "body", "hash", 1, 1, 1);
            storage.Upsert(doc, token);
            await using var outbox = new IndexOutbox(database);
            await outbox.AcknowledgeAsync([.. (await outbox.ReadAsync(token)).Changes.Select(change => change.Sequence)], token);
            var last = await outbox.LastIdAsync(token);
            var scanned = (await outbox.ScanAsync("", last, token)).RequireSingle();
            storage.Upsert(doc with { Version = 2, Title = "changed" }, token);
            storage.Upsert(doc with { Id = "a", CanonicalUrl = "https://a.test/" }, token);
            Ensure.Must(await outbox.ScanAsync(scanned.Id, last, token)).BeEmpty();
            var through = await outbox.WatermarkAsync(token);
            storage.Upsert(doc with { Id = "c", CanonicalUrl = "https://c.test/" }, token);
            var update = ((await outbox.ReadAsync(token, 0, through)).Changes).RequireSingle();
            Ensure.Must(update.Document!.Title).Be("changed");
            var insert = ((await outbox.ReadAsync(token, update.Sequence, through)).Changes).RequireSingle();
            Ensure.Must(insert.Id).Be("a");
            Ensure.Must((await outbox.ReadAsync(token, insert.Sequence, through)).Changes).BeEmpty();
            Ensure.Must(((await outbox.ReadAsync(token, through)).Changes).RequireSingle().Id).Be("c");
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task RebuildKeepsReadersAliveAndRestoresAcknowledgedDocumentsAfterLoss()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var database = new DatabaseOptions { Path = Path.Combine(directory.FullName, "test.db"), BatchSize = 1 };
            SchemaMigrator.Migrate(database.Path, token);
            var options = new IndexingOptions
            {
                Path = Path.Combine(directory.FullName, "index"),
                CommitInterval = TimeSpan.FromMilliseconds(50)
            };
            var storage = new DocumentStorage(database.Path);
            var doc = new StoredDocument("a", "https://a.test/", "a.test", "title", "body", "hash", 3, 1, 1);
            storage.Upsert(doc, token);
            storage.Upsert(doc with { Id = "b", CanonicalUrl = "https://b.test/" }, token);
            storage.Upsert(doc with { Id = "c", CanonicalUrl = "https://c.test/" }, token);
            using (var connection = DatabaseConnection.Open(database.Path))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    INSERT INTO index_changes(document_id,document_version,operation)
                    VALUES ('a',2,'upsert'), ('b',4,'delete')
                    """;
                command.ExecuteNonQuery();
            }

            await using var outbox = new IndexOutbox(database);
            IndexWorker Worker(LuceneSearcherSource source) => new(outbox, source, Options.Create(options),
                TimeProvider.System, NullLogger<IndexWorker>.Instance);

            string name;
            using (var source = new LuceneSearcherSource(options))
            using (var worker = Worker(source))
            using (var release = new ManualResetEventSlim())
            {
                var original = ((await outbox.ReadAsync(token)).Changes).RequireSingle().Document!;
                source.Current.Upsert(original, token);
                source.Current.Refresh(token);
                var acquired = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                var held = Task.Run(() => source.Search((reader, generation) =>
                {
                    acquired.SetResult(generation);
                    release.Wait(token);
                    return reader.IndexReader.NumDocs;
                }, token), token);
                var before = await acquired.Task.WaitAsync(token);
                await worker.StartAsync(token);
                try
                {
                    while (source.Search((_, generation) => generation, token) == before)
                        await Task.Delay(10, token);
                    Ensure.Must(source.Search((reader, _) => reader.IndexReader.NumDocs, token)).Be(2);
                    Ensure.Must((await outbox.ReadAsync(token)).Pending).Be(5);
                }
                finally
                {
                    release.Set();
                }
                Ensure.Must(await held).Be(1);
                while (worker.Status.Checkpoint != 5)
                    await Task.Delay(20, token);
                await worker.StopAsync(token);
                Ensure.Must(worker.Status.Stale).Be(2);
                Ensure.Must(worker.Status.Scanned).Be(2);
                name = source.Name;
                using var cancelled = new CancellationTokenSource();
                await Ensure.ThrowsAsync<OperationCanceledException>(() => source.ReplaceAsync(_ =>
                {
                    cancelled.Cancel();
                    return Task.CompletedTask;
                }, cancelled.Token));
                Ensure.Must(source.Name).Be(name);
            }

            using (var reopened = new LuceneSearcherSource(options))
            {
                Ensure.Must(reopened.Name).Be(name);
                Ensure.Must(reopened.Current.Search(reader => reader.IndexReader.NumDocs, token)).Be(2);
            }
            Directory.Move(Path.Combine(options.Path, name), options.Path + "-lost");
            using var recovered = new LuceneSearcherSource(options);
            using var recovery = Worker(recovered);
            await recovery.StartAsync(token);
            while (recovery.Status.Checkpoint != 5)
                await Task.Delay(20, token);
            await recovery.StopAsync(token);
            Ensure.Must(!Equals(name, recovered.Name)).BeTrue();
            Ensure.Must(recovered.Current.Search(reader => reader.IndexReader.NumDocs, token)).Be(2);
            Ensure.Must(recovery.Status.Pending).Be(0);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task ChangesBecomeSearchableBetweenCommitsAndTheLimitForcesACommit()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var database = new DatabaseOptions { Path = Path.Combine(directory.FullName, "test.db"), BatchSize = 1 };
            SchemaMigrator.Migrate(database.Path, token);
            var options = new IndexingOptions
            {
                Path = Path.Combine(directory.FullName, "index"),
                RefreshInterval = TimeSpan.FromMilliseconds(50),
                CommitInterval = TimeSpan.FromHours(1),
                MaximumUncommittedChanges = 3
            };
            var storage = new DocumentStorage(database.Path);
            void Store(string id) => storage.Upsert(
                new StoredDocument(id, $"https://{id}.test/", $"{id}.test", "title", "body", "hash", 1, 1, 1), token);
            await using var outbox = new IndexOutbox(database);
            using var source = new LuceneSearcherSource(options);
            using var worker = new IndexWorker(outbox, source, Options.Create(options), TimeProvider.System,
                NullLogger<IndexWorker>.Instance);
            async Task Searchable(int expected)
            {
                while (source.Current.Search(searcher => searcher.IndexReader.NumDocs, token) != expected)
                    await Task.Delay(20, token);
            }

            Store("a");
            await worker.StartAsync(token);
            // The first start builds the index and acknowledges what it replayed.
            while (worker.Status.Checkpoint != 1)
                await Task.Delay(20, token);
            Store("b");
            await Searchable(2);
            Store("c");
            await Searchable(3);
            Ensure.Must((await outbox.ReadAsync(token)).Pending).Be(2);

            Store("d");
            while (worker.Status.Checkpoint != 4)
                await Task.Delay(20, token);
            Ensure.Must((await outbox.ReadAsync(token)).Pending).Be(0);
            await worker.StopAsync(token);
            Ensure.Must(worker.Status.Failures).Be(0);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task ReplaysCommittedChangesSkipsStaleDeleteAndAcknowledgesAfterRefresh()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        // Run the commit in a separate process so no finally block can dispose the writer or acknowledge.
        if (Environment.GetEnvironmentVariable("HEARTH_TEST_CRASH_DIRECTORY") is { } root)
        {
            var path = Path.Combine(root, "index");
            var name = File.ReadAllText(Path.Combine(path, "CURRENT"));
            using var writer = new LuceneIndex(new IndexingOptions { Path = Path.Combine(path, name) });
            await using var pending = new IndexOutbox(new DatabaseOptions { Path = Path.Combine(root, "test.db") });
            writer.Upsert(((await pending.ReadAsync(token)).Changes).RequireSingle().Document!, token);
            writer.Commit(token);
            Environment.Exit(42);
        }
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
            var generation = Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(options.Path);
            File.WriteAllText(Path.Combine(options.Path, "CURRENT"), generation);
            var start = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList =
                {
                    typeof(IndexWorkerTests).Assembly.Location, "-method",
                    $"{typeof(IndexWorkerTests).FullName}.{nameof(ReplaysCommittedChangesSkipsStaleDeleteAndAcknowledgesAfterRefresh)}"
                },
                Environment = { ["HEARTH_TEST_CRASH_DIRECTORY"] = directory.FullName }
            };
            using var child = System.Diagnostics.Process.Start(start)!;
            await child.WaitForExitAsync(token);
            Ensure.Must(child.ExitCode).Be(42);
            using var connection = DatabaseConnection.Open(database.Path);
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO index_changes(document_id,document_version,operation) VALUES ('one',2,'delete')";
            command.ExecuteNonQuery();
            using var source = new LuceneSearcherSource(options);
            Ensure.Must(source.Current.Search(reader => reader.IndexReader.NumDocs, token)).Be(1);
            using var worker = new IndexWorker(outbox, source, Options.Create(options), TimeProvider.System,
                NullLogger<IndexWorker>.Instance);
            await worker.StartAsync(token);
            while (worker.Status.Pending != 2)
                await Task.Delay(20, token);
            await worker.StopAsync(token);
            Ensure.Must(source.Name).Be(generation);
            Ensure.Must(worker.Status.Stale).Be(1);
            Ensure.Must(source.Current.Search(searcher => searcher.IndexReader.NumDocs, token)).Be(1);
            Ensure.Must((await outbox.ReadAsync(token)).Changes).BeEmpty();
            command.CommandText = "INSERT INTO index_changes(document_id,document_version,operation) VALUES ('one',4,'delete')";
            command.ExecuteNonQuery();
            using var deletion = new IndexWorker(outbox, source, Options.Create(options), TimeProvider.System,
                NullLogger<IndexWorker>.Instance);
            await deletion.StartAsync(token);
            while (source.Current.Search(searcher => searcher.IndexReader.NumDocs, token) != 0)
                await Task.Delay(20, token);
            Ensure.Must((await outbox.ReadAsync(token)).Pending).Be(1);
            await deletion.StopAsync(token);
            Ensure.Must(deletion.Status.Checkpoint).Be(3);
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
