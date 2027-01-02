using HearthSearch.Core.Configuration;
using Xunit;

namespace HearthSearch.UnitTests;

public sealed class ConfigurationOptionsTests
{
    [Fact]
    public void DefaultsMatchInitialOperatingSettings()
    {
        var database = new DatabaseOptions();
        Assert.Equal("data/hearth.db", database.Path);
        Assert.Equal(100, database.BatchSize);
        Assert.Equal(TimeSpan.FromMilliseconds(250), database.FlushInterval);
        Assert.Empty(database.Validate());

        var indexing = new IndexingOptions();
        Assert.Equal("data/index", indexing.Path);
        Assert.Equal(TimeSpan.FromSeconds(1), indexing.RefreshInterval);
        Assert.Equal(TimeSpan.FromSeconds(5), indexing.CommitInterval);
        Assert.Empty(indexing.Validate());

        var crawling = new CrawlingOptions();
        Assert.Equal(16, crawling.GlobalFetchConcurrency);
        Assert.Equal(2, crawling.PerHostConcurrency);
        Assert.Equal(Math.Min(4, Environment.ProcessorCount), crawling.ParseWorkers);
        Assert.Equal(256, crawling.BoundedStageCapacity);
        Assert.Equal(TimeSpan.FromDays(30), crawling.RefreshInterval);
        Assert.Empty(crawling.Validate());

        var search = new SearchOptions();
        Assert.Equal(200, search.CandidateCount);
        Assert.Equal(10, search.PageSize);
        Assert.True(search.DefaultSafeSearch);
        Assert.Empty(search.Validate());

        var telemetry = new TelemetryOptions();
        Assert.Equal("hearth-search", telemetry.ServiceName);
        Assert.Null(telemetry.OtlpEndpoint);
        Assert.Equal(1.0, telemetry.SampleRatio);
        Assert.Empty(telemetry.Validate());
    }

    [Fact]
    public void DatabaseOptionsRejectEmptyPathAndNonPositiveBatchSettings()
    {
        var options = new DatabaseOptions
        {
            Path = " ",
            BatchSize = 0,
            MaximumBatchBytes = 0,
            FlushInterval = TimeSpan.Zero,
        };

        Assert.Contains("Database:Path must not be empty.", options.Validate());
        Assert.Contains("Database:BatchSize must be at least 1.", options.Validate());
        Assert.Contains("Database:MaximumBatchBytes must be at least 1.", options.Validate());
        Assert.Contains("Database:FlushInterval must be greater than zero.", options.Validate());
    }

    [Fact]
    public void IndexingOptionsRejectEmptyPathAndNonPositiveIntervals()
    {
        var options = new IndexingOptions
        {
            Path = "",
            RefreshInterval = TimeSpan.Zero,
            CommitInterval = TimeSpan.FromSeconds(-1),
            MaximumUncommittedChanges = 0,
        };

        Assert.Contains("Indexing:Path must not be empty.", options.Validate());
        Assert.Contains("Indexing:RefreshInterval must be greater than zero.", options.Validate());
        Assert.Contains("Indexing:CommitInterval must be greater than zero.", options.Validate());
        Assert.Contains("Indexing:MaximumUncommittedChanges must be at least 1.", options.Validate());
    }

    [Fact]
    public void IndexingOptionsRejectInvalidPageRankSettings()
    {
        var options = new IndexingOptions
        {
            PageRankInterval = TimeSpan.Zero,
            PageRankDampingFactor = 1.0,
            PageRankMaxIterations = 0,
            PageRankConvergenceTolerance = 0,
            PageRankMinimumScoreDelta = -0.1,
        };

        Assert.Equal(5, options.Validate().Count());
    }

    [Fact]
    public void CrawlingOptionsRejectPerHostConcurrencyAboveGlobalConcurrency()
    {
        var options = new CrawlingOptions
        {
            GlobalFetchConcurrency = 4,
            PerHostConcurrency = 8,
            ParseWorkers = 0,
            BoundedStageCapacity = 0,
            RefreshInterval = TimeSpan.Zero,
        };

        Assert.Contains(
            "Crawling:PerHostConcurrency must not exceed Crawling:GlobalFetchConcurrency.",
            options.Validate());
        Assert.Contains("Crawling:ParseWorkers must be at least 1.", options.Validate());
        Assert.Contains("Crawling:BoundedStageCapacity must be at least 1.", options.Validate());
        Assert.Contains("Crawling:RefreshInterval must be greater than zero.", options.Validate());
    }

    [Fact]
    public void SearchOptionsRejectCandidateCountBelowPageSize()
    {
        var options = new SearchOptions { CandidateCount = 5, PageSize = 10 };

        Assert.Contains("Search:CandidateCount must be at least Search:PageSize.", options.Validate());
    }

    [Fact]
    public void SearchOptionsRejectInvalidLimitsAndHosts()
    {
        var options = new SearchOptions
        {
            MediaResultLimit = 0,
            MaximumQueryLength = 0,
            MaximumConcurrentQueries = 0,
            CacheCapacity = -1,
            CacheDuration = TimeSpan.Zero,
            AdditionalSafeSearchTerms = new string[501],
            SafeSearchBlockedHosts = ["https://example.org/"],
        };

        Assert.Equal(7, options.Validate().Count());
    }

    [Fact]
    public void SearchOptionsRejectInvalidRankingWeightsAndHalfLife()
    {
        var options = new SearchOptions
        {
            TextWeight = 0,
            AuthorityWeight = 0,
            FreshnessWeight = 0,
            FreshnessHalfLifeDays = 0,
        };

        Assert.Contains("Search ranking weights must sum to a positive value.", options.Validate());
        Assert.Contains("Search:FreshnessHalfLifeDays must be finite and greater than zero.", options.Validate());
    }

    [Theory]
    [InlineData("")]
    [InlineData("localhost:4317")]
    [InlineData("ftp://localhost:4317")]
    public void TelemetryOptionsRejectInvalidServiceNameAndEndpoint(string endpoint)
    {
        var options = new TelemetryOptions { ServiceName = " ", OtlpEndpoint = endpoint };

        Assert.Contains("Telemetry:ServiceName must not be empty.", options.Validate());
        if (endpoint.Length == 0)
        {
            Assert.DoesNotContain(
                "Telemetry:OtlpEndpoint must be an absolute http or https URI when set.",
                options.Validate());
        }
        else
        {
            Assert.Contains(
                "Telemetry:OtlpEndpoint must be an absolute http or https URI when set.",
                options.Validate());
        }
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    [InlineData(double.NaN)]
    public void TelemetryOptionsRejectSampleRatioOutsideZeroToOne(double sampleRatio)
    {
        var options = new TelemetryOptions { SampleRatio = sampleRatio };

        Assert.Contains("Telemetry:SampleRatio must be between 0 and 1.", options.Validate());
    }

    [Fact]
    public void TelemetryOptionsAcceptValidOtlpEndpoint()
    {
        var options = new TelemetryOptions { OtlpEndpoint = "http://localhost:4317" };

        Assert.Empty(options.Validate());
    }

    [Fact]
    public void ValidatorReportsFailuresForInvalidOptions()
    {
        var validator = new ValidatableOptionsValidator<DatabaseOptions>();

        var result = validator.Validate(null, new DatabaseOptions { Path = "" });

        Assert.False(result.Succeeded);
        Assert.Contains("Database:Path must not be empty.", result.FailureMessage);
    }

    [Fact]
    public void ValidatorSucceedsForValidOptions()
    {
        var validator = new ValidatableOptionsValidator<SearchOptions>();

        var result = validator.Validate(null, new SearchOptions());

        Assert.True(result.Succeeded);
    }
}
