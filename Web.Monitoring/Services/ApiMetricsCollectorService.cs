namespace Web.Monitoring.Services;

/// <summary>
/// Scrapes one project's <c>/metrics</c> on its configured interval and appends one row per
/// sample to that project's <c>dbo.MetricSamples</c>. One row per metric and label set is the
/// shape a time-series panel reads directly, so the row count follows the number of series the
/// API exposes, not the number of requests made.
/// <para>
/// One instance runs per project, started by <see cref="ProjectSupervisor"/> when the project
/// appears in the configuration and stopped when it goes away. The configuration is read on
/// every run, so a changed interval, url or token applies to the next scrape without a restart.
/// </para>
/// </summary>
public sealed class ApiMetricsCollectorService : MonitoredBackgroundService
{
    private readonly ProbeHttpClient _client;
    private readonly ProjectRegistry _registry;
    private readonly Func<string, ProjectStorage?> _storageLookup;
    private readonly string _projectName;

    public ApiMetricsCollectorService(
        MonitoringState state,
        ProbeHttpClient client,
        ProjectRegistry registry,
        Func<string, ProjectStorage?> storageLookup,
        string projectName,
        ILogger<ApiMetricsCollectorService> logger)
        : base(state, logger)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _storageLookup = storageLookup ?? throw new ArgumentNullException(nameof(storageLookup));
        _projectName = projectName ?? throw new ArgumentNullException(nameof(projectName));
    }

    protected override string Name => ProjectConfig.MetricProbeKey(_projectName);

    protected override ProbeOptions Options =>
        _registry.Find(_projectName)?.MetricProbe ?? ProbeOptions.CreateDisabled();

    protected override async Task<ProbeOutcome> RunOnceAsync(CancellationToken cancellationToken)
    {
        // The project's own storage engine, resolved on every run: it is rebuilt when the
        // operator changes a storage setting, and the scrape must write to the new one rather
        // than to a repository that has already been thrown away.
        var storage = _storageLookup(_projectName);

        if (storage is null)
        {
            return new ProbeOutcome(
                200, $"project '{_projectName}' has no storage engine running, so the scrape was skipped.", IsFailure: true);
        }

        // The database is above the health-only rung. Storing more metric rows would push it
        // over the edge where it refuses writes entirely, and a refused write is what turned the
        // last build's /health into a 503 for weeks. The scrape is skipped rather than performed
        // and thrown away, so the API is not asked for data nobody will keep - and the run is
        // recorded as a success, because the monitor is behaving exactly as configured.
        if (storage.State.MetricWritesPaused)
        {
            const string paused = "metric writes are paused by the capacity policy, so the scrape was skipped.";

            Logger.LogWarning(
                "Skipping the {Url} scrape: {Message} The database is at {Percent:0.#}% of its ceiling.",
                Options.Url, paused, storage.State.Capacity?.UsedPercentOfMax ?? 0);

            return new ProbeOutcome(200, paused);
        }

        // The moment the run started, exactly as the health probe stamps its rows.
        var collectedAtUtc = DateTime.UtcNow;
        var response = await _client.GetAsync(Options, cancellationToken);

        if (response.StatusCode != (int)HttpStatusCode.OK)
        {
            // 429 is the usual one here: the API rate limits per IP, and a probe that ignores
            // the budget is answered with a rejection instead of a scrape.
            return new ProbeOutcome(
                response.StatusCode, $"{Options.Url} answered HTTP {response.StatusCode}.", IsFailure: true);
        }

        var parsed = PrometheusTextParser.Parse(response.Body, collectedAtUtc);
        if (parsed.Samples.Count == 0)
        {
            return new ProbeOutcome(response.StatusCode, $"{Options.Url} returned no usable metric sample.", IsFailure: true);
        }

        await storage.Repository.WriteMetricsAsync(parsed.Samples, cancellationToken);

        var message = parsed.SkippedLines == 0
            ? $"stored {parsed.Samples.Count} samples"
            : $"stored {parsed.Samples.Count} samples, skipped {parsed.SkippedLines} lines";

        Logger.LogInformation(
            "API metrics for {Project} collected in {DurationMs:0}ms: {Message}.",
            _projectName, response.Duration.TotalMilliseconds, message);

        return new ProbeOutcome(response.StatusCode, message);
    }
}