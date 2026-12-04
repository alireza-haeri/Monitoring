namespace Web.Monitoring.Services;

/// <summary>
/// One probe's state at the moment <c>/health</c> was asked. Immutable, so a reader never
/// sees a half-updated probe while a run is finishing.
/// </summary>
public sealed record ProbeSnapshot(
    string Name,
    bool Enabled,
    string State,
    DateTimeOffset? LastRunUtc,
    DateTimeOffset? LastSuccessUtc,
    int ConsecutiveFailures,
    long RunCount,
    double? LastDurationMs,
    int? LastHttpStatusCode,
    string? LastMessage,
    string? LastError)
{
    /// <summary>
    /// When this probe first appeared. A probe that has never run is explained by its start
    /// delay, so the watchdog needs to know how long it has had to make its first run - and
    /// that is only answerable from the moment it was registered.
    /// </summary>
    public DateTimeOffset RegisteredAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public static ProbeSnapshot NotStarted(string name) =>
        new(
            Name: name,
            Enabled: true,
            State: ProbeState.NeverRan,
            LastRunUtc: null,
            LastSuccessUtc: null,
            ConsecutiveFailures: 0,
            RunCount: 0,
            LastDurationMs: null,
            LastHttpStatusCode: null,
            LastMessage: null,
            LastError: null);
}
