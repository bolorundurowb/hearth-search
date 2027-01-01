using System.Globalization;

namespace HearthSearch.Search;

public enum QueryClauseKind
{
    Word,
    Phrase,
    Site,
    FileType,
}

public sealed record QueryClause(QueryClauseKind Kind, string Value, bool Excluded = false)
{
    public override string ToString()
    {
        string text = Kind switch
        {
            QueryClauseKind.Phrase => $"\"{Value}\"",
            QueryClauseKind.Site => $"site:{Value}",
            QueryClauseKind.FileType => $"filetype:{Value}",
            _ => Value,
        };
        return Excluded ? $"-{text}" : text;
    }
}

public sealed record ParsedQuery(IReadOnlyList<QueryClause> Clauses)
{
    private const int MaximumFileTypeLength = 16;

    /// <summary>
    /// Parses words, quoted phrases, site: and filetype: filters, and exclusions marked with a leading hyphen.
    /// Input is never rejected: an operator with an unusable value is treated as ordinary text.
    /// </summary>
    public static ParsedQuery Parse(string query)
    {
        var clauses = new List<QueryClause>();
        int position = 0;
        while (position < query.Length)
        {
            if (char.IsWhiteSpace(query[position]))
            {
                position++;
                continue;
            }

            bool excluded = query[position] == '-' && position + 1 < query.Length &&
                !char.IsWhiteSpace(query[position + 1]);
            if (excluded)
                position++;

            if (query[position] == '"')
            {
                int start = position + 1;
                int end = query.IndexOf('"', start);
                if (end < 0)
                    end = query.Length;
                string phrase = CollapseWhitespace(query[start..end]);
                if (phrase.Length > 0)
                    clauses.Add(new QueryClause(QueryClauseKind.Phrase, phrase, excluded));
                position = Math.Min(end + 1, query.Length);
            }
            else
            {
                int start = position;
                while (position < query.Length && !char.IsWhiteSpace(query[position]) && query[position] != '"')
                    position++;
                clauses.Add(ParseWord(query[start..position].ToLowerInvariant(), excluded));
            }
        }

        return new ParsedQuery(clauses);
    }

    internal IEnumerable<QueryClause> TextClauses(bool excluded) => Clauses.Where(clause =>
        clause.Excluded == excluded && clause.Kind is (QueryClauseKind.Word or QueryClauseKind.Phrase));

    /// <summary>Equivalent queries that differ only in letter case or spacing have the same text.</summary>
    public override string ToString() => string.Join(' ', Clauses);

    private static QueryClause ParseWord(string word, bool excluded)
    {
        if (word.StartsWith("site:", StringComparison.Ordinal) && NormalizeHost(word["site:".Length..]) is { } host)
            return new QueryClause(QueryClauseKind.Site, host, excluded);

        if (word.StartsWith("filetype:", StringComparison.Ordinal))
        {
            string extension = word["filetype:".Length..].TrimStart('.');
            if (extension.Length is > 0 and <= MaximumFileTypeLength && extension.All(char.IsAsciiLetterOrDigit))
                return new QueryClause(QueryClauseKind.FileType, extension, excluded);
        }

        return new QueryClause(QueryClauseKind.Word, word, excluded);
    }

    internal static string? NormalizeHost(string value)
    {
        try
        {
            string host = new IdnMapping().GetAscii(value.TrimEnd('.')).ToLowerInvariant();
            return Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4 ? host : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string CollapseWhitespace(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
}
