using System.Security.Cryptography;
using System.Text;

namespace Web.Monitoring.Configuration;

/// <summary>
/// One monitored application: its own database, its own probes, and its own retention policy.
/// <para>
/// A project is the unit of isolation this monitor exists to provide. Each one has its own
/// connection string, so a database that fills up takes that project's charts down and no other;
/// each one has its own health targets and its own metrics scrape, so a site that is being
/// rewritten is visible on its own; and each one carries its own retention rules, because the
/// project that exports business counters needs years of them and the one that exports gauges
/// needs hours.
/// </para>
/// <para>
/// The monitor never connects to a monitored application's own database. A project's connection
/// string points at the database this monitor owns and writes to - the same shape as before,
/// only now one per project instead of one for the whole host.
/// </para>
/// </summary>
public sealed class ProjectConfig
{
    /// <summary>Used when a connection string names no database and the operator has not named one.</summary>
    public const string FallbackName = "default";

    /// <summary>A short, stable label. Rows are never stored under it; it is the config key.</summary>
    public string Name { get; set; } = FallbackName;

    /// <summary>Off means every probe and every maintenance loop for this project stops.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Display order in the admin panel and in the logs. Lower runs first.</summary>
    public int SortOrder { get; set; }

    /// <summary>
    /// The database this project's rows go into. Never a database belonging to the monitored
    /// application: this is the monitor's own store, one per project.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>The <c>/metrics</c> scrape for this project.</summary>
    public ProbeOptions MetricProbe { get; set; } = new();

    /// <summary>
    /// The sites whose own <c>/health</c> is read for this project. Each one becomes a row in
    /// <c>dbo.HealthChecks</c> under its <see cref="ProbeOptions.Target"/>.
    /// </summary>
    public List<ProbeOptions> HealthTargets { get; set; } = new();

    /// <summary>Tiered retention for this project's metrics and health rows.</summary>
    public RetentionOptions Retention { get; set; } = new();

    /// <summary>Span sizing, batching and timeouts for this project's maintenance jobs.</summary>
    public StorageOptions Storage { get; set; } = new();

    /// <summary>The fill-level ladder for this project's database.</summary>
    public CapacityOptions Capacity { get; set; } = new();

    /// <summary>When this project's compaction passes run.</summary>
    public CompactionOptions Compaction { get; set; } = new();

    /// <summary>False when the project has no database to write to, so nothing is started for it.</summary>
    public bool HasConnectionString => !string.IsNullOrWhiteSpace(ConnectionString);

    /// <summary>
    /// A hash of everything that changes how this project's storage engine behaves. The
    /// supervisor compares it against the one it started a project's loops with: unchanged means
    /// the running loops are left alone, changed means they are stopped and rebuilt. Probe
    /// settings are not part of it, because a probe reads its own settings on every run and does
    /// not need restarting for them.
    /// </summary>
    public string StorageFingerprint => FingerprintOf(
        Name,
        ConfigJson.Write(ConnectionString),
        ConfigJson.Write(Retention),
        ConfigJson.Write(Storage),
        ConfigJson.Write(Capacity),
        ConfigJson.Write(Compaction));

    /// <summary>The label a metric or health row is stored under, for the probe that writes it.</summary>
    public string TargetOf(ProbeOptions probe) =>
        string.IsNullOrWhiteSpace(probe.Target) ? Name : probe.Target.Trim();

    public static string MetricProbeKey(string projectName) => "metric:" + projectName;

    public static string HealthProbeKey(string projectName, string target) =>
        "health:" + projectName + "/" + target;

    /// <summary>
    /// Derives a project name from a connection string, so a deployment that only sets
    /// connection strings still ends up with projects that are named after their databases
    /// instead of a list of identical "default" entries.
    /// </summary>
    public static string NameFromConnectionString(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return FallbackName;
        }

        foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            // "Database" and "Initial Catalog" are the same setting under two names, and both are
            // in the wild: a project named after whichever one the operator happened to write is
            // still named after its database.
            var key = part[..separator].Trim();
            if (!key.Equals("Database", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("Initial Catalog", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var name = part[(separator + 1)..].Trim();
            return name.Length == 0 ? FallbackName : name;
        }

        return FallbackName;
    }

    private static string FingerprintOf(params string[] parts)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\u001f", parts)));
        return Convert.ToHexString(hash, 0, 8);
    }
}

/// <summary>
/// The one setting that is not per project: the name a probe reports under on <c>/health</c> and
/// the key its running loop is stored under. Two projects may each have a target called
/// <c>api</c>; their rows live in different databases, and their loops are different instances.
/// </summary>
/// <param name="Key">The stable identity, e.g. <c>health:alpha/api</c>.</param>
/// <param name="ProjectName">The project the probe belongs to.</param>
/// <param name="Probe">What to call, how often, with which token.</param>
/// <param name="Target">The label the rows it writes carry, null for a probe that writes none.</param>
/// <param name="WritesHealthRow">True when the probe appends to <c>dbo.HealthChecks</c>.</param>
public sealed record ProbeDescriptor(
    string Key,
    string ProjectName,
    ProbeOptions Probe,
    string? Target,
    bool WritesHealthRow)
{
    /// <summary>True when the probe can actually do anything: switched on, with somewhere to call.</summary>
    public bool IsRunnable => Probe.Enabled && Probe.HasUrl;
}