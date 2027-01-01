using HearthSearch.Core.Configuration;
using HearthSearch.Indexing.Lucene;
using HearthSearch.Search;
using Lucene.Net.Analysis;
using Lucene.Net.Search;
using Lucene.Net.Index;
using Lucene.Net.Store;
using Directory = System.IO.Directory;

namespace HearthSearch.Api;

// Only the index worker writes. Queries pin the selected generation before leaving the lock.
public sealed class LuceneSearcherSource : ISearcherSource, IDisposable
{
    private sealed class Slot(LuceneIndex index)
    {
        public readonly LuceneIndex Index = index;
        public int Readers;
    }

    private readonly object gate = new();
    private readonly string root;
    private readonly FileStream ownership;
    private Slot active;
    private bool disposed;
    private string Pointer => Path.Combine(root, "CURRENT");
    public string RequestPath => Path.Combine(root, "REBUILD");
    public string Name { get; private set; }
    public LuceneIndex Current => active.Index;
    public Analyzer Analyzer { get; } = IndexSchema.CreateAnalyzer();

    public LuceneSearcherSource(IndexingOptions options)
    {
        root = Directory.CreateDirectory(options.Path).FullName;
        ownership = File.Open(Path.Combine(root, "generation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            Name = File.Exists(Pointer) ? File.ReadAllText(Pointer) : "original";
            if (Name != "original" && !Guid.TryParseExact(Name, "N", out _))
                throw new InvalidDataException("Invalid index generation pointer.");
            var path = Name == "original" ? root : Path.Combine(root, Name);
            // Persist recovery intent before opening Lucene, which creates an empty commit on first use.
            using var disk = FSDirectory.Open(Directory.CreateDirectory(path));
            if (!File.Exists(Pointer) || !DirectoryReader.IndexExists(disk))
                File.WriteAllText(RequestPath, "");
            active = new Slot(new LuceneIndex(new IndexingOptions { Path = path }));
        }
        catch
        {
            ownership.Dispose();
            Analyzer.Dispose();
            throw;
        }
    }

    public TResult Search<TResult>(Func<IndexSearcher, long, TResult> query, CancellationToken cancellationToken)
    {
        Slot slot;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            slot = active;
            slot.Readers++;
        }
        try
        {
            return slot.Index.Search(query, cancellationToken);
        }
        finally
        {
            lock (gate)
            {
                if (--slot.Readers == 0)
                    Monitor.PulseAll(gate);
            }
        }
    }

    public async Task ReplaceAsync(Func<LuceneIndex, Task> populate, CancellationToken token)
    {
        var name = Guid.NewGuid().ToString("N");
        var path = Path.Combine(root, name);
        var next = new Slot(new LuceneIndex(new IndexingOptions { Path = path }));
        try
        {
            await populate(next.Index);
            next.Index.Commit(token);
            next.Index.Refresh(token);
            await File.WriteAllTextAsync(Pointer + ".tmp", name, token);
            token.ThrowIfCancellationRequested();
            File.Move(Pointer + ".tmp", Pointer, true);
        }
        catch
        {
            next.Index.Dispose();
            Directory.Delete(path, true);
            throw;
        }

        var previous = Name;
        Slot old;
        lock (gate)
        {
            old = active;
            active = next;
            Name = name;
            while (old.Readers != 0)
                Monitor.Wait(gate);
        }
        old.Index.Dispose();
        File.Delete(RequestPath);
        if (previous != "original")
            Directory.Delete(Path.Combine(root, previous), true);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            while (active.Readers != 0)
                Monitor.Wait(gate);
            Current.Dispose();
            Analyzer.Dispose();
            ownership.Dispose();
        }
    }
}
