namespace Web.Monitoring.Configuration;

/// <summary>
/// The read model the running loops use: which projects exist, what they probe, and what the
/// host settings are right now.
/// <para>
/// It is a snapshot behind a volatile reference, replaced whole on every change, so a probe
/// never sees half of a configuration. The snapshot is reloaded when the revision number in the
/// configuration database moves - one integer per poll - which is what makes every edit an
/// operator makes take effect without a restart.
/// </para>
/// <para>
/// When the configuration database cannot be opened at all, the host still runs: the snapshot
/// falls back to whatever <c>appsettings.json</c> said. Degraded - nothing edited anywhere is
/// remembered - but a monitor that keeps watching is worth more than a correct one that did not
/// start.
/// </para>
/// </summary>
public sealed class ProjectRegistry
{
    private readonly ConfigStore _store;
    private readonly IOptions<MonitoringOptions> _monitoring;
    private readonly IOptions<StorageOptions> _storage;
    private readonly IOptions<CapacityOptions> _capacity;
    private readonly IOptions<CompactionOptions> _compaction;
    private readonly IOptions<RetentionOptions> _retention;
    private readonly ILogger<ProjectRegistry> _logger;
    private readonly SemaphoreSlim _reloadLock = new(1, 1);

    private volatile Snapshot _snapshot;
    private long _knownVersion = -1;

    public ProjectRegistry(
        ConfigStore store,
        IOptions<MonitoringOptions> monitoring,
        IOptions<StorageOptions> storage,
        IOptions<CapacityOptions> capacity,
        IOptions<CompactionOptions> compaction,
        IOptions<RetentionOptions> retention,
        ILogger<ProjectRegistry> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _monitoring = monitoring;
        _storage = storage;
        _capacity = capacity;
        _compaction = compaction;
        _retention = retention;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _snapshot = new Snapshot(BuildHostSettings(), BuildFallbackProjects(), Version: 0, FromDatabase: false);
    }

    /// <summary>Raised after a snapshot has been replaced, so anyone holding one can react.</summary>
    public event Action? Changed;

    /// <summary>The settings that belong to the host rather than to any one project.</summary>
    public HostSettings Host => _snapshot.Host;

    /// <summary>Every project, in display order.</summary>
    public IReadOnlyList<ProjectConfig> Projects => _snapshot.Projects;

    /// <summary>The revision the current snapshot was read at.</summary>
    public long Version => _snapshot.Version;

    /// <summary>False when the host is running from appsettings because the store is unavailable.</summary>
    public bool UsingConfigDatabase => _snapshot.FromDatabase;

    /// <summary>The projects that are switched on and have somewhere to write.</summary>
    public IReadOnlyList<ProjectConfig> ActiveProjects =>
        Projects.Where(project => project.Enabled && project.HasConnectionString).ToArray();

    public ProjectConfig? Find(string name) =>
        Projects.FirstOrDefault(project => string.Equals(project.Name, name, StringComparison.Ordinal));

    /// <summary>
    /// Every probe the configuration asks for, runnable or not. Including the ones that cannot
    /// run is deliberate: <c>/health</c> reports a probe that is switched off or has no url as
    /// such, and a probe that silently vanished from the list is indistinguishable from one that
    /// was never configured.
    /// </summary>
    public IReadOnlyList<ProbeDescriptor> DesiredProbes()
    {
        var descriptors = new List<ProbeDescriptor>();

        foreach (var project in Projects)
        {
            if (!project.Enabled)
            {
                continue;
            }

            var metrics = project.MetricProbe;
            descriptors.Add(new ProbeDescriptor(
                ProjectConfig.MetricProbeKey(project.Name),
                project.Name,
                metrics,
                Target: null,
                WritesHealthRow: false));

            foreach (var target in project.HealthTargets)
            {
                // An entry without a name cannot be stored coherently: every row it writes would
                // land under the same label as every other unnamed one.
                var name = target.Target?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                descriptors.Add(new ProbeDescriptor(
                    ProjectConfig.HealthProbeKey(project.Name, name),
                    project.Name,
                    target,
                    name,
                    WritesHealthRow: true));
            }
        }

        return descriptors;
    }

    /// <summary>
    /// Opens the configuration database, seeds it from appsettings the first time it is ever
    /// empty, and loads the first snapshot. Called once at start-up, before anything probes.
    /// </summary>
    public async Task InitialiseAsync(CancellationToken cancellationToken = default)
    {
        await _store.InitialiseAsync(cancellationToken);

        if (!_store.Available)
        {
            _snapshot = new Snapshot(BuildHostSettings(), BuildFallbackProjects(), Version: 0, FromDatabase: false);
            return;
        }

        try
        {
            if (await _store.IsEmptyAsync(cancellationToken))
            {
                await _store.SeedAsync(BuildFallbackProjects(), BuildHostSettings(), cancellationToken);
                _logger.LogInformation(
                    "The configuration database was empty, so it was seeded from appsettings.json. "
                    + "From now on the database is the source of truth and appsettings is only the starting point.");
            }

            await ReloadAsync(await _store.ReadVersionAsync(cancellationToken), cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "The configuration database could not be read, so the host is running from appsettings.json alone.");

            _snapshot = new Snapshot(BuildHostSettings(), BuildFallbackProjects(), Version: 0, FromDatabase: false);
        }
    }

    /// <summary>
    /// Reloads when the revision has moved. Cheap when nothing has changed: one integer, no
    /// deserialisation, and the running loops are left exactly as they are.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (!_store.Available)
        {
            return;
        }

        try
        {
            var version = await _store.ReadVersionAsync(cancellationToken);
            if (version == Interlocked.Read(ref _knownVersion))
            {
                return;
            }

            await ReloadAsync(version, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // A configuration database that has briefly disappeared must not stop the probes.
            _logger.LogWarning(exception, "The configuration database could not be re-read; the previous configuration stays in force.");
        }
    }

    /// <summary>
    /// Reloads now, whatever the revision says, and is what the admin panel calls after a write.
    /// <para>
    /// Dropping the cached revision is not enough on its own, and that is what made a saved
    /// project look like it had not been saved. The write lands, the page asks for the state again
    /// a moment later, and the state is still the snapshot from before the write - which is only
    /// replaced when the supervisor's next poll happens to run. Nothing on the page asks again
    /// after that, so the edit stays invisible until the operator reloads the page or restarts the
    /// host, at which point it is there all along.
    /// </para>
    /// <para>
    /// The revision is dropped first because a reload that waits for the number to have moved can
    /// decide that nothing changed. Every write bumps it; the panel should not have to know that.
    /// </para>
    /// </summary>
    public async Task RefreshNowAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _knownVersion, -1);

        await RefreshAsync(cancellationToken);
    }

    /// <summary>Replaces the snapshot and says so.</summary>
    private async Task ReloadAsync(long version, CancellationToken cancellationToken)
    {
        await _reloadLock.WaitAsync(cancellationToken);
        try
        {
            var projects = await _store.ReadProjectsAsync(cancellationToken);
            var host = await _store.ReadHostSettingsAsync(cancellationToken);

            if (projects.Count == 0)
            {
                // An empty database and an unreadable one are different facts, and they were being
                // treated as the same one.
                if (version > 0)
                {
                    // Somebody deleted every project. The database is the source of truth, so an
                    // empty one means nothing is being watched - and restoring appsettings here
                    // would put the deleted project back, which reads to the operator exactly like
                    // a delete that did nothing.
                    _logger.LogWarning(
                        "The configuration database holds no projects, so nothing is being watched until a project is added.");

                    _snapshot = new Snapshot(host, projects, version, FromDatabase: true);
                }
                else
                {
                    // Version zero is a database that has never been written to: a first run, or a
                    // seed that did not happen. Falling back keeps the host watching something
                    // rather than going quiet on first start, and saying so.
                    _logger.LogWarning(
                        "The configuration database holds no projects and has never been written to, "
                        + "so the appsettings.json configuration is in force instead.");

                    _snapshot = new Snapshot(host, BuildFallbackProjects(), version, FromDatabase: true);
                }
            }
            else
            {
                _snapshot = new Snapshot(host, projects, version, FromDatabase: true);
            }

            Interlocked.Exchange(ref _knownVersion, version);

            _logger.LogInformation(
                "Configuration revision {Version}: {Projects} project(s), {Targets} health target(s), {Probes} probe(s) configured.",
                version, _snapshot.Projects.Count, _snapshot.Projects.Sum(project => project.HealthTargets.Count),
                DesiredProbes().Count(probe => probe.IsRunnable));

            Changed?.Invoke();
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    private HostSettings BuildHostSettings()
    {
        var options = _monitoring.Value;

        return new HostSettings
        {
            SelfHealth = Seedable(options.SelfHealth),
            HttpTimeoutSeconds = options.HttpTimeoutSeconds,
            UnhealthyAfterConsecutiveFailures = options.UnhealthyAfterConsecutiveFailures
        };
    }

    /// <summary>
    /// A probe as it is seeded or fallen back to: exactly as written when it has somewhere to
    /// call, and switched off when it does not.
    /// <para>
    /// The distinction matters because <c>/health</c> reports an enabled probe with no url as a
    /// misconfiguration - which is the right verdict for an operator's mistake, and the wrong one
    /// for a configuration file that has simply not been filled in yet. A monitor that starts up
    /// Unhealthy because a section is empty trains whoever is on call to ignore it.
    /// </para>
    /// <para>
    /// The rest of the probe is kept, so typing a url into the panel is the only edit needed to
    /// bring it up.
    /// </para>
    /// </summary>
    private static ProbeOptions Seedable(ProbeOptions probe) =>
        probe.HasUrl
            ? probe
            : new ProbeOptions
            {
                Enabled = false,
                Target = probe.Target,
                Token = probe.Token,
                IntervalSeconds = probe.IntervalSeconds,
                InitialDelaySeconds = probe.InitialDelaySeconds
            };

    /// <summary>
    /// One project built from appsettings: the connection string this host was configured with,
    /// its metrics scrape and its health targets. This is both the seed for an empty configuration
    /// database and the fallback when there is none to read.
    /// <para>
    /// appsettings.json deliberately holds no project beyond this one and no probe configuration
    /// beyond what is written there: the panel owns projects, targets and every engine setting.
    /// A section that is absent simply seeds off, which is why <see cref="Seedable"/> exists.
    /// </para>
    /// </summary>
    private List<ProjectConfig> BuildFallbackProjects()
    {
        var options = _monitoring.Value;

        var project = new ProjectConfig
        {
            Name = ProjectConfig.NameFromConnectionString(options.ConnectionString),
            ConnectionString = options.ConnectionString,
            MetricProbe = Seedable(options.ApiMetrics),
            HealthTargets = options.HealthTargets.Select(Seedable).ToList(),
            Storage = _storage.Value,
            Capacity = _capacity.Value,
            Compaction = _compaction.Value,
            Retention = _retention.Value
        };

        return new List<ProjectConfig> { project };
    }

    private sealed record Snapshot(
        HostSettings Host,
        IReadOnlyList<ProjectConfig> Projects,
        long Version,
        bool FromDatabase);
}