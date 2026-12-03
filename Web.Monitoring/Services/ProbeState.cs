namespace Web.Monitoring.Services;

/// <summary>What one probe is doing right now, as reported on <c>/health</c>.</summary>
public static class ProbeState
{
    /// <summary>Switched off in configuration; left out of the verdict.</summary>
    public const string Disabled = "disabled";

    /// <summary>Enabled, but no url to call - a monitor that cannot monitor.</summary>
    public const string NotConfigured = "not-configured";

    /// <summary>Registered and waiting: the initial delay has not passed, or the first run is in flight.</summary>
    public const string NeverRan = "never-ran";

    /// <summary>The last run finished, whatever the target answered.</summary>
    public const string Healthy = "healthy";

    /// <summary>The last run did not finish; the next attempt follows at the interval.</summary>
    public const string Failing = "failing";
}
