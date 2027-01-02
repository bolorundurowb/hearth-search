using Lucene.Net.Index;
using Lucene.Net.Util;

namespace HearthSearch.Search;

// Serves completions until the first suggestion index is ready. It reads only the first matches in alphabetical
// order, so it can miss frequent words when many share the prefix.
internal static class VocabularyScan
{
    private const int MaximumTermsPerField = 500;

    public static IEnumerable<string> Complete(IndexReader reader, IReadOnlyList<string> fields, string prefix)
    {
        var documents = new Dictionary<string, int>(StringComparer.Ordinal);
        var prefixBytes = new BytesRef(prefix);
        foreach (string field in fields)
        {
            var terms = MultiFields.GetTerms(reader, field)?.GetEnumerator();
            if (terms is null || terms.SeekCeil(prefixBytes) == TermsEnum.SeekStatus.END)
                continue;

            int scanned = 0;
            do
            {
                if (!StringHelper.StartsWith(terms.Term, prefixBytes))
                    break;
                string term = terms.Term.Utf8ToString();
                documents[term] = documents.GetValueOrDefault(term) + terms.DocFreq;
            }
            while (++scanned < MaximumTermsPerField && terms.MoveNext());
        }

        return documents
            .OrderByDescending(term => term.Value)
            .ThenBy(term => term.Key, StringComparer.Ordinal)
            .Select(term => term.Key);
    }
}
