using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace HearthSearch.Core.Diagnostics;

/// <summary>
/// Shared trace and metric names for Hearth Search components.
/// Modules create activities and instruments against these sources so the
/// composition root can register them with OpenTelemetry in one place.
/// </summary>
public static class HearthSearchTelemetry
{
    public const string ActivitySourceName = "HearthSearch";

    public const string MeterName = "HearthSearch";

    public static ActivitySource ActivitySource { get; } = new(ActivitySourceName);

    public static Meter Meter { get; } = new(MeterName);
}
