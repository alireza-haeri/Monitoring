namespace Web.Monitoring.Services;

/// <summary>
/// Checks that every probe is still reporting, and restarts the ones that are not.
/// <para>
/// Every loop in this host already catches its own errors, so a probe that throws keeps looping.
/// What none of them can do is notice that they have stopped: a loop that died on a fault the
/// catch does not cover, or one whose start was refused, simply goes quiet - and a monitor with a
/// silently stopped probe reports Healthy while watching nothing. That is the failure this service
/// exists for, and it is the reason the check is made from outside the loops rather than inside
/// them.
/// </para>
/// <para>
/// The probe that watches this host is not its business: <c>self-health</c> is a single service
/// the host owns, not something the supervisor started, so there is nothing here to restart.
/// </para>
/// </summary>
public sealed class WatchdogService : BackgroundService
{
    private readonly ProjectRegistry _registry;
    private readonly MonitoringState _state;
    private readonly ProjectSupervisor _supervisor;
    private readonly ILogger<WatchdogService> _logger;

    public WatchdogService(
        ProjectRegistry registry,
        MonitoringState state,
        ProjectSupervisor supervisor,
        ILogger<WatchdogService> logger)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _supervisor = supervisor ?? throw new ArgumentNullException(nameof(supervisor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_registry.Host.WatchdogPollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await CheckAsync();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // The watchdog failing must not become a second failure: it logs and tries again.
                _logger.LogError(exception, "The watchdog could not complete its check; it will try again.");
            }
        }
    }

    private async Task CheckAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var host = _registry.Host;

        // Only probes the supervisor started are its business. Self-health is not in here, and
        // neither is a probe whose configuration has gone since the last reconciliation.
        var intervals = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);

        foreach (var descriptor in _registry.DesiredProbes())
        {
            intervals[descriptor.Key] = descriptor.Probe.Interval;
        }

        foreach (var probe in _state.Probes)
        {
            if (!intervals.TryGetValue(probe.Name, out var interval))
            {
                continue;
            }

            if (!ProbeWatchdog.IsStale(probe, interval, host.EffectiveStaleFactor, now))
            {
                continue;
            }

            var silence = probe.LastRunUtc is { } last ? (now - last).TotalSeconds : (now - probe.RegisteredAtUtc).TotalSeconds;

            _logger.LogError(
                "Probe {Probe} has not reported for {Silence:0}s, which is past its {Budget:0}s budget "
                + "(interval {Interval:0}s, factor {Factor}). Restarting it.",
                probe.Name, silence, ProbeWatchdog.Budget(interval, host.EffectiveStaleFactor).TotalSeconds,
                interval.TotalSeconds, host.EffectiveStaleFactor);

            await _supervisor.RestartProbeAsync(probe.Name);
        }
    }
}