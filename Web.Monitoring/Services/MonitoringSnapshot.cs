namespace Web.Monitoring.Services;

/// <summary>The body of <c>/health</c>: the verdict, why it is what it is, and every probe behind it.</summary>
public sealed record MonitoringSnapshot(
    string Status,
    string? Message,
    DateTimeOffset CheckedAtUtc,
    double UptimeSeconds,
    IReadOnlyList<ProbeSnapshot> Probes);
