namespace Web.Monitoring.Services;

/// <summary>
/// The verdict <c>/health</c> reports. The words match the ones a monitored site uses, so one
/// Grafana panel can read both services without a lookup table.
/// </summary>
public static class MonitoringStatus
{
    /// <summary>Every enabled probe succeeded on its last run.</summary>
    public const string Healthy = "Healthy";

    /// <summary>At least one enabled probe is failing, but not yet often enough to call it down.</summary>
    public const string Degraded = "Degraded";

    /// <summary>A probe has failed repeatedly, or an enabled probe has no url to call.</summary>
    public const string Unhealthy = "Unhealthy";
}
