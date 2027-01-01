using HearthSearch.Indexing.Lucene;
using HearthSearch.Search;
using Lucene.Net.Analysis;
using Lucene.Net.Search;

namespace HearthSearch.Api;

public sealed class LuceneSearcherSource(LuceneIndex index) : ISearcherSource
{
    public Analyzer Analyzer => index.Analyzer;

    public TResult Search<TResult>(Func<IndexSearcher, long, TResult> query, CancellationToken cancellationToken) =>
        index.Search(query, cancellationToken);
}
