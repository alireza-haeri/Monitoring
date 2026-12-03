namespace Web.Monitoring.Services;

/// <summary>
/// Reads one site's <c>/health</c> on the configured interval and appends one row per
/// attempt to <c>dbo.HealthChecks</c>, labelled with the target it belongs to.
/// <para>
/// One instance runs per entry of <c>Monitoring:HealthTargets</c>, so the API, the panel and
/// the landing page are each asked directly, on their own address, with their own interval
/// and start delay. Nothing here knows what kind of site it is probing: every target is
/// asked the same question and answers the same document, which is what lets one dashboard
/// treat them alike - and what keeps a site visible while a different one is down.
/// </para>
/// <para>
/// A target that never answers still produces a row (Status <c>Unreachable</c>), so a Grafana
/// panel draws a continuous line with a visible drop instead of a gap where the site was
/// down: the outage itself is the data.
/// </para>
/// </summary>
public sealed class HealthProbeService : MonitoredBackgroundService
{
    private const string UnreachableStatus = "Unreachable";
    private const string UnknownStatus = "Unknown";
    private const string UnparsableBodyError = "The response body is not a health report.";

    private readonly ProbeOptions _options;
    private readonly string _target;
    private readonly ProbeHttpClient _client;
    private readonly MonitoringRepository _repository;

    public HealthProbeService(
        MonitoringState state,
        ProbeHttpClient client,
        MonitoringRepository repository,
        ILogger<HealthProbeService> logger,
        ProbeOptions options)
        : base(state, logger)
    {
        _options = options;
        _client = client;
        _repository = repository;
        // The host refuses an entry without a target name before it gets here; the fallback
        // only keeps a hand-built instance honest in its logs.
        _target = TargetNameOf(options) ?? "(unnamed)";
    }

    /// <summary>
    /// The label this target's rows carry in <c>dbo.HealthChecks</c>, or null when the entry
    /// does not name one. Without it the rows could not be told apart, so the host ignores
    /// such an entry and says so at startup, rather than storing everything under one name.
    /// </summary>
    public static string? TargetNameOf(ProbeOptions options) =>
        string.IsNullOrWhiteSpace(options.Target) ? null : options.Target.Trim();

    protected override string Name => "health:" + _target;

    protected override ProbeOptions Options => _options;

    protected override async Task<ProbeOutcome> RunOnceAsync(CancellationToken cancellationToken)
    {
        var checkedAtUtc = DateTime.UtcNow;
        var startedAt = Stopwatch.GetTimestamp();

        ProbeResponse response;
        try
        {
            response = await _client.GetAsync(Options, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            var elapsed = Stopwatch.GetElapsedTime(startedAt);
            await TryWriteUnreachableAsync(checkedAtUtc, elapsed, exception, cancellationToken);
            throw;
        }

        var document = HealthReportDocument.TryParse(response.Body);

        // A target the monitor cannot read is a misconfiguration, not a status: a url pointing
        // at a site root that answers HTML, a proxy error page, a file that was never
        // deployed. The row keeps the body and the reason, and the run counts as failed.
        if (document?.Status is null)
        {
            await WriteRowAsync(
                checkedAtUtc, UnknownStatus, response, UnparsableBodyError, cancellationToken);

            Logger.LogWarning(
                "{Target} answered HTTP {StatusCode} without a health report; check {Url}.",
                _target, response.StatusCode, Options.Url);

            return new ProbeOutcome(
                response.StatusCode, $"{_target} did not answer a health report.", IsFailure: true);
        }

        // The target's own verdict is data, not a failure of this probe: /health answers 503
        // while a site is unhealthy, and the row stores exactly what it said.
        await WriteRowAsync(checkedAtUtc, document.Status, response, null, cancellationToken);

        Logger.LogInformation(
            "{Target} health answered HTTP {StatusCode} ({Status}) in {DurationMs:0}ms.",
            _target, response.StatusCode, document.Status, response.Duration.TotalMilliseconds);

        return new ProbeOutcome(response.StatusCode, $"HTTP {response.StatusCode} ({document.Status})");
    }

    private Task WriteRowAsync(
        DateTime checkedAtUtc,
        string status,
        ProbeResponse response,
        string? error,
        CancellationToken cancellationToken) =>
        _repository.WriteHealthCheckAsync(
            new HealthSample(
                checkedAtUtc,
                _target,
                status,
                response.StatusCode,
                ToMilliseconds(response.Duration),
                response.Body,
                error),
            cancellationToken);

    /// <summary>
    /// Records the attempt that never reached the site. Failing to store it must not hide the
    /// original error, so the write error is logged and swallowed.
    /// </summary>
    private async Task TryWriteUnreachableAsync(
        DateTime checkedAtUtc,
        TimeSpan elapsed,
        Exception exception,
        CancellationToken cancellationToken)
    {
        try
        {
            await _repository.WriteHealthCheckAsync(
                new HealthSample(checkedAtUtc, _target, UnreachableStatus, null, ToMilliseconds(elapsed), null, exception.Message),
                cancellationToken);
        }
        catch (Exception writeException) when (!cancellationToken.IsCancellationRequested)
        {
            Logger.LogError(writeException, "The unreachable health row could not be stored.");
        }
    }

    private static int ToMilliseconds(TimeSpan duration) => (int)Math.Round(duration.TotalMilliseconds);
}
