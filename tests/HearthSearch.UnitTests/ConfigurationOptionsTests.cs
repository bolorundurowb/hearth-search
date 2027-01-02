using HearthSearch.Core.Configuration;
using Xunit;
using OmniAssert;

namespace HearthSearch.UnitTests;

public sealed class ConfigurationOptionsTests
{
    [Fact]
    public void PrivateSearchRequiresAnOperatorAndUniqueCredentials()
    {
        var options = new BrowserOptions { RequireSignIn = true };
        Ensure.Must(options.Validate().Any()).BeTrue();
        var user = new BrowserUser { Name = "Ada", Role = "search-only", Key = Guid.NewGuid().ToString("N") };
        options.Users = [user];
        Ensure.Must(options.Validate().Any()).BeTrue();
        user.Role = "operator";
        Ensure.Must(options.Validate()).BeEmpty();
        options.AdminToken = user.Key;
        Ensure.Must(options.Validate().Any()).BeTrue();
        options.AdminToken = null;
        options.Users = [user, new() { Name = "ada", Role = "operator", Key = Guid.NewGuid().ToString("N") }];
        Ensure.Must(options.Validate().Any()).BeTrue();
        options.Users = [user];
        user.Name = "admin";
        Ensure.Must(options.Validate().Any()).BeTrue();
    }

    [Fact]
    public void OperatorThresholdsAndRetentionAreBounded()
    {
        Ensure.Must(new BrowserOptions().Validate()).BeEmpty();
        foreach (var options in new BrowserOptions[]
        {
            new() { AuditRetentionDays = 366 }, new() { IndexLagThreshold = 0 },
            new() { CrawlFailureThreshold = 1001 }, new() { RebuildFailureThreshold = 0 }
        })
            Ensure.Must(options.Validate().Any()).BeTrue();
    }

    [Fact]
    public void DefaultsMatchInitialOperatingSettings()
    {
        var database = new DatabaseOptions();
        Ensure.Must(database.Path).Be("data/hearth.db");
        Ensure.Must(database.BatchSize).Be(100);
        Ensure.Must(database.FlushInterval).Be(TimeSpan.FromMilliseconds(250));
        Ensure.Must(database.Validate()).BeEmpty();

        var indexing = new IndexingOptions();
        Ensure.Must(indexing.Path).Be("data/index");
        Ensure.Must(indexing.RefreshInterval).Be(TimeSpan.FromSeconds(1));
        Ensure.Must(indexing.CommitInterval).Be(TimeSpan.FromSeconds(5));
        Ensure.Must(indexing.Validate()).BeEmpty();

        var crawling = new CrawlingOptions();
        Ensure.Must(crawling.GlobalFetchConcurrency).Be(16);
        Ensure.Must(crawling.PerHostConcurrency).Be(2);
        Ensure.Must(crawling.ParseWorkers).Be(Math.Min(4, Environment.ProcessorCount));
        Ensure.Must(crawling.BoundedStageCapacity).Be(256);
        Ensure.Must(crawling.OpenWebPageBudget).Be(10_000);
        Ensure.Must(crawling.MaximumPageBudget).Be(100_000);
        Ensure.Must(crawling.RefreshInterval).Be(TimeSpan.FromDays(30));
        Ensure.Must(crawling.Validate()).BeEmpty();

        var search = new SearchOptions();
        Ensure.Must(search.CandidateCount).Be(200);
        Ensure.Must(search.PageSize).Be(10);
        Ensure.Must(search.DefaultSafeSearch).BeTrue();
        Ensure.Must(search.Validate()).BeEmpty();

        var telemetry = new TelemetryOptions();
        Ensure.Must(telemetry.ServiceName).Be("hearth-search");
        Ensure.Must((object?)(telemetry.OtlpEndpoint)).BeNull();
        Ensure.Must(telemetry.SampleRatio).Be(1.0);
        Ensure.Must(telemetry.Validate()).BeEmpty();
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

        Ensure.Must(options.Validate()).Contain("Database:Path must not be empty.");
        Ensure.Must(options.Validate()).Contain("Database:BatchSize must be at least 1.");
        Ensure.Must(options.Validate()).Contain("Database:MaximumBatchBytes must be at least 1.");
        Ensure.Must(options.Validate()).Contain("Database:FlushInterval must be greater than zero.");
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

        Ensure.Must(options.Validate()).Contain("Indexing:Path must not be empty.");
        Ensure.Must(options.Validate()).Contain("Indexing:RefreshInterval must be greater than zero.");
        Ensure.Must(options.Validate()).Contain("Indexing:CommitInterval must be greater than zero.");
        Ensure.Must(options.Validate()).Contain("Indexing:MaximumUncommittedChanges must be at least 1.");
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

        Ensure.Must(options.Validate().Count()).Be(5);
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

        Ensure.Must(options.Validate()).Contain("Crawling:PerHostConcurrency must not exceed Crawling:GlobalFetchConcurrency.");
        Ensure.Must(options.Validate()).Contain("Crawling:ParseWorkers must be at least 1.");
        Ensure.Must(options.Validate()).Contain("Crawling:BoundedStageCapacity must be at least 1.");
        Ensure.Must(options.Validate()).Contain("Crawling:RefreshInterval must be greater than zero.");
    }

    [Fact]
    public void CrawlingOptionsRejectUnusablePageBudgets()
    {
        Ensure.Must(new CrawlingOptions { OpenWebPageBudget = 0 }.Validate())
            .Contain("Crawling:OpenWebPageBudget must be at least 1.");
        Ensure.Must(new CrawlingOptions { OpenWebPageBudget = 500, MaximumPageBudget = 499 }.Validate())
            .Contain("Crawling:MaximumPageBudget must be at least Crawling:OpenWebPageBudget.");
    }

    [Fact]
    public void SearchOptionsRejectCandidateCountBelowPageSize()
    {
        var options = new SearchOptions { CandidateCount = 5, PageSize = 10 };

        Ensure.Must(options.Validate()).Contain("Search:CandidateCount must be at least Search:PageSize.");
    }

    [Fact]
    public void SearchOptionsRejectInvalidLimitsAndHosts()
    {
        var options = new SearchOptions
        {
            MediaResultLimit = 0,
            MaximumQueryLength = 0,
            MaximumConcurrentQueries = 0,
            SuggestionVocabularyLimit = 0,
            SuggestionPageLimit = -1,
            CacheCapacity = -1,
            CacheDuration = TimeSpan.Zero,
            AdditionalSafeSearchTerms = new string[501],
            SafeSearchBlockedHosts = ["https://example.org/"],
        };

        Ensure.Must(options.Validate().Count()).Be(9);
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

        Ensure.Must(options.Validate()).Contain("Search ranking weights must sum to a positive value.");
        Ensure.Must(options.Validate()).Contain("Search:FreshnessHalfLifeDays must be finite and greater than zero.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("localhost:4317")]
    [InlineData("ftp://localhost:4317")]
    public void TelemetryOptionsRejectInvalidServiceNameAndEndpoint(string endpoint)
    {
        var options = new TelemetryOptions { ServiceName = " ", OtlpEndpoint = endpoint };

        Ensure.Must(options.Validate()).Contain("Telemetry:ServiceName must not be empty.");
        if (endpoint.Length == 0)
        {
            Ensure.Must(options.Validate()).NotContain("Telemetry:OtlpEndpoint must be an absolute http or https URI when set.");
        }
        else
        {
            Ensure.Must(options.Validate()).Contain("Telemetry:OtlpEndpoint must be an absolute http or https URI when set.");
        }
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    [InlineData(double.NaN)]
    public void TelemetryOptionsRejectSampleRatioOutsideZeroToOne(double sampleRatio)
    {
        var options = new TelemetryOptions { SampleRatio = sampleRatio };

        Ensure.Must(options.Validate()).Contain("Telemetry:SampleRatio must be between 0 and 1.");
    }

    [Fact]
    public void TelemetryOptionsAcceptValidOtlpEndpoint()
    {
        var options = new TelemetryOptions { OtlpEndpoint = "http://localhost:4317" };

        Ensure.Must(options.Validate()).BeEmpty();
    }

    [Fact]
    public void ValidatorReportsFailuresForInvalidOptions()
    {
        var validator = new ValidatableOptionsValidator<DatabaseOptions>();

        var result = validator.Validate(null, new DatabaseOptions { Path = "" });

        Ensure.Must(result.Succeeded).BeFalse();
        Ensure.Must(result.FailureMessage).Contain("Database:Path must not be empty.");
    }

    [Fact]
    public void ValidatorSucceedsForValidOptions()
    {
        var validator = new ValidatableOptionsValidator<SearchOptions>();

        var result = validator.Validate(null, new SearchOptions());

        Ensure.Must(result.Succeeded).BeTrue();
    }
}
