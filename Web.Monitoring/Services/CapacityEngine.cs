using Web.Monitoring.Diagnostics;

namespace Web.Monitoring.Services;

/// <summary>
/// Measures every database on an interval and acts on what it finds.
/// <para>
/// This is the component that replaces a hard-coded size with a measurement. Every few minutes it
/// asks SQL Server how much space the database holds and how much it is allowed to grow, works out
/// which rung of the ladder that puts it on, and then does exactly one of four things: nothing,
/// ask for a compaction, pause the heavy writes, or delete the oldest rows in batches.
/// </para>
/// <para>
/// It also listens. A refused write rings the bell in <see cref="MaintenanceCoordinator"/>, so a
/// database that fills up between two polls is measured immediately instead of up to
/// <c>Capacity:PollMinutes</c> minutes later - and those minutes are exactly where the previous
/// build lost weeks.
/// </para>
/// </summary>
public sealed class CapacityEngine : BackgroundService
{
    private readonly MaintenanceRepository _repository;
    private readonly MaintenanceCoordinator _coordinator;
    private readonly StorageState _state;
    private readonly CapacityOptions _options;
    private readonly CompactionOptions _compaction;
    private readonly string _projectName;
    private readonly ILogger<CapacityEngine> _logger;

    public CapacityEngine(ProjectStorage project, ILogger<CapacityEngine> logger)
    {
        ArgumentNullException.ThrowIfNull(project);

        _repository = project.Maintenance;
        _coordinator = project.Coordinator;
        _state = project.State;
        _options = project.Project.Capacity;
        _compaction = project.Project.Compaction;
        _projectName = project.Project.Name;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation(
                "The capacity engine is disabled (Monitoring:Capacity:Enabled). Retention and compaction still run on their "
                + "schedules, but nothing reacts to how full the database is.");
            return;
        }

        _logger.LogInformation(
            "Capacity engine measuring every {Interval:0.#} minute(s) at thresholds {CompactEarly}/{Trim}/{HealthOnly}/{Emergency}% of the ceiling, "
            + "budget {Budget}% of it.",
            _options.PollInterval.TotalMinutes,
            _options.OrderedThresholds.CompactEarly,
            _options.OrderedThresholds.Trim,
            _options.OrderedThresholds.HealthOnly,
            _options.OrderedThresholds.Emergency,
            _options.EffectiveBudgetTargetPercent);

        // The first measurement happens straight away: a monitor that has just been deployed onto
        // a database that is already full should say so in seconds, not after one interval.
        while (!stoppingToken.IsCancellationRequested)
        {
            await MeasureAndReactAsync(stoppingToken);
            await _coordinator.WaitCapacityAsync(_options.PollInterval, stoppingToken);
        }
    }

    /// <summary>
    /// The key an unreachable database is filed under. Per project, because one project's database
    /// being down is not another project's business and must not silence its report.
    /// </summary>
    private static string UnreachableKey(string projectName) => "capacity:" + projectName;

    private async Task MeasureAndReactAsync(CancellationToken cancellationToken)
    {
        CapacitySnapshot snapshot;

        try
        {
            snapshot = await _repository.ReadCapacityAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // An unreachable database is not a reason to stop measuring: it is the one moment the
            // measurement matters most, so the loop keeps going and the failure is reported.
            _state.ReportCapacityUnavailable(DateTimeOffset.UtcNow);
            _state.ReportError("capacity", exception.Message);

            FaultLog.Report(
                _logger,
                UnreachableKey(_projectName),
                exception,
                "The database could not be measured; the previous reading stands and the next attempt is in {Interval}.",
                _options.PollInterval.TotalMinutes);

            return;
        }

        _state.ReportCapacity(snapshot);
        FaultLog.Recovered(_logger, UnreachableKey(_projectName));

        switch (snapshot.Level)
        {
            case CapacityLevel.Emergency:
                _logger.LogError(
                    "{Database} is at {Percent:0.#}% of its {Max} MB ceiling ({Used} MB used, {Headroom} MB of budget left). "
                    + "Deleting the oldest raw rows in batches.",
                    snapshot.DatabaseName, snapshot.UsedPercentOfMax, snapshot.MaxMb, snapshot.UsedMb, snapshot.HeadroomMb);
                await PurgeToSafetyAsync(snapshot, cancellationToken);
                break;

            case CapacityLevel.HealthOnly:
                _logger.LogWarning(
                    "{Database} is at {Percent:0.#}% of its {Max} MB ceiling: metric writes are paused and only health rows "
                    + "are stored until it falls back below {Threshold}%.",
                    snapshot.DatabaseName, snapshot.UsedPercentOfMax, snapshot.MaxMb, _options.OrderedThresholds.HealthOnly);
                break;

            case CapacityLevel.Trim:
                _logger.LogWarning(
                    "{Database} is at {Percent:0.#}% of its {Max} MB ceiling: retention is shortened and heavy scrapes pause.",
                    snapshot.DatabaseName, snapshot.UsedPercentOfMax, snapshot.MaxMb);
                RequestCompaction();
                break;

            case CapacityLevel.CompactEarly:
                _logger.LogInformation(
                    "{Database} is at {Percent:0.#}% of its {Max} MB ceiling: compaction is being asked to run ahead of its schedule.",
                    snapshot.DatabaseName, snapshot.UsedPercentOfMax, snapshot.MaxMb);
                RequestCompaction();
                break;

            default:
                _logger.LogDebug(
                    "{Database} is at {Percent:0.#}% of its {Max} MB ceiling; {Used} MB used, {Headroom} MB of budget left.",
                    snapshot.DatabaseName, snapshot.UsedPercentOfMax, snapshot.MaxMb, snapshot.UsedMb, snapshot.HeadroomMb);
                break;
        }

        foreach (var note in snapshot.Notes)
        {
            _logger.LogInformation("{Note}", note);
        }
    }

    /// <summary>
    /// Asks for a compaction, when the configuration lets the ladder trigger one at all. The
    /// request is merged rather than queued, so a database that stays high produces one pass, not
    /// one per poll.
    /// </summary>
    private void RequestCompaction()
    {
        if (!_compaction.TriggerOnCapacity)
        {
            return;
        }

        _coordinator.RequestCompaction(CompactionTrigger.Capacity);
    }

    private async Task PurgeToSafetyAsync(CapacitySnapshot snapshot, CancellationToken cancellationToken)
    {
        // Purging stops one rung below where it started, so the database does not sit exactly on
        // the emergency threshold and be pushed back over it by the next scrape.
        var stopBelowPercent = _options.OrderedThresholds.HealthOnly;

        try
        {
            var result = await _repository.EmergencyPurgeAsync(stopBelowPercent, cancellationToken);
            _state.ReportEmergencyPurge(result);

            if (result.Status != CompactionTrigger.Status.Failed)
            {
                _logger.LogWarning(
                    "Emergency purge finished: {Deleted} raw rows deleted in {Batches} batches ({Status}). {Message}",
                    result.RawDeleted, result.Spans, result.Status, result.Message);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown.
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _state.ReportError("emergency-purge", exception.Message);
            _logger.LogError(exception, "The emergency purge could not run.");
        }
    }
}