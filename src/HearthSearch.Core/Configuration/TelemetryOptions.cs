namespace HearthSearch.Core.Configuration;

public sealed class TelemetryOptions : IValidatableOptions
{
    public const string SectionName = "Telemetry";

    /// <summary>
    /// Name reported to the telemetry collector for this service.
    /// </summary>
    public string ServiceName { get; set; } = "hearth-search";

    /// <summary>
    /// OpenTelemetry Protocol endpoint. When empty, telemetry is recorded but not exported.
    /// </summary>
    public string? OtlpEndpoint { get; set; }

    /// <summary>
    /// Fraction of traces to sample, from 0 (none) to 1 (all).
    /// </summary>
    public double SampleRatio { get; set; } = 1.0;

    public IEnumerable<string> Validate()
    {
        if (string.IsNullOrWhiteSpace(ServiceName))
        {
            yield return "Telemetry:ServiceName must not be empty.";
        }

        if (!string.IsNullOrWhiteSpace(OtlpEndpoint) &&
            (!Uri.TryCreate(OtlpEndpoint, UriKind.Absolute, out var endpoint) ||
             (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps)))
        {
            yield return "Telemetry:OtlpEndpoint must be an absolute http or https URI when set.";
        }

        if (!double.IsFinite(SampleRatio) || SampleRatio < 0.0 || SampleRatio > 1.0)
        {
            yield return "Telemetry:SampleRatio must be between 0 and 1.";
        }
    }
}
