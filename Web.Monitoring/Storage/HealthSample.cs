namespace Web.Monitoring.Storage;

/// <summary>
/// One row of <c>dbo.HealthChecks</c>: the answer of one health probe at one moment.
/// <paramref name="Payload"/> keeps the whole report; <paramref name="Error"/> is set when
/// the probe never got a usable answer.
/// </summary>
public sealed record HealthSample(
    DateTime CheckedAtUtc,
    string Target,
    string Status,
    int? HttpStatusCode,
    int DurationMs,
    string? Payload,
    string? Error);
