namespace Web.Monitoring.Services;

/// <summary>
/// What one run produced. <paramref name="IsFailure"/> covers the case where the target
/// answered but the answer is unusable (a 500 from <c>/metrics</c>, an empty scrape): the
/// run is a failure without an exception ever being thrown.
/// </summary>
public sealed record ProbeOutcome(int HttpStatusCode, string Message, bool IsFailure = false);
