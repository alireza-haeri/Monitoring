namespace Web.Monitoring.Services;

/// <summary>
/// The loop every probe shares: wait the configured start delay, run the probe, record
/// what happened, wait the interval, repeat.
/// <para>
/// A failed run is recorded and the loop continues. A probe that cannot reach its target,
/// or cannot reach the database, must never stop itself, must never stop the other probes
/// and must never stop the host: it stays alive and simply tries again at the interval.
/// </para>
/// </summary>
public abstract class MonitoredBackgroundService : BackgroundService
{
    private readonly MonitoringState _state;

    protected MonitoredBackgroundService(MonitoringState state, ILogger logger)
    {
        _state = state;
        Logger = logger;
    }

    /// <summary>The name this probe reports under, in the logs and on <c>/health</c>.</summary>
    protected abstract string Name { get; }

    protected abstract ProbeOptions Options { get; }

    /// <summary>
    /// A single run. Throwing is expected behaviour, not a bug: the base class turns it
    /// into a recorded failure and the next attempt follows at the interval.
    /// </summary>
    protected abstract Task<ProbeOutcome> RunOnceAsync(CancellationToken cancellationToken);

    protected ILogger Logger { get; }

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _state.Register(Name);

        if (!Options.Enabled)
        {
            _state.RecordDisabled(Name);
            Logger.LogInformation("Probe {Probe} is disabled by configuration.", Name);
            return;
        }

        if (!Options.HasUrl)
        {
            _state.RecordNotConfigured(Name);
            Logger.LogWarning("Probe {Probe} is enabled but has no url configured, so nothing will be called.", Name);
            return;
        }

        if (Options.InitialDelay > TimeSpan.Zero)
        {
            Logger.LogInformation(
                "Probe {Probe} starts in {Delay}s and then runs every {Interval}s.",
                Name, Options.InitialDelay.TotalSeconds, Options.Interval.TotalSeconds);
        }

        await DelayAsync(Options.InitialDelay, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            var startedAt = Stopwatch.GetTimestamp();
            var elapsed = TimeSpan.Zero;

            try
            {
                var outcome = await RunOnceAsync(stoppingToken);
                elapsed = Stopwatch.GetElapsedTime(startedAt);

                if (outcome.IsFailure)
                {
                    _state.RecordFailure(Name, elapsed, outcome.HttpStatusCode, outcome.Message);
                }
                else
                {
                    _state.RecordSuccess(Name, elapsed, outcome.HttpStatusCode, outcome.Message);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Shutdown, not a failure: leave the state as the last real run left it.
                break;
            }
            catch (Exception exception)
            {
                if (elapsed == TimeSpan.Zero)
                {
                    elapsed = Stopwatch.GetElapsedTime(startedAt);
                }

                _state.RecordFailure(Name, elapsed, null, exception.Message);
                Logger.LogError(exception, "Probe {Probe} failed; the next attempt is in {Interval}s.", Name, Options.Interval.TotalSeconds);
            }

            await DelayAsync(Options.Interval, stoppingToken);
        }
    }

    /// <summary>Waits, but treats a shutdown as "stop waiting" rather than as an error.</summary>
    private static async Task DelayAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        if (delay <= TimeSpan.Zero)
        {
            return;
        }

        try
        {
            await Task.Delay(delay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // The loop condition ends the run.
        }
    }
}
