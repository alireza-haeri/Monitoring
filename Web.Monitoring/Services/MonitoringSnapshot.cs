namespace Web.Monitoring.Services;

/// <summary>The body of <c>/health</c>: the verdict, why it is what it is, and every probe behind it.</summary>
public sealed record MonitoringSnapshot(
    string Status,
    string? Message,
    DateTimeOffset CheckedAtUtc,
    double UptimeSeconds,
    IReadOnlyList<ProbeSnapshot> Probes)
{
    /// <summary>
    /// What the storage engine is doing about the database: the latest capacity measurement, the
    /// last compaction pass and whether metric writes are being held back.
    /// <para>
    /// Set by the endpoint rather than by <see cref="MonitoringState"/>, because probes and storage
    /// are separate loops that happen to be reported together. Null only when the host was built
    /// without the storage engine.
    /// </para>
    /// </summary>
    public StorageSnapshot? Storage { get; init; }
}
