namespace Web.Monitoring.Services;

/// <summary>
/// Keeps the running loops in step with the configuration: one probe per configured target, one
/// storage engine per active project, and nothing else.
/// <para>
/// This is what replaces "one hosted service per entry, decided at start-up". A probe used to be
/// created once, from whatever appsettings said, and adding a fourth site meant a restart. Now the
/// configuration is re-read every few seconds and the loops are reconciled against it: a new
/// project gets its probes and its storage engine, a deleted one loses them, and a changed
/// interval or url is picked up by the probe itself on its next run.
/// </para>
/// <para>
/// Reconciliation is idempotent and every step is guarded, because a supervisor that throws is a
/// monitor that has stopped watching. A failure to start one probe is logged and the rest carry on.
/// </para>
/// </summary>
public sealed class ProjectSupervisor : BackgroundService
{
    private readonly ProjectRegistry _registry;
    private readonly MonitoringState _state;
    private readonly ProbeHttpClient _client;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ProjectSupervisor> _logger;

    private readonly ConcurrentDictionary<string, RunningProbe> _probes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RunningProject> _projects = new(StringComparer.Ordinal);

    public ProjectSupervisor(
        ProjectRegistry registry,
        MonitoringState state,
        ProbeHttpClient client,
        ILoggerFactory loggerFactory,
        ILogger<ProjectSupervisor> logger)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// The storage engine a probe writes through, or null when the project has none running.
    /// Probes call this on every run rather than holding a reference, so a project whose storage
    /// settings were just edited writes to the new engine instead of a discarded one.
    /// </summary>
    public ProjectStorage? FindStorage(string projectName) =>
        _projects.TryGetValue(projectName, out var running) ? running.Storage : null;

    /// <summary>How many probe loops are running. Reported on <c>/health</c> and in the logs.</summary>
    public int RunningProbeCount => _probes.Count;

    /// <summary>How many projects have a storage engine running.</summary>
    public int RunningProjectCount => _projects.Count;

    /// <summary>The names of the projects with a storage engine running.</summary>
    public IReadOnlyList<string> RunningProjects => _projects.Keys.OrderBy(name => name, StringComparer.Ordinal).ToArray();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _registry.RefreshAsync(stoppingToken);
                await ReconcileAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "The project supervisor could not reconcile the running loops; the previous configuration stays in force and this is retried.");
            }

            try
            {
                await Task.Delay(_registry.Host.ConfigPollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var key in _probes.Keys.ToArray())
        {
            await StopProbeAsync(key, StopReason.Shutdown);
        }

        foreach (var name in _projects.Keys.ToArray())
        {
            await StopProjectAsync(name);
        }

        await base.StopAsync(cancellationToken);
    }

    /// <summary>
    /// Stops one probe and starts it again. The watchdog calls this when a loop has stopped
    /// reporting: a probe that has died is a probe that will not notice it has died, so the only
    /// way to bring it back is from outside.
    /// </summary>
    public async Task RestartProbeAsync(string key)
    {
        var descriptor = _registry.DesiredProbes().FirstOrDefault(probe => probe.Key == key);

        await StopProbeAsync(key, StopReason.Restart);

        if (descriptor is null)
        {
            return;
        }

        await StartProbeAsync(descriptor, CancellationToken.None);
        _logger.LogWarning("Probe {Probe} was restarted by the watchdog: it had stopped reporting.", key);
    }

    /// <summary>Brings the running loops in line with the configuration. Idempotent.</summary>
    private async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        var desired = _registry.DesiredProbes();
        var wanted = new HashSet<string>(desired.Select(probe => probe.Key), StringComparer.Ordinal);

        foreach (var key in _probes.Keys.ToArray())
        {
            if (!wanted.Contains(key))
            {
                await StopProbeAsync(key, StopReason.Configuration);
            }
        }

        foreach (var descriptor in desired)
        {
            if (_probes.ContainsKey(descriptor.Key))
            {
                // Already running. Its configuration is read on every run, so a changed interval
                // or url needs no restart - only a probe that has never been seen does.
                continue;
            }

            await StartProbeAsync(descriptor, cancellationToken);
        }

        var active = _registry.ActiveProjects;
        var wantedProjects = new HashSet<string>(active.Select(project => project.Name), StringComparer.Ordinal);

        foreach (var name in _projects.Keys.ToArray())
        {
            if (wantedProjects.Contains(name))
            {
                continue;
            }

            await StopProjectAsync(name);
        }

        foreach (var project in active)
        {
            if (_projects.TryGetValue(project.Name, out var running))
            {
                if (string.Equals(running.Storage.Fingerprint, project.StorageFingerprint, StringComparison.Ordinal))
                {
                    continue;
                }

                _logger.LogInformation(
                    "Storage settings for project {Project} changed, so its maintenance loops are being rebuilt.", project.Name);

                await StopProjectAsync(project.Name);
            }

            await StartProjectAsync(project);
        }
    }

    private async Task StartProbeAsync(ProbeDescriptor descriptor, CancellationToken cancellationToken)
    {
        MonitoredBackgroundService probe = descriptor.WritesHealthRow
            ? new HealthProbeService(
                _state, _client, _registry, FindStorage, descriptor.ProjectName, descriptor.Target!,
                _loggerFactory.CreateLogger<HealthProbeService>())
            : new ApiMetricsCollectorService(
                _state, _client, _registry, FindStorage, descriptor.ProjectName,
                _loggerFactory.CreateLogger<ApiMetricsCollectorService>());

        var cancellation = new CancellationTokenSource();
        var running = new RunningProbe(probe, cancellation);

        if (!_probes.TryAdd(descriptor.Key, running))
        {
            cancellation.Dispose();
            return;
        }

        try
        {
            await probe.StartAsync(cancellationToken);
            _logger.LogInformation(
                "Probe {Probe} started for project {Project} (every {Interval}s).",
                descriptor.Key, descriptor.ProjectName, descriptor.Probe.Interval.TotalSeconds);
        }
        catch (Exception exception)
        {
            // One probe that cannot start must not stop the others, and must not leave a half
            // started entry behind that the next reconciliation would skip forever.
            _probes.TryRemove(descriptor.Key, out _);
            cancellation.Dispose();
            _logger.LogError(exception, "Probe {Probe} could not be started; it will be retried.", descriptor.Key);
        }
    }

    private async Task StopProbeAsync(string key, StopReason reason)
    {
        if (!_probes.TryRemove(key, out var running))
        {
            return;
        }

        _state.Remove(key);

        try
        {
            running.Cancellation.Cancel();

            // A loop is given a bounded time to finish what it is doing. A compaction pass is
            // resumable, so letting one go costs work and never data.
            using var grace = new CancellationTokenSource(ShutdownTimeout);
            await running.Service.StopAsync(grace.Token);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Probe {Probe} did not stop cleanly; it is being abandoned.", key);
        }
        finally
        {
            running.Cancellation.Dispose();
        }

        _logger.LogInformation(
            "Probe {Probe} stopped ({Reason}).",
            key,
            reason switch
            {
                StopReason.Configuration => "it is no longer in the configuration",
                StopReason.Shutdown => "the host is shutting down",
                _ => "the watchdog is restarting it"
            });
    }

    /// <summary>
    /// Why a probe was stopped. The three reasons look identical from the outside - the loop ends,
    /// the row disappears - and logging the wrong one sends an operator hunting for a configuration
    /// change nobody made.
    /// </summary>
    private enum StopReason
    {
        Configuration,
        Shutdown,
        Restart
    }

    private async Task StartProjectAsync(ProjectConfig project)
    {
        ProjectStorage storage;

        try
        {
            storage = new ProjectStorage(project, _loggerFactory);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Project {Project} could not be given a storage engine.", project.Name);
            return;
        }

        var cancellation = new CancellationTokenSource();
        var running = new RunningProject(storage, cancellation);

        if (!_projects.TryAdd(project.Name, running))
        {
            cancellation.Dispose();
            return;
        }

        try
        {
            await storage.CapacityEngine.StartAsync(CancellationToken.None);
            await storage.CompactionEngine.StartAsync(CancellationToken.None);

            // A pass at start-up, not held back by the minimum interval: the database may have
            // been left with a backlog by a shutdown, and the first thing an operator wants to see
            // after a restart is the history shrinking, not growing.
            storage.Coordinator.RequestStartupCompaction();

            _logger.LogInformation(
                "Project {Project} is running against {Database} with {Targets} health target(s) and a {Retention} retention policy.",
                project.Name,
                ProjectConfig.NameFromConnectionString(project.ConnectionString),
                project.HealthTargets.Count,
                project.Retention.Enabled ? project.Retention.EffectiveRules.Count + " rule(s)" : "disabled");
        }
        catch (Exception exception)
        {
            _projects.TryRemove(project.Name, out _);
            _logger.LogError(exception, "Project {Project}'s storage engine could not be started.", project.Name);
        }
    }

    private async Task StopProjectAsync(string name)
    {
        if (!_projects.TryRemove(name, out var running))
        {
            return;
        }

        using var grace = new CancellationTokenSource(ShutdownTimeout);

        foreach (var engine in new BackgroundService[] { running.Storage.CapacityEngine, running.Storage.CompactionEngine })
        {
            try
            {
                await engine.StopAsync(grace.Token);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "A maintenance loop for {Project} did not stop cleanly.", name);
            }
        }

        running.Cancellation.Dispose();
        _logger.LogInformation("Project {Project} is no longer configured, so its maintenance loops have stopped.", name);
    }

    /// <summary>
    /// How long a loop is given to finish what it is doing. A compaction pass is resumable, so
    /// cutting one short costs work and never data.
    /// </summary>
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(20);
}