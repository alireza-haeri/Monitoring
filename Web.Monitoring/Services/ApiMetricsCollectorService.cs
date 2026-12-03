namespace Web.Monitoring.Services;

/// <summary>
/// Probe 2: scrapes the API's <c>/metrics</c> on the configured interval and appends one row
/// per sample to <c>dbo.MetricSamples</c>. One row per metric and label set is the shape a
/// time-series panel in Grafana reads directly, so the row count follows the number of
/// series the API exposes, not the number of requests made.
/// </summary>
public sealed class ApiMetricsCollectorService : MonitoredBackgroundService
{
    private readonly ProbeHttpClient _client;
    private readonly MonitoringRepository _repository;
    private readonly MonitoringOptions _options;
    private readonly StorageState _storageState;

    public ApiMetricsCollectorService(
        MonitoringState state,
        ProbeHttpClient client,
        MonitoringRepository repository,
        StorageState storageState,
        IOptions<MonitoringOptions> options,
        ILogger<ApiMetricsCollectorService> logger)
        : base(state, logger)
    {
        _client = client;
        _repository = repository;
        _storageState = storageState;
        _options = options.Value;
    }

    protected override string Name => "api-metrics";

    protected override ProbeOptions Options => _options.ApiMetrics;

    protected override async Task<ProbeOutcome> RunOnceAsync(CancellationToken cancellationToken)
    {
        // The database is above the health-only rung. Storing more metric rows would push it over
        // the edge where it refuses writes entirely - and a refused write is what turned the last
        // build's /health into a 503 for weeks. The scrape is skipped rather than performed and
        // thrown away, so the API is not asked for data nobody will keep, and the run is recorded
        // as a success because the monitor is behaving exactly as configured: /health says so in
        // its storage section, and the capacity log says why.
        if (_storageState.MetricWritesPaused)
        {
            const string paused = "metric writes are paused by the capacity policy, so the scrape was skipped.";

            Logger.LogWarning(
                "Skipping the {Url} scrape: {Message} The database is at {Percent:0.#}% of its ceiling.",
                Options.Url, paused, _storageState.Capacity?.UsedPercentOfMax ?? 0);

            return new ProbeOutcome(200, paused);
        }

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
            "API metrics collected in {DurationMs:0}ms: {Message}.",
            response.Duration.TotalMilliseconds, message);

        return new ProbeOutcome(response.StatusCode, message);
    }
}
