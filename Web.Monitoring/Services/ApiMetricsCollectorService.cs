namespace Web.Monitoring.Services;

/// <summary>
/// Probe 2: scrapes Web.Api's <c>/metrics</c> on the configured interval and appends one row
/// per sample to <c>dbo.MetricSamples</c>. One row per metric and label set is the shape a
/// time-series panel in Grafana reads directly, so the row count follows the number of
/// series the API exposes, not the number of requests made.
/// </summary>
public sealed class ApiMetricsCollectorService : MonitoredBackgroundService
{
    private readonly ProbeHttpClient _client;
    private readonly MonitoringRepository _repository;
    private readonly MonitoringOptions _options;

    public ApiMetricsCollectorService(
        MonitoringState state,
        ProbeHttpClient client,
        MonitoringRepository repository,
        IOptions<MonitoringOptions> options,
        ILogger<ApiMetricsCollectorService> logger)
        : base(state, logger)
    {
        _client = client;
        _repository = repository;
        _options = options.Value;
    }

    protected override string Name => "api-metrics";

    protected override ProbeOptions Options => _options.ApiMetrics;

    protected override async Task<ProbeOutcome> RunOnceAsync(CancellationToken cancellationToken)
    {
        // The moment the run started, exactly as the health probe stamps its rows.
        var collectedAtUtc = DateTime.UtcNow;
        var response = await _client.GetAsync(Options, cancellationToken);

        if (response.StatusCode != (int)HttpStatusCode.OK)
        {
            // 429 is the usual one here: the API rate limits per IP, and a probe that
            // ignores the budget is answered with a rejection instead of a scrape.
            return new ProbeOutcome(response.StatusCode, $"{Options.Url} answered HTTP {response.StatusCode}.", IsFailure: true);
        }

        var parsed = PrometheusTextParser.Parse(response.Body, collectedAtUtc);
        if (parsed.Samples.Count == 0)
        {
            return new ProbeOutcome(response.StatusCode, $"{Options.Url} returned no usable metric sample.", IsFailure: true);
        }

        await _repository.WriteMetricsAsync(parsed.Samples, cancellationToken);

        var message = parsed.SkippedLines == 0
            ? $"stored {parsed.Samples.Count} samples"
            : $"stored {parsed.Samples.Count} samples, skipped {parsed.SkippedLines} lines";

        Logger.LogInformation(
            "Web.Api metrics collected in {DurationMs:0}ms: {Message}.",
            response.Duration.TotalMilliseconds, message);

        return new ProbeOutcome(response.StatusCode, message);
    }
}
