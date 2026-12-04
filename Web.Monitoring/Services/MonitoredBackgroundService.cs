using Web.Monitoring.Diagnostics;

namespace Web.Monitoring.Services;

/// <summary>
/// The loop every probe shares: wait the configured start delay, run the probe, record what
/// happened, wait the interval, repeat.
/// <para>
/// A failed run is recorded and the loop continues. A probe that cannot reach its target, or
/// cannot reach its database, must never stop itself, must never stop the other probes and must
/// never stop the host: it stays alive and simply tries again, a little less often each time it
/// fails (<see cref="ProbeBackoff"/>).
/// </para>
/// <para>
/// The configuration is read on <em>every</em> iteration rather than captured once. That is what
/// lets an operator change an interval, a url or a token in the admin panel and have it take
/// effect on the next run instead of at the next restart - and it is why a probe whose project
/// was deleted parks and reports itself, instead of throwing at a url that no longer exists.
/// </para>
/// </summary>
public abstract class MonitoredBackgroundService : BackgroundService
{
    /// <summary>How long a probe with nothing to do waits before looking at its configuration again.</summary>
    private static readonly TimeSpan ParkInterval = TimeSpan.FromSeconds(30);

    private readonly MonitoringState _state;
    private string? _parkedReason;
    private bool _firstRun = true;

    protected MonitoredBackgroundService(MonitoringState state, ILogger logger)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        Logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>The name this probe reports under, in the logs and on <c>/health</c>.</summary>
    protected abstract string Name { get; }

    /// <summary>What this probe calls and how often, read fresh on every iteration.</summary>
    protected abstract ProbeOptions Options { get; }

    /// <summary>
    /// A single run. Throwing is expected behaviour, not a bug: the base class turns it into a
    /// recorded failure and the next attempt follows at the back-off delay.
    /// </summary>
    protected abstract Task<ProbeOutcome> RunOnceAsync(CancellationToken cancellationToken);

    protected ILogger Logger { get; }

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _state.Register(Name);

        while (!stoppingToken.IsCancellationRequested)
        {
            var options = Options;

            if (!options.Enabled)
            {
                _state.RecordDisabled(Name);
                await ParkAsync("is switched off", stoppingToken);
                continue;
            }

            if (!options.HasUrl)
            {
                _state.RecordNotConfigured(Name);
                await ParkAsync("is enabled but has no url, so nothing will be called", stoppingToken);
                continue;
            }

            // It has work to do again: forget that it was ever parked, so the next park is worth
            // saying out loud rather than being assumed.
            _parkedReason = null;

            if (_firstRun)
            {
                _firstRun = false;

                if (options.InitialDelay > TimeSpan.Zero)
                {
                    Logger.LogInformation(
                        "Probe {Probe} starts in {Delay}s and then runs every {Interval}s.",
                        Name, options.InitialDelay.TotalSeconds, options.Interval.TotalSeconds);

                    if (!await DelayAsync(options.InitialDelay, stoppingToken))
                    {
                        return;
                    }
                }
            }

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

                    // Only the success path knows the loop is working again, and only a line that
                    // says so tells an operator the fault they stopped seeing was fixed rather
                    // than simply stopped being logged.
                    FaultLog.Recovered(Logger, Name);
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

                // One dead database used to mean one sixty-line stack trace per probe per
                // interval, forever. The first failure is reported in full, the same failure after
                // it is one line every fifteen minutes, and the recovery is a line of its own.
                FaultLog.Report(
                    Logger,
                    Name,
                    exception,
                    "Probe {Probe} failed; the next attempt is in {Delay:0.#}s.",
                    Name, ProbeBackoff.NextDelay(_state.FailureCount(Name), options.Interval).TotalSeconds);
            }

            var retry = ProbeBackoff.NextDelay(_state.FailureCount(Name), options.Interval);
            if (!await DelayAsync(retry, stoppingToken))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Says once that the probe has nothing to do, then waits. Repeating the same warning every
    /// thirty seconds would bury the log line that matters.
    /// </summary>
    private async Task ParkAsync(string reason, CancellationToken stoppingToken)
    {
        if (_parkedReason is null)
        {
            _parkedReason = reason;
            Logger.LogInformation("Probe {Probe} {Reason}.", Name, reason);
        }

        await DelayAsync(ParkInterval, stoppingToken);
    }

    /// <summary>Waits, and reports whether the wait ended by choice or by shutdown.</summary>
    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        if (delay <= TimeSpan.Zero)
        {
            return !stoppingToken.IsCancellationRequested;
        }

        try
        {
            await Task.Delay(delay, stoppingToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}