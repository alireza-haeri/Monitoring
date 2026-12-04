using Web.Monitoring.Diagnostics;

namespace Web.Monitoring.Services;

/// <summary>
/// Reads one site's <c>/health</c> on the configured interval and appends one row per attempt
/// to that project's <c>dbo.HealthChecks</c>, labelled with the target it belongs to.
/// <para>
/// One instance runs per configured target of one project, so an API, a panel and a landing
/// page are each asked directly, on their own address, with their own interval and start delay.
/// Nothing here knows what kind of site it is probing: every target is asked the same question
/// and answers the same document, which is what lets one dashboard treat them alike - and what
/// keeps a site visible while a different one is down.
/// </para>
/// <para>
/// A target that never answers still produces a row (Status <c>Unreachable</c>), so a Grafana
/// panel draws a continuous line with a visible drop instead of a gap where the site was down:
/// the outage itself is the data.
/// </para>
/// </summary>
public sealed class HealthProbeService : MonitoredBackgroundService
{
    private const string UnreachableStatus = "Unreachable";
    private const string UnknownStatus = "Unknown";
    private const string UnparsableBodyError = "The response body is not a health report.";

    private readonly ProbeHttpClient _client;
    private readonly ProjectRegistry _registry;
    private readonly Func<string, ProjectStorage?> _storageLookup;
    private readonly string _projectName;
    private readonly string _target;

    public HealthProbeService(
        MonitoringState state,
        ProbeHttpClient client,
        ProjectRegistry registry,
        Func<string, ProjectStorage?> storageLookup,
        string projectName,
        string target,
        ILogger<HealthProbeService> logger)
        : base(state, logger)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _storageLookup = storageLookup ?? throw new ArgumentNullException(nameof(storageLookup));
        _projectName = projectName ?? throw new ArgumentNullException(nameof(projectName));
        _target = target ?? throw new ArgumentNullException(nameof(target));
    }

    protected override string Name => ProjectConfig.HealthProbeKey(_projectName, _target);

    protected override ProbeOptions Options
    {
        get
        {
            var project = _registry.Find(_projectName);
            if (project is null)
            {
                return ProbeOptions.CreateDisabled();
            }

            // Case-insensitive on purpose: SQL Server compares these labels that way by default,
            // so "Api" and "api" would be two probes writing rows one dashboard line treats as one.
            foreach (var target in project.HealthTargets)
            {
                if (string.Equals(target.Target?.Trim(), _target, StringComparison.OrdinalIgnoreCase))
                {
                    return target;
                }
            }

            return ProbeOptions.CreateDisabled();
        }
    }

    protected override async Task<ProbeOutcome> RunOnceAsync(CancellationToken cancellationToken)
    {
        var storage = _storageLookup(_projectName);

        if (storage is null)
        {
            return new ProbeOutcome(
                200, $"project '{_projectName}' has no storage engine running, so the check was skipped.", IsFailure: true);
        }

        var checkedAtUtc = DateTime.UtcNow;
        var startedAt = Stopwatch.GetTimestamp();
        var options = Options;

        ProbeResponse response;
        try
        {
            response = await _client.GetAsync(options, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            var elapsed = Stopwatch.GetElapsedTime(startedAt);
            await TryWriteUnreachableAsync(storage, checkedAtUtc, elapsed, exception, cancellationToken);
            throw;
        }

        var document = HealthReportDocument.TryParse(response.Body);

        // A target the monitor cannot read is a misconfiguration, not a status: a url pointing
        // at a site root that answers HTML, a proxy error page, a file that was never deployed.
        // The row keeps the body and the reason, and the run counts as failed.
        if (document?.Status is null)
        {
            await WriteRowAsync(
                storage, checkedAtUtc, UnknownStatus, response, UnparsableBodyError, cancellationToken);

            Logger.LogWarning(
                "{Target} ({Project}) answered HTTP {StatusCode} without a health report; check {Url}.",
                _target, _projectName, response.StatusCode, options.Url);

            return new ProbeOutcome(
                response.StatusCode, $"{_target} did not answer a health report.", IsFailure: true);
        }

        // The target's own verdict is data, not a failure of this probe: /health answers 503
        // while a site is unhealthy, and the row stores exactly what it said.
        await WriteRowAsync(storage, checkedAtUtc, document.Status, response, null, cancellationToken);

        Logger.LogInformation(
            "{Target} ({Project}) health answered HTTP {StatusCode} ({Status}) in {DurationMs:0}ms.",
            _target, _projectName, response.StatusCode, document.Status, response.Duration.TotalMilliseconds);

        return new ProbeOutcome(response.StatusCode, $"HTTP {response.StatusCode} ({document.Status})");
    }

    private Task WriteRowAsync(
        ProjectStorage storage,
        DateTime checkedAtUtc,
        string status,
        ProbeResponse response,
        string? error,
        CancellationToken cancellationToken) =>
        storage.Repository.WriteHealthCheckAsync(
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
        ProjectStorage storage,
        DateTime checkedAtUtc,
        TimeSpan elapsed,
        Exception exception,
        CancellationToken cancellationToken)
    {
        try
        {
            await storage.Repository.WriteHealthCheckAsync(
                new HealthSample(checkedAtUtc, _target, UnreachableStatus, null, ToMilliseconds(elapsed), null, exception.Message),
                cancellationToken);
        }
        catch (Exception writeException) when (!cancellationToken.IsCancellationRequested)
        {
            // The target is already down and the database is already refusing writes. Two faults
            // in one cycle, each of them repeating every interval: the first is reported in full
            // and the rest arrive as one line every fifteen minutes.
            FaultLog.Report(
                Logger,
                UnreachableKey(_projectName, _target),
                writeException,
                "The unreachable health row could not be stored.");
        }
    }

    /// <summary>
    /// The key a project's failed health write is filed under: per target, because one target's
    /// database being unreachable must not silence another target's report.
    /// </summary>
    private static string UnreachableKey(string projectName, string target) => "health-write:" + projectName + ":" + target;

    private static int ToMilliseconds(TimeSpan duration) => (int)Math.Round(duration.TotalMilliseconds);
}