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
