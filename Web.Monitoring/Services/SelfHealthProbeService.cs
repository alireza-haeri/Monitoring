namespace Web.Monitoring.Services;

/// <summary>
/// Probe 1: calls this host's own <c>/health</c> on the configured interval.
/// <para>
/// It exercises the whole pipeline through the network instead of calling the state object
/// directly, which is what proves the monitor is actually reachable - a monitoring service
/// that has silently stopped listening is worse than no monitoring at all. The answer is
/// logged and nothing is written to the database, because the endpoint it calls already
/// reports all three probes to anyone who asks.
/// </para>
/// </summary>
public sealed class SelfHealthProbeService : MonitoredBackgroundService
{
    private readonly ProbeHttpClient _client;
    private readonly MonitoringOptions _options;

    public SelfHealthProbeService(
        MonitoringState state,
        ProbeHttpClient client,
        IOptions<MonitoringOptions> options,
        ILogger<SelfHealthProbeService> logger)
        : base(state, logger)
    {
        _client = client;
        _options = options.Value;
    }

    protected override string Name => "self-health";

    protected override ProbeOptions Options => _options.SelfHealth;

    protected override async Task<ProbeOutcome> RunOnceAsync(CancellationToken cancellationToken)
    {
        var response = await _client.GetAsync(Options, cancellationToken);
        var status = HealthReportDocument.TryReadStatus(response.Body) ?? "unknown";

        // Any answer at all counts as a success, including a 503: this probe asks whether
        // the host is listening, and it is the verdict reported in the body that says
        // whether the work is going well. Counting a 503 as a failure here would report
        // the same broken probe twice - once from the probe that failed, once from this
        // one reading the verdict it caused.
        Logger.LogInformation(
            "Self health answered HTTP {StatusCode} ({Status}) in {DurationMs:0}ms.",
            response.StatusCode, status, response.Duration.TotalMilliseconds);

        return new ProbeOutcome(response.StatusCode, $"HTTP {response.StatusCode} ({status})");
    }
}
