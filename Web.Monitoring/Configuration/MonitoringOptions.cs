namespace Web.Monitoring.Configuration;

/// <summary>
/// Everything this host reads from configuration. One section, because the whole
/// application is one SQL target and a handful of probes.
/// </summary>
public sealed class MonitoringOptions
{
    public const string SectionName = "Monitoring";

    /// <summary>
    /// SQL Server database the probes write to. The tracked value is a local
    /// development default; the real one belongs in an environment variable
    /// (<c>Monitoring__ConnectionString</c>) because it usually carries a password.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>How long a single request may take before it counts as a failed run.</summary>
    public int HttpTimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// Where the configuration database lives. A SQLite file beside the monitor, so it needs no
    /// server, no login and nothing to install - and it is available before any database connection
    /// can be made, which is the whole reason the configuration does not live in SQL Server.
    /// </summary>
    public string ConfigDatabasePath { get; set; } = ConfigStore.DefaultFileName;

    /// <summary>
    /// Consecutive failed runs of an enabled probe before <c>/health</c> answers
    /// Unhealthy (503) instead of Degraded (200).
    /// </summary>
    public int UnhealthyAfterConsecutiveFailures { get; set; } = 3;

    /// <summary>Calls this host's own <c>/health</c>. Nothing is written to the database.</summary>
    public ProbeOptions SelfHealth { get; set; } = new();

    /// <summary>
    /// One entry per site whose own <c>/health</c> is read, each stored in
    /// <c>dbo.HealthChecks</c> under its <see cref="ProbeOptions.Target"/>. The list is what
    /// the runner turns into one probe per site at startup: adding a fourth site is an entry
    /// here, not a class in this project.
    /// <para>
    /// The panel is where these are added and edited in a deployment; this section exists so a
    /// first run has something to start from. Three shapes cover almost everything a target
    /// answers with: an endpoint that returns a JSON health report (<c>/health</c>), a static
    /// file served by the host (<c>/health.json</c>), and anything else that answers 200 with a
    /// body a status can be read out of.
    /// </para>
    /// <para>
    /// A site that answers for itself is the point: an API that is down never hides the sites,
    /// and the sites never make the API look unhealthy.
    /// </para>
    /// </summary>
    public List<ProbeOptions> HealthTargets { get; set; } = new();

    /// <summary>Scrapes the API's <c>/metrics</c> and stores one row per sample.</summary>
    public ProbeOptions ApiMetrics { get; set; } = new();

    public TimeSpan HttpTimeout => TimeSpan.FromSeconds(Math.Clamp(HttpTimeoutSeconds, 1, 300));

    public int FailureThreshold => Math.Max(1, UnhealthyAfterConsecutiveFailures);
}
