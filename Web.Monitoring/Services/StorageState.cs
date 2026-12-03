namespace Web.Monitoring.Services;

/// <summary>
/// Where the storage engine reports: the latest capacity measurement, the latest maintenance
/// passes, and the count of writes the database has refused.
/// <para>
/// Two background loops write here while <c>/health</c> and the probes read it, so every
/// update is a single volatile reference swap of a finished record - the same shape
/// <see cref="MonitoringState"/> uses for probes, for the same reason.
/// </para>
/// </summary>
public sealed class StorageState
{
    private const int MaxMessageLength = 500;

    private readonly bool _engineEnabled;

    private volatile CapacitySnapshot? _capacity;
    private volatile DateTimeOffset? _lastCapacityCheckUtc;
    private volatile CompactionRunSnapshot? _lastCompaction;
    private volatile CompactionRunSnapshot? _lastEmergencyPurge;
    private volatile StorageErrorSnapshot? _lastError;
    private long _writeFaults;

    public StorageState(IOptions<CapacityOptions> capacityOptions)
    {
        _engineEnabled = capacityOptions.Value.Enabled;
    }

    /// <summary>Whether the capacity engine is switched on at all.</summary>
    public bool EngineEnabled => _engineEnabled;

    /// <summary>The latest measurement, or null when none has been taken yet.</summary>
    public CapacitySnapshot? Capacity => _capacity;

    /// <summary>
    /// Whether raw metric rows may still be written. Above the health-only rung they may not:
    /// health rows are what tells you the service is down, and keeping that last line of
    /// information is worth more than keeping the counters.
    /// </summary>
    public bool MetricWritesPaused => !CapacityLevel.AllowsMetricWrites(_capacity?.Level);

    public void ReportCapacity(CapacitySnapshot snapshot)
    {
        _capacity = snapshot;
        _lastCapacityCheckUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>Records that a measurement was attempted and produced nothing (the database was unreachable).</summary>
    public void ReportCapacityUnavailable(DateTimeOffset checkedAtUtc) => _lastCapacityCheckUtc = checkedAtUtc;

    public void ReportCompaction(CompactionRunSnapshot run) => _lastCompaction = run;

    public void ReportEmergencyPurge(CompactionRunSnapshot run) => _lastEmergencyPurge = run;

    /// <summary>
    /// Records a write the database refused. The count is what makes a slow leak visible:
    /// one refused write is a blip, a thousand is a database that has been full for an hour.
    /// </summary>
    public long ReportWriteFault(string message, CapacitySnapshot? capacity)
    {
        Interlocked.Increment(ref _writeFaults);

        if (capacity is not null)
        {
            // The measurement that was current when the write failed is more useful than the
            // error itself: it says whether the ladder had already noticed.
            ReportCapacity(capacity);
        }

        ReportError("write", message);
        return Interlocked.Read(ref _writeFaults);
    }

    public void ReportError(string source, string message) =>
        _lastError = new StorageErrorSnapshot(
            source,
            Trim(message),
            DateTimeOffset.UtcNow);

    public void ClearError() => _lastError = null;

    public long WriteFaultCount => Interlocked.Read(ref _writeFaults);

    public StorageSnapshot Snapshot() => new(
        EngineEnabled: _engineEnabled,
        Capacity: _capacity,
        LastCapacityCheckUtc: _lastCapacityCheckUtc,
        LastCompaction: _lastCompaction,
        LastEmergencyPurge: _lastEmergencyPurge,
        WriteFaults: Interlocked.Read(ref _writeFaults),
        MetricWritesPaused: MetricWritesPaused,
        LastError: _lastError);

    private static string Trim(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "(no message)";
        }

        var trimmed = message.Trim();
        return trimmed.Length <= MaxMessageLength ? trimmed : trimmed[..MaxMessageLength] + "…";
    }
}