namespace Web.Monitoring.Http;

/// <summary>What a probe got back: the status, the body, and how long it took.</summary>
public sealed record ProbeResponse(int StatusCode, string Body, TimeSpan Duration);
