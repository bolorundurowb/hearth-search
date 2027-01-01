using Lucene.Net.Analysis;
using Lucene.Net.Search;

namespace HearthSearch.Search;

/// <summary>Gives the query pipeline access to the index without depending on the Indexing module.</summary>
public interface ISearcherSource
{
    /// <summary>The analyzer used to write the index, so that query terms match indexed terms.</summary>
    Analyzer Analyzer { get; }

    /// <summary>
    /// Runs a query against one index snapshot and its generation. Generations increase as snapshots are published.
    /// The searcher must not be retained after the callback returns.
    /// </summary>
    TResult Search<TResult>(Func<IndexSearcher, long, TResult> query, CancellationToken cancellationToken);
}
