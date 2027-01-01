using HearthSearch.Core.Indexing;
using Lucene.Net.Analysis;
using Lucene.Net.Analysis.TokenAttributes;

namespace HearthSearch.Search;

internal readonly record struct TextToken(string Term, int Start, int End);

internal static class TextAnalysis
{
    // Every text field uses the same analysis, so the body field stands for all of them.
    public static List<TextToken> Tokenize(Analyzer analyzer, string text)
    {
        var tokens = new List<TextToken>();
        using var stream = analyzer.GetTokenStream(IndexFields.Body, text);
        var term = stream.AddAttribute<ICharTermAttribute>();
        var offset = stream.AddAttribute<IOffsetAttribute>();
        stream.Reset();
        while (stream.IncrementToken())
            tokens.Add(new TextToken(term.ToString()!, offset.StartOffset, offset.EndOffset));
        stream.End();
        return tokens;
    }

    public static string[] Terms(Analyzer analyzer, string text) =>
        Tokenize(analyzer, text).Select(token => token.Term).ToArray();

    public static bool ContainsSequence(IReadOnlyList<string> terms, string[] sequence)
    {
        for (int start = 0; start <= terms.Count - sequence.Length; start++)
        {
            int matched = 0;
            while (matched < sequence.Length && terms[start + matched] == sequence[matched])
                matched++;
            if (matched == sequence.Length)
                return true;
        }

        return false;
    }
}
