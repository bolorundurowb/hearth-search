using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;
using Lucene.Net.Analysis;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Search.Similarities;
using Lucene.Net.Store;
using Lucene.Net.Util;

namespace HearthSearch.Indexing.Lucene;

// One writer per directory. Searchers are acquired and released around a bounded synchronous query.
public sealed class LuceneIndex : IDisposable
{
    private const string SchemaKey = "hearth.schema";
    private const string AnalyzerKey = "hearth.analyzer";
    private readonly FSDirectory directory;
    private readonly Analyzer analyzer;
    private readonly IndexWriter writer;
    private readonly SearcherManager searchers;
    private readonly ReaderWriterLockSlim lifetime = new();
    private static long lastGeneration;
    private bool disposed;

    public Analyzer Analyzer => analyzer;

    public LuceneIndex(IndexingOptions options)
    {
        var errors = options.Validate().ToArray();
        if (errors.Length > 0)
            throw new ArgumentException(string.Join(" ", errors), nameof(options));

        // Lucene.NET tracks every clone of a memory-mapped input in a weak table. Each query adds clones, so
        // garbage collection pauses grew until they took 40% of elapsed time. Positional reads avoid this.
        directory = new NIOFSDirectory(new DirectoryInfo(options.Path));
        try
        {
            ValidateSchema();
            analyzer = IndexSchema.CreateAnalyzer();
            try
            {
                writer = new IndexWriter(directory, new IndexWriterConfig(LuceneVersion.LUCENE_48, analyzer)
                {
                    OpenMode = OpenMode.CREATE_OR_APPEND,
                    Similarity = new BM25Similarity()
                });
                try
                {
                    var metadata = new Dictionary<string, string>(writer.CommitData)
                    {
                        [SchemaKey] = IndexSchema.Version,
                        [AnalyzerKey] = IndexSchema.AnalyzerVersion
                    };
                    writer.SetCommitData(metadata);
                    if (!DirectoryReader.IndexExists(directory))
                        writer.Commit();
                    searchers = new SearcherManager(writer, true, new Bm25SearcherFactory());
                }
                catch
                {
                    writer.Rollback();
                    throw;
                }
            }
            catch
            {
                analyzer.Dispose();
                throw;
            }
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    public void Upsert(IndexedDocument document, CancellationToken cancellationToken = default) =>
        WithLifetime(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            writer.UpdateDocument(new Term(IndexSchema.Id, document.Id), IndexSchema.CreateDocument(document));
        });

    public void Delete(string id, CancellationToken cancellationToken = default) =>
        WithLifetime(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            writer.DeleteDocuments(new Term(IndexSchema.Id, id));
        });

    public long Generation => SegmentInfos.GetLastCommitGeneration(directory);

    public void Commit(CancellationToken cancellationToken = default) =>
        WithLifetime(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            writer.Commit();
        });

    public void Refresh(CancellationToken cancellationToken = default) =>
        WithLifetime(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            searchers.MaybeRefreshBlocking();
        });

    public TResult Search<TResult>(Func<IndexSearcher, TResult> query, CancellationToken cancellationToken = default) =>
        Search((searcher, _) => query(searcher), cancellationToken);

    // The generation identifies the reader snapshot. It increases whenever a refresh publishes changes
    // and is unique across index instances in this process, but it is not stable across restarts.
    public TResult Search<TResult>(Func<IndexSearcher, long, TResult> query, CancellationToken cancellationToken = default)
    {
        lifetime.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            var searcher = searchers.Acquire();
            try
            {
                return query(searcher, ((SnapshotSearcher)searcher).Generation);
            }
            finally
            {
                searchers.Release(searcher);
            }
        }
        finally
        {
            lifetime.ExitReadLock();
        }
    }

    private void WithLifetime(Action operation)
    {
        lifetime.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            operation();
        }
        finally
        {
            lifetime.ExitReadLock();
        }
    }

    private void ValidateSchema()
    {
        if (!DirectoryReader.IndexExists(directory))
            return;

        var metadata = DirectoryReader.ListCommits(directory).Last().UserData;
        if (!metadata.TryGetValue(SchemaKey, out var schema) || schema != IndexSchema.Version ||
            !metadata.TryGetValue(AnalyzerKey, out var analyzerVersion) || analyzerVersion != IndexSchema.AnalyzerVersion)
            throw new InvalidOperationException("Index schema or analyzer version is incompatible; rebuild from persistence.");
    }

    public void Dispose()
    {
        lifetime.EnterWriteLock();
        try
        {
            if (disposed)
                return;
            disposed = true;
            try
            {
                searchers.Dispose();
            }
            finally
            {
                try
                {
                    // Only explicitly committed index changes are durable.
                    writer.Rollback();
                }
                finally
                {
                    analyzer.Dispose();
                    directory.Dispose();
                }
            }
        }
        finally
        {
            lifetime.ExitWriteLock();
        }
    }

    private sealed class Bm25SearcherFactory : SearcherFactory
    {
        public override IndexSearcher NewSearcher(IndexReader reader) =>
            new SnapshotSearcher(reader) { Similarity = new BM25Similarity() };
    }

    private sealed class SnapshotSearcher(IndexReader reader) : IndexSearcher(reader)
    {
        public long Generation { get; } = Interlocked.Increment(ref lastGeneration);
    }
}
