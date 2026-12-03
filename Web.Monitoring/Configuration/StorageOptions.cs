namespace Web.Monitoring.Configuration;

/// <summary>
/// How the monitor stores what it collects: the size of the work chunks the maintenance
/// jobs run in, and the two settings that change what a row looks like.
/// <para>
/// Every number here is a *shape* choice, not a capacity choice. How much space the
/// database may use is decided by <see cref="CapacityOptions"/> from measurements, never
/// from a constant - that is the whole point of the storage engine.
/// </para>
/// </summary>
public sealed class StorageOptions
{
    public const string SectionName = "Monitoring:Storage";

    /// <summary>
    /// How many minutes of raw samples one maintenance pass summarises and deletes in a
    /// single transaction. Small spans keep every transaction short (no 30-second
    /// timeouts, no lock escalation storms); large spans mean fewer round trips. The engine
    /// widens the span automatically when the backlog is deep, and never past
    /// <see cref="MaxSpanMinutes"/>.
    /// </summary>
    public int SpanMinutes { get; set; } = 60;

    /// <summary>Upper bound on the automatic widening, so one pass cannot become a marathon.</summary>
    public int MaxSpanMinutes { get; set; } = 1440;

    /// <summary>
    /// Rows one transaction may touch before the engine splits the span into smaller
    /// sub-windows. A sub-window is always a whole number of buckets, so a bucket is never
    /// summarised half at a time.
    /// </summary>
    public int MaxRowsPerTransaction { get; set; } = 50_000;

    /// <summary>How many spans one maintenance pass processes before it yields and resumes.</summary>
    public int MaxSpansPerPass { get; set; } = 500;

    /// <summary>
    /// Pause between spans, in milliseconds. This is what keeps a background compaction
    /// from competing with the probes for the same database; zero is allowed and simply
    /// means "no courtesy pause".
    /// </summary>
    public int SpanPauseMilliseconds { get; set; } = 250;

    /// <summary>Rows deleted per statement by the emergency purge, so one batch never owns the log.</summary>
    public int EmergencyBatchRows { get; set; } = 20_000;

    /// <summary>Pause between emergency batches, in milliseconds.</summary>
    public int EmergencyPauseMilliseconds { get; set; } = 250;

    /// <summary>
    /// Store <c>dbo.HealthChecks.Payload</c> only when it differs from the payload stored
    /// for the same target last time. Off by default on purpose: the shipped Grafana
    /// dashboard reads the body of every row through <c>OPENJSON</c>, and a row without a
    /// body would draw a gap in those panels. Turn it on once the dashboard reads the
    /// rollups instead.
    /// </summary>
    public bool DeduplicatePayloads { get; set; }

    /// <summary>Seconds a single maintenance or capacity command may run before it is cancelled.</summary>
    public int CommandTimeoutSeconds { get; set; } = 120;

    /// <summary>How many days of <c>dbo.MaintenanceRuns</c> history the database keeps.</summary>
    public int RunLogRetentionDays { get; set; } = 30;

    public TimeSpan SpanPause => TimeSpan.FromMilliseconds(Math.Clamp(SpanPauseMilliseconds, 0, 60_000));

    public TimeSpan EmergencyPause => TimeSpan.FromMilliseconds(Math.Clamp(EmergencyPauseMilliseconds, 0, 60_000));

    public int CommandTimeout => Math.Clamp(CommandTimeoutSeconds, 10, 3600);

    public int EffectiveSpanMinutes => Math.Clamp(SpanMinutes, 1, Math.Max(1, MaxSpanMinutes));

    public int EffectiveMaxSpanMinutes => Math.Clamp(MaxSpanMinutes, 1, 100_800);

    public int EffectiveMaxRowsPerTransaction => Math.Clamp(MaxRowsPerTransaction, 1_000, 5_000_000);

    public int EffectiveMaxSpansPerPass => Math.Clamp(MaxSpansPerPass, 1, 100_000);

    public int EffectiveEmergencyBatchRows => Math.Clamp(EmergencyBatchRows, 100, 1_000_000);

    public int EffectiveRunLogRetentionDays => Math.Clamp(RunLogRetentionDays, 1, 3650);
}