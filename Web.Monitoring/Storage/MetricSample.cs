namespace Web.Monitoring.Storage;

/// <summary>One row of <c>dbo.MetricSamples</c>: a single metric, at a single moment.</summary>
public sealed record MetricSample(
    DateTime CollectedAtUtc,
    string MetricName,
    string? MetricType,
    string? Labels,
    double Value);
