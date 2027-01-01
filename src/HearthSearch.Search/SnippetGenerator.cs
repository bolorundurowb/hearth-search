using System.Text;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Lucene.Net.Analysis;

namespace HearthSearch.Search;

internal sealed class SnippetGenerator(Analyzer analyzer)
{
    private const int SnippetLength = 240;
    private const int LeadingContext = 40;
    private const int MaximumAnalyzedLength = 50_000;

    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.All);

    /// <summary>
    /// Returns HTML-encoded text from the passage that covers the most query terms, with matches in mark elements.
    /// </summary>
    public string Generate(string body, IReadOnlySet<string> terms)
    {
        string text = body.Length <= MaximumAnalyzedLength
            ? body
            : body[..AvoidSplittingSurrogates(body, MaximumAnalyzedLength)];
        var matches = TextAnalysis.Tokenize(analyzer, text).Where(token => terms.Contains(token.Term)).ToList();

        int start = matches.Count == 0 ? 0 : PassageStart(text, BestMatch(matches));
        int end = PassageEnd(text, start);
        var snippet = new StringBuilder();
        if (start > 0)
            snippet.Append("… ");

        int position = start;
        foreach (var match in matches)
        {
            if (match.Start < position || match.End > end)
                continue;
            snippet.Append(Encoder.Encode(text[position..match.Start]))
                .Append("<mark>").Append(Encoder.Encode(text[match.Start..match.End])).Append("</mark>");
            position = match.End;
        }

        snippet.Append(Encoder.Encode(text[position..end].TrimEnd()));
        if (end < body.Length)
            snippet.Append(" …");
        return snippet.ToString();
    }

    private static int BestMatch(List<TextToken> matches)
    {
        int bestStart = matches[0].Start;
        var bestCoverage = (Distinct: 0, Count: 0);
        var counts = new Dictionary<string, int>();
        int last = 0;
        for (int first = 0; first < matches.Count; first++)
        {
            while (last < matches.Count && matches[last].End - matches[first].Start <= SnippetLength - LeadingContext)
            {
                counts[matches[last].Term] = counts.GetValueOrDefault(matches[last].Term) + 1;
                last++;
            }

            var coverage = (counts.Count, last - first);
            if (coverage.CompareTo(bestCoverage) > 0)
            {
                bestCoverage = coverage;
                bestStart = matches[first].Start;
            }

            // A single token longer than the window was never counted.
            if (last == first)
            {
                last++;
                continue;
            }

            string leaving = matches[first].Term;
            if (--counts[leaving] == 0)
                counts.Remove(leaving);
        }

        return bestStart;
    }

    private static int PassageStart(string text, int matchStart)
    {
        int earliest = Math.Max(0, matchStart - LeadingContext);
        if (earliest == 0)
            return 0;
        for (int i = earliest; i < matchStart; i++)
        {
            if (char.IsWhiteSpace(text[i]))
                return i + 1;
        }

        return matchStart;
    }

    private static int PassageEnd(string text, int start)
    {
        int latest = start + SnippetLength;
        if (latest >= text.Length)
            return text.Length;
        for (int i = latest; i > start + SnippetLength / 2; i--)
        {
            if (char.IsWhiteSpace(text[i]))
                return i;
        }

        return AvoidSplittingSurrogates(text, latest);
    }

    private static int AvoidSplittingSurrogates(string text, int position) =>
        char.IsLowSurrogate(text[position]) ? position - 1 : position;
}
