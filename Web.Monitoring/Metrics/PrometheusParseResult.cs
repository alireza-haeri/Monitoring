namespace Web.Monitoring.Metrics;

/// <summary>Everything one scrape produced, plus how many lines were not understood.</summary>
public sealed record PrometheusParseResult(IReadOnlyList<MetricSample> Samples, int SkippedLines);
