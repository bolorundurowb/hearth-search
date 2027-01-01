using HearthSearch.Search;
using Xunit;

namespace HearthSearch.UnitTests;

public sealed class ParsedQueryTests
{
    [Fact]
    public void ParsesWordsPhrasesFiltersAndExclusions()
    {
        var query = ParsedQuery.Parse("Hearth \"Open  Fire\" site:Example.ORG filetype:.PDF -smoke -\"wet wood\" -site:ads.example.org");

        Assert.Equal(
        [
            new QueryClause(QueryClauseKind.Word, "hearth"),
            new QueryClause(QueryClauseKind.Phrase, "open fire"),
            new QueryClause(QueryClauseKind.Site, "example.org"),
            new QueryClause(QueryClauseKind.FileType, "pdf"),
            new QueryClause(QueryClauseKind.Word, "smoke", Excluded: true),
            new QueryClause(QueryClauseKind.Phrase, "wet wood", Excluded: true),
            new QueryClause(QueryClauseKind.Site, "ads.example.org", Excluded: true),
        ], query.Clauses);
    }

    [Theory]
    [InlineData("site:", "site:")]
    [InlineData("site:*", "site:*")]
    [InlineData("site:example.org/path", "site:example.org/path")]
    [InlineData("filetype:p?f", "filetype:p?f")]
    [InlineData("-", "-")]
    [InlineData("title:hearth", "title:hearth")]
    public void TreatsUnusableOperatorsAsText(string text, string expected)
    {
        var clause = Assert.Single(ParsedQuery.Parse(text).Clauses);

        Assert.Equal(new QueryClause(QueryClauseKind.Word, expected), clause);
    }

    [Theory]
    [InlineData("\"unclosed phrase", "\"unclosed phrase\"")]
    [InlineData("  Hearth\t SEARCH ", "hearth search")]
    [InlineData("site:bücher.example", "site:xn--bcher-kva.example")]
    [InlineData("\"\" -\" \"", "")]
    public void NormalizesEquivalentQueries(string text, string expected) =>
        Assert.Equal(expected, ParsedQuery.Parse(text).ToString());
}
