namespace Web.Monitoring.Services;

/// <summary>
/// Runs the compaction passes: summarise the raw rows that have outlived their retention, delete
/// them, and delete the summaries that have outlived their layer.
/// <para>
/// Three things decide when a pass runs, because a schedule alone is what let the previous build
/// fill a database. The <b>schedule</b> fires at the configured UTC hours - several a day, so a
/// pass never has to swallow more than a few hours of backlog. A <b>request</b> fires immediately:
/// a refused write, an operator pressing the button, or the capacity ladder. And a <b>catch-up</b>
/// fires when the previous pass left work behind, so a pass that ran out of its span budget
/// finishes instead of waiting for the next hour.
/// </para>
/// <para>
/// A pass is bounded by <c>Storage:MaxSpansPerPass</c> and is resumable: it works in spans, each
/// span committed on its own, and the next pass picks up at the oldest raw row that is still
/// there. A crash, a shutdown or a timeout therefore costs work, never data.
/// </para>
/// </summary>
public sealed class CompactionEngine : BackgroundService
{
    /// <summary>How long the engine waits after start-up before asking for the first pass.</summary>
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);

    private readonly CompactionPlanner _planner;
    private readonly MaintenanceRepository _repository;
    private readonly MaintenanceCoordinator _coordinator;
    private readonly StorageState _state;
    private readonly CompactionOptions _options;
    private readonly ILogger<CompactionEngine> _logger;

    private DateTime? _lastPassCompletedUtc;
    private DateTime? _lastScheduledHourUtc;
    private bool _lastPassLeftWork;

    public CompactionEngine(
        CompactionPlanner planner,
        MaintenanceRepository repository,
        MaintenanceCoordinator coordinator,
        StorageState state,
        IOptions<CompactionOptions> options,
        ILogger<CompactionEngine> logger)
    {
        _planner = planner;
        _repository = repository;
        _coordinator = coordinator;
        _state = state;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation(
                "Compaction is disabled (Monitoring:Compaction:Enabled). Raw rows are only ever appended, so the database "
                + "grows for as long as it is given.");
            return;
        }

        var hours = _options.EffectiveRunAtHoursUtc;

        if (hours.Count == 0)
        {
            _logger.LogWarning(
                "Monitoring:Compaction has no usable UTC hour, so scheduled passes never fire. Only requests and catch-up "
                + "runs will happen.");
        }
        else if (_options.UsesLegacySingleHour)
        {
            _logger.LogInformation(
                "Monitoring:Compaction:RunAtHourUtc (the single-hour setting) is still in use; "
                + "Monitoring:Compaction:RunAtHoursUtc accepts a list and is the one to move to.");
        }

        _logger.LogInformation(
            "Compaction runs at {Hours} UTC, checks every {Poll} minute(s), and waits at least {MinInterval} between passes "
            + "unless a write was refused.",
            hours.Count == 0 ? "(no scheduled hour)" : string.Join(", ", hours),
            _options.PollInterval.TotalMinutes,
            _options.MinInterval.TotalMinutes);

        // Let the probes make their first runs before the first pass competes with them, then ask
        // for one: a monitor deployed onto a database that already has weeks of backlog should
        // begin draining it straight away rather than at the next scheduled hour.
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Requested through the coordinator rather than run inline: the host stays free to answer
        // /health while the first measurement and the first pass are still going, and the pass
        // itself is what creates the schema it needs, so nothing else has to do it first.
        _coordinator.RequestStartupCompaction();

        while (!stoppingToken.IsCancellationRequested)
        {
            var nowUtc = DateTime.UtcNow;
            var trigger = ResolveTrigger(nowUtc);

            if (trigger is not null)
            {
                await RunPassAsync(trigger, nowUtc, stoppingToken);
            }

            await _coordinator.WaitCompactionAsync(_options.PollInterval, stoppingToken);
        }
    }

    /// <summary>
    /// Decides whether a pass runs now, and on whose authority. Returns null when there is nothing
    /// to do, which is the common answer: a poll that finds no work must not spend a database
    /// round trip every fifteen minutes to say so.
    /// </summary>
    private string? ResolveTrigger(DateTime nowUtc)
    {
        if (_coordinator.TryTakeCompactionRequest(out var requested))
        {
            var minIntervalElapsed =
                _lastPassCompletedUtc is null || nowUtc - _lastPassCompletedUtc.Value >= _options.MinInterval;

            // A refused write, a manual request and the start-up pass are answered immediately. A
            // capacity request is held back when a pass ran recently: the ladder asks again at its
            // next poll, so dropping this one costs nothing and stops a full database from being
            // compacted every few minutes forever.
            if (requested is CompactionTrigger.WriteFault
                or CompactionTrigger.Manual
                or CompactionTrigger.Startup
                or CompactionTrigger.Schedule
                || minIntervalElapsed)
            {
                return requested;
            }

            _logger.LogDebug(
                "A compaction request is being held back: the last pass finished less than {MinInterval} ago.",
                _options.MinInterval.TotalMinutes);
        }

        var hours = _options.EffectiveRunAtHoursUtc;

        if (hours.Count > 0 && hours.Contains(nowUtc.Hour))
        {
            var hourUtc = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, 0, 0, DateTimeKind.Utc);

            if (_lastScheduledHourUtc != hourUtc)
            {
                _lastScheduledHourUtc = hourUtc;
                return CompactionTrigger.Schedule;
            }
        }

        if (_lastPassCompletedUtc is null || nowUtc - _lastPassCompletedUtc.Value >= _options.MinInterval)
        {
            if (_lastPassLeftWork
                || CapacityLevel.IsAtOrAbove(_state.Capacity?.Level, CapacityLevel.CompactEarly))
            {
                return CompactionTrigger.Event;
            }
        }

        return null;
    }

    private async Task RunPassAsync(string trigger, DateTime plannedAtUtc, CancellationToken cancellationToken)
    {
        MaintenancePlan plan;

        try
        {
            plan = _planner.Build(plannedAtUtc, _state.Capacity?.Level);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A policy that cannot be resolved must not stop the loop: the raw rows wait, the
            // probes keep running, and the reason is in the log.
            _logger.LogError(exception, "The retention policy could not be turned into a plan; no pass will run until it can.");
            _state.ReportError("planner", exception.Message);
            return;
        }

        foreach (var warning in plan.Warnings)
        {
            _logger.LogWarning("{Warning}", warning);
        }

        if (!plan.HasWork)
        {
            _logger.LogDebug("No retention rule produced any work, so no pass ran.");
            _lastPassCompletedUtc = DateTime.UtcNow;
            _lastPassLeftWork = false;
            return;
        }

        _logger.LogInformation(
            "Compaction pass ({Trigger}) starting: {Jobs} job(s), {Purges} summary purge(s), level {Level}.",
            trigger, plan.Jobs.Count, plan.Purges.Count, plan.CapacityLevel);

        // A pass has a hard ceiling. Without one, a database that grows faster than it can be
        // compacted would keep the loop busy forever and the probes would wait behind it.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.PassTimeout);

        try
        {
            var run = await _repository.RunPassAsync(plan, trigger, timeout.Token);
            _state.ReportCompaction(run);
            _lastPassCompletedUtc = DateTime.UtcNow;
            _lastPassLeftWork = run.RawDeleted > 0 || run.RollupsInserted > 0 || run.Status == CompactionTrigger.Status.Partial;

            if (run.Status == CompactionTrigger.Status.Failed)
            {
                _logger.LogError(
                    "Compaction pass ({Trigger}) failed after {Elapsed:0}ms: {Message}",
                    trigger, run.ElapsedMilliseconds, run.Message);
            }
            else
            {
                _logger.LogInformation(
                    "Compaction pass ({Trigger}) finished in {Elapsed:0}ms with status {Status}: {Deleted} raw rows deleted, "
                    + "{Inserted} summaries written, {Spans} span(s). {Message}",
                    trigger, run.ElapsedMilliseconds, run.Status, run.RawDeleted, run.RollupsInserted, run.Spans, run.Message);
            }

            await TryShrinkAsync(run, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Compaction pass ({Trigger}) stopped with the host.", trigger);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _state.ReportError("compaction", exception.Message);
            _logger.LogError(exception, "Compaction pass ({Trigger}) threw.", trigger);
        }
    }

    /// <summary>
    /// Gives space back to the operating system after a pass that deleted enough to be worth it -
    /// when the configuration asks for it. Deleting rows never shrinks a file on its own, which is
    /// half of why the previous build's database stayed at a gigabyte long after it had been
    /// cleaned.
    /// </summary>
    private async Task TryShrinkAsync(CompactionRunSnapshot run, CancellationToken cancellationToken)
    {
        if (!_options.ShrinkAfterCompaction
            || run.RawDeleted < _options.ShrinkMinimumDeletedRows
            || run.Status == CompactionTrigger.Status.Failed)
        {
            return;
        }

        try
        {
            _logger.LogInformation(
                "Shrinking the data files after deleting {Deleted} rows. This can take a while and is often refused on shared hosting.",
                run.RawDeleted);

            await _repository.ShrinkDataFilesAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown.
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "The shrink did not complete; the database keeps the space it has.");
        }
    }
}