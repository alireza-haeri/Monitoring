namespace Web.Monitoring.Services;

/// <summary>
/// Everything one project's storage engine needs, built together and discarded together:
/// its repositories, its own capacity state, its own coordinator, and the two loops that act
/// on what it measures.
/// <para>
/// Per project rather than per host, and that is the whole point of the isolation. A database
/// that fills up belongs to one project: it should pause that project's metric writes, run that
/// project's compaction, and leave every other project's charts alone. Sharing one state object
/// across projects would mean one full database turning every chart in the estate grey.
/// </para>
/// <para>
/// The whole object is rebuilt when the project's storage settings change, because the engines
/// read their options once - a span size or a threshold is not something a running loop should
/// pick up halfway through a pass. Probe settings are deliberately *not* part of that, so a
/// probe reads its own configuration on every run instead.
/// </para>
/// </summary>
public sealed class ProjectStorage
{
    public ProjectStorage(ProjectConfig project, ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        Project = project;
        Fingerprint = project.StorageFingerprint;

        State = new StorageState(project.Capacity);
        Coordinator = new MaintenanceCoordinator();
        Policy = new RetentionPolicyEngine(() => project.Retention);
        Planner = new CompactionPlanner(Policy, project.Storage);

        Repository = new MonitoringRepository(
            project, State, Coordinator, loggerFactory.CreateLogger<MonitoringRepository>());

        Maintenance = new MaintenanceRepository(
            project, State, loggerFactory.CreateLogger<MaintenanceRepository>());

        CapacityEngine = new CapacityEngine(this, loggerFactory.CreateLogger<CapacityEngine>());
        CompactionEngine = new CompactionEngine(this, loggerFactory.CreateLogger<CompactionEngine>());
    }

    /// <summary>The configuration these loops were built from.</summary>
    public ProjectConfig Project { get; }

    /// <summary>Changes when anything that shapes the storage engine changes.</summary>
    public string Fingerprint { get; }

    /// <summary>This project's fill level, last pass and refused-write count.</summary>
    public StorageState State { get; }

    /// <summary>This project's bell: refused writes, capacity wake-ups and manual passes.</summary>
    public MaintenanceCoordinator Coordinator { get; }

    /// <summary>The retention policy, read through the project so an edit takes effect.</summary>
    public RetentionPolicyEngine Policy { get; }

    /// <summary>Turns the policy into a plan for one pass.</summary>
    public CompactionPlanner Planner { get; }

    /// <summary>The append path: the only thing that writes new rows.</summary>
    public MonitoringRepository Repository { get; }

    /// <summary>Every statement that rewrites or deletes what is already stored.</summary>
    public MaintenanceRepository Maintenance { get; }

    public CapacityEngine CapacityEngine { get; }

    public CompactionEngine CompactionEngine { get; }

    /// <summary>The storage section of <c>/health</c> for this project.</summary>
    public StorageSnapshot StorageSnapshot() => State.Snapshot();
}

/// <summary>A probe that is running, and the token that stops it.</summary>
/// <param name="Service">The loop itself.</param>
/// <param name="Cancellation">Cancelled to stop it; every wait inside honours it.</param>
internal sealed record RunningProbe(MonitoredBackgroundService Service, CancellationTokenSource Cancellation);

/// <summary>A project's storage engine, running or not, and the token that stops it.</summary>
internal sealed record RunningProject(ProjectStorage Storage, CancellationTokenSource Cancellation);