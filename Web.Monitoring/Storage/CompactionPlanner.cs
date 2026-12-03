using Web.Monitoring.Retention;

namespace Web.Monitoring.Storage;

/// <summary>
/// Turns the resolved retention policy into the work one maintenance pass performs.
/// <para>
/// Three decisions are made here, and each one exists because of a way the previous build could
/// lose data or fill a disk:
/// </para>
/// <list type="number">
/// <item><description>
/// <b>Every job owns a disjoint set of series.</b> A rule owns its pattern minus the patterns of
/// the rules above it, so no two jobs ever summarise or delete the same metric. That is what
/// makes a span safe to redo after a crash: the rows a job deletes are rows only it will ever
/// look at.
/// </description></item>
/// <item><description>
/// <b>A rule with no usable layer is skipped, not applied.</b> Deleting raw rows that were never
/// summarised is the one irreversible mistake a retention job can make, so a rule whose chain
/// collapsed is reported and its metrics left alone until the chain is fixed.
/// </description></item>
/// <item><description>
/// <b>Rules that share a layer chain and a cutoff are merged into one job.</b> They then summarise
/// the same rows in a single pass over the table instead of once per rule.
/// </description></item>
/// </list>
/// </summary>
public sealed class CompactionPlanner
{
    private readonly RetentionPolicyEngine _retention;
    private readonly StorageOptions _storage;

    public CompactionPlanner(RetentionPolicyEngine retention, StorageOptions storage)
    {
        _retention = retention ?? throw new ArgumentNullException(nameof(retention));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
    }

    /// <summary>
    /// Builds the whole plan for one pass: the summarise-and-delete jobs, the expired-summary
    /// purges, and the warnings explaining anything that was adjusted on the way.
    /// </summary>
    /// <param name="nowUtc">The moment the plan is for; every cutoff derives from it.</param>
    /// <param name="capacityLevel">The fill level the ladder is at, which shortens the policy above the normal rung.</param>
    public MaintenancePlan Build(DateTime nowUtc, string? capacityLevel)
    {
        var level = capacityLevel ?? CapacityLevel.Normal;
        var warnings = new List<string>();

        if (!_retention.Options.Enabled)
        {
            warnings.Add("Retention is disabled in configuration, so nothing is summarised or deleted.");
            return new MaintenancePlan(Array.Empty<CompactionJob>(), Array.Empty<RollupPurge>(), level, nowUtc, warnings);
        }

        var jobs = new List<CompactionJob>();
        var purges = new List<RollupPurge>();
        var groups = new List<JobGroup>();

        // The patterns of the rules that produced a job, in list order: a rule excludes them so
        // that it claims only the metrics nobody above it already claimed.
        var claimed = new List<string>();

        foreach (var rule in _retention.ResolveAll(nowUtc, level))
        {
            if (rule.Levels.Count == 0)
            {
                warnings.Add(
                    $"Retention rule '{rule.Name}' ({rule.Pattern}) has no usable layer, so the metrics it matches are left alone "
                    + "rather than deleted without being summarised first. Fix the layer chain.");
                continue;
            }

            if (!string.IsNullOrEmpty(rule.Warning))
            {
                warnings.Add(rule.Warning);
            }

            var owned = new OwnedPattern(rule.SqlLikePattern, claimed.ToArray());
            claimed.Add(rule.SqlLikePattern);

            var chain = rule.Levels.Select(entry => entry.BucketMinutes).ToArray();
            var key = (Chain: string.Join('/', chain), Cutoff: rule.RawCutoffUtc);

            var group = groups.FirstOrDefault(candidate => candidate.Key == key);
            if (group is null)
            {
                group = new JobGroup(key, chain);
                groups.Add(group);
            }

            group.Owned.Add(owned);
            group.Names.Add(rule.Name);

            foreach (var entry in rule.Levels)
            {
                var purgeFilter = MetricNameFilter.Build(new[] { owned }, out var purgeParameters);
                purges.Add(new RollupPurge(
                    IsHealth: false,
                    BucketMinutes: entry.BucketMinutes,
                    RetentionDays: entry.RetentionDays,
                    ExpiresBeforeUtc: entry.ExpiresBeforeUtc,
                    NameFilterSql: purgeFilter,
                    NameFilterParameters: purgeParameters));
            }
        }

        foreach (var group in groups)
        {
            var filter = MetricNameFilter.Build(group.Owned, out var parameters);
            var chain = group.Chain;

            jobs.Add(new CompactionJob(
                Name: string.Join('+', group.Names) + " [" + group.Key.Chain + "]",
                IsHealth: false,
                BucketMinutesChain: chain,
                SpanMinutes: BucketMath.SpanMinutes(chain[chain.Length - 1], _storage.EffectiveSpanMinutes),
                CutoffUtc: group.Key.Cutoff,
                NameFilterSql: filter,
                NameFilterParameters: parameters));

            if (group.Names.Count > 1)
            {
                warnings.Add(
                    $"Retention rules {string.Join(", ", group.Names)} share the chain {group.Key.Chain} and one cutoff, "
                    + "so they are summarised in a single pass.");
            }
        }

        AddHealthJob(nowUtc, level, jobs, purges, warnings);

        return new MaintenancePlan(
            jobs,
            Deduplicate(purges, warnings),
            level,
            nowUtc,
            warnings);
    }

    private void AddHealthJob(
        DateTime nowUtc,
        string level,
        List<CompactionJob> jobs,
        List<RollupPurge> purges,
        List<string> warnings)
    {
        var health = _retention.ResolveHealth(nowUtc, level);

        if (health is null)
        {
            warnings.Add("Health retention is disabled, so dbo.HealthChecks is never summarised or deleted.");
            return;
        }

        if (health.Levels.Count == 0)
        {
            warnings.Add(
                "Health retention has no usable layer, so dbo.HealthChecks is left alone rather than deleted without a summary.");
            return;
        }

        if (!string.IsNullOrEmpty(health.Warning))
        {
            warnings.Add(health.Warning);
        }

        var chain = health.Levels.Select(entry => entry.BucketMinutes).ToArray();

        jobs.Add(new CompactionJob(
            Name: "health [" + string.Join('/', chain) + "]",
            IsHealth: true,
            BucketMinutesChain: chain,
            SpanMinutes: BucketMath.SpanMinutes(health.WidestBucketMinutes, _storage.EffectiveSpanMinutes),
            CutoffUtc: health.RawCutoffUtc,
            // Every health row belongs to the same chain, so there is nothing to subtract.
            NameFilterSql: MetricNameFilter.MatchAll,
            NameFilterParameters: Array.Empty<string>()));

        foreach (var entry in health.Levels)
        {
            purges.Add(new RollupPurge(
                IsHealth: true,
                BucketMinutes: entry.BucketMinutes,
                RetentionDays: entry.RetentionDays,
                ExpiresBeforeUtc: entry.ExpiresBeforeUtc,
                NameFilterSql: MetricNameFilter.MatchAll,
                NameFilterParameters: Array.Empty<string>()));
        }
    }

    /// <summary>
    /// Collapses purges that ask for the same thing twice. Several rules can share a bucket width
    /// and an expiry; running the same DELETE twice would report the same rows as deleted by two
    /// jobs and make the log lie about how much space was freed.
    /// </summary>
    private static IReadOnlyList<RollupPurge> Deduplicate(List<RollupPurge> purges, List<string> warnings)
    {
        var distinct = purges
            .GroupBy(purge => (purge.IsHealth, purge.BucketMinutes, purge.ExpiresBeforeUtc, purge.NameFilterSql))
            .Select(group => group.First())
            .OrderBy(purge => purge.IsHealth)
            .ThenBy(purge => purge.BucketMinutes)
            .ThenBy(purge => purge.ExpiresBeforeUtc)
            .ToArray();

        if (distinct.Length < purges.Count)
        {
            warnings.Add(
                $"{purges.Count - distinct.Length} duplicate summary-purge entries were collapsed (several rules share a bucket width, an expiry and a filter).");
        }

        return distinct;
    }

    private sealed class JobGroup
    {
        public JobGroup((string Chain, DateTime Cutoff) key, int[] chain)
        {
            Key = key;
            Chain = chain;
        }

        public (string Chain, DateTime Cutoff) Key { get; }

        public int[] Chain { get; }

        public List<OwnedPattern> Owned { get; } = new();

        public List<string> Names { get; } = new();
    }
}

/// <summary>Everything one maintenance pass does, decided before any database is touched.</summary>
/// <param name="Jobs">The summarise-and-delete jobs. Each owns a disjoint set of series.</param>
/// <param name="Purges">The expired-summary deletions, which run after the jobs.</param>
/// <param name="CapacityLevel">The fill level the plan was built for.</param>
/// <param name="PlannedAtUtc">When the plan was built; every cutoff derives from it.</param>
/// <param name="Warnings">Adjustments that were made, for the log and for the panel.</param>
public sealed record MaintenancePlan(
    IReadOnlyList<CompactionJob> Jobs,
    IReadOnlyList<RollupPurge> Purges,
    string CapacityLevel,
    DateTime PlannedAtUtc,
    IReadOnlyList<string> Warnings)
{
    public bool HasWork => Jobs.Count > 0 || Purges.Count > 0;
}

/// <summary>
/// One summarise-and-delete job: a layer chain, the cutoff it works to, and the series it owns.
/// </summary>
/// <param name="Name">Label used in the log and in <c>dbo.MaintenanceRuns</c>.</param>
/// <param name="IsHealth">True when the job works on <c>dbo.HealthChecks</c> rather than <c>dbo.MetricSamples</c>.</param>
/// <param name="BucketMinutesChain">The layers, finest first. Each must be a multiple of the one before it.</param>
/// <param name="SpanMinutes">Width of one span; always a whole number of the widest bucket.</param>
/// <param name="CutoffUtc">Raw rows older than this are summarised and then deleted.</param>
/// <param name="NameFilterSql">The <c>MetricName</c> predicate that decides which series this job owns.</param>
/// <param name="NameFilterParameters">The <c>LIKE</c> operands the filter refers to, in order.</param>
public sealed record CompactionJob(
    string Name,
    bool IsHealth,
    IReadOnlyList<int> BucketMinutesChain,
    int SpanMinutes,
    DateTime CutoffUtc,
    string NameFilterSql,
    IReadOnlyList<string> NameFilterParameters);

/// <summary>Deleting summarised rows that have outlived their layer.</summary>
/// <param name="IsHealth">True for <c>dbo.HealthRollups</c>, false for <c>dbo.MetricRollups</c>.</param>
/// <param name="BucketMinutes">The layer width to delete from.</param>
/// <param name="RetentionDays">How long that layer was supposed to live.</param>
/// <param name="ExpiresBeforeUtc">Rows older than this are deleted.</param>
/// <param name="NameFilterSql">Which series the purge owns; <see cref="MetricNameFilter.MatchAll"/> for health.</param>
/// <param name="NameFilterParameters">The <c>LIKE</c> operands the filter refers to, in order.</param>
public sealed record RollupPurge(
    bool IsHealth,
    int BucketMinutes,
    int RetentionDays,
    DateTime ExpiresBeforeUtc,
    string NameFilterSql,
    IReadOnlyList<string> NameFilterParameters);