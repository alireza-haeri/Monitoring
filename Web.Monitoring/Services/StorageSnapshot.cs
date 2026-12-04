namespace Web.Monitoring.Services;

/// <summary>
/// The storage section of <c>/health</c>: what the database looks like right now, what the
/// last maintenance pass did, and whether writes are being held back.
/// <para>
/// It is part of the public health document on purpose. The failure this whole engine exists
/// to prevent - a database that filled up and then refused every write - was invisible from
/// the outside: the probe reported a 503 and nothing said why. A monitor that cannot explain
/// its own outage is one more thing to debug at three in the morning.
/// </para>
/// </summary>
/// <param name="EngineEnabled">False when the capacity engine is switched off in configuration.</param>
/// <param name="Capacity">The latest measurement, or null when none has been taken yet.</param>
/// <param name="LastCapacityCheckUtc">When the database was last measured.</param>
/// <param name="LastCompaction">The most recent summarise-and-delete pass.</param>
/// <param name="LastEmergencyPurge">The most recent batch deletion of the oldest raw rows.</param>
/// <param name="WriteFaults">How many writes the database has refused for lack of room since this instance started.</param>
/// <param name="MetricWritesPaused">True when the fill level has reached the point where metric rows are no longer stored.</param>
/// <param name="LastError">The most recent storage error, if any, with when it happened.</param>
public sealed record StorageSnapshot(
    bool EngineEnabled,
    CapacitySnapshot? Capacity,
    DateTimeOffset? LastCapacityCheckUtc,
    CompactionRunSnapshot? LastCompaction,
    CompactionRunSnapshot? LastEmergencyPurge,
    long WriteFaults,
    bool MetricWritesPaused,
    StorageErrorSnapshot? LastError)
{
    /// <summary>
    /// Every project's own storage report, for a host that watches more than one database.
    /// <para>
    /// Additive rather than a replacement for the flat fields above: with a single project the two
    /// say the same thing, and a reader that only understands the old shape keeps working.
    /// </para>
    /// </summary>
    public IReadOnlyList<ProjectStorageSnapshot>? Projects { get; init; }
}

/// <summary>One project's storage report, named so a reader can tell which database is which.</summary>
public sealed record ProjectStorageSnapshot(string Name, StorageSnapshot Storage);

/// <summary>One maintenance pass, as reported on <c>/health</c> and stored in <c>dbo.MaintenanceRuns</c>.</summary>
/// <param name="Trigger">What asked for it: <c>schedule</c>, <c>event</c>, <c>capacity</c>, <c>write-fault</c>, <c>manual</c> or <c>startup</c> (see <see cref="Storage.CompactionTrigger"/>).</param>
/// <param name="Status">completed, partial (it ran out of its span budget) or failed.</param>
/// <param name="StartedAtUtc">When the pass began.</param>
/// <param name="FinishedAtUtc">When it ended; null while it is running or when it never started.</param>
/// <param name="RawDeleted">Raw rows deleted.</param>
/// <param name="RollupsInserted">Summarised rows written.</param>
/// <param name="Spans">How many spans were processed.</param>
/// <param name="ElapsedMilliseconds">How long it took.</param>
/// <param name="Message">What happened, in one sentence, including the reason it stopped early.</param>
public sealed record CompactionRunSnapshot(
    string Trigger,
    string Status,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? FinishedAtUtc,
    long RawDeleted,
    long RollupsInserted,
    int Spans,
    long ElapsedMilliseconds,
    string? Message);

/// <summary>The last storage error, kept so <c>/health</c> can show it without a log search.</summary>
/// <param name="Source">Which component hit it.</param>
/// <param name="Message">The error, trimmed to something readable.</param>
/// <param name="OccurredAtUtc">When it happened.</param>
public sealed record StorageErrorSnapshot(string Source, string Message, DateTimeOffset OccurredAtUtc);