namespace Web.Monitoring.Configuration;

/// <summary>
/// The capacity budget: how the monitor finds out how much space a database actually has,
/// what share of it it is willing to use, and at which fill levels it starts taking action.
/// <para>
/// Nothing in here is a size in megabytes. The host decides the sizes
/// (<c>sys.database_files</c>); this configuration only decides the *percentages*, so the
/// same file works on a 500 MB shared-hosting database and on a 100 GB one, and keeps
/// working when the plan changes underneath it.
/// </para>
/// </summary>
public sealed class CapacityOptions
{
    public const string SectionName = "Monitoring:Capacity";

    /// <summary>Switches the whole engine off: no polling, no ladder, no automatic tightening.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// How often the database is measured, in minutes. The query reads two catalog views, so it
    /// is cheap enough to run every few minutes without being worth thinking about.
    /// </summary>
    public int PollMinutes { get; set; } = 5;

    /// <summary>
    /// Share of the database the monitor aims to stay inside. Retention is sized against
    /// this number, which is what leaves room for the log, for growth between two
    /// measurements and for the emergency batches.
    /// </summary>
    public decimal BudgetTargetPercent { get; set; } = 75m;

    /// <summary>
    /// Optional ceiling in megabytes, for the case where the database file is allowed to
    /// grow to 100 GB but the plan (or the neighbour on the same server) says 2 GB is all
    /// this monitor should ever take. Null means "whatever the file allows".
    /// </summary>
    public long? MaxDatabaseSizeMb { get; set; }

    /// <summary>Fill level at which compaction runs early instead of waiting for its schedule.</summary>
    public int CompactEarlyPercent { get; set; } = 75;

    /// <summary>Fill level at which the longest retention tiers are shortened and heavy scrapes are paused.</summary>
    public int TrimPercent { get; set; } = 85;

    /// <summary>Fill level at which only health rows are written and metric writes back off.</summary>
    public int HealthOnlyPercent { get; set; } = 93;

    /// <summary>Fill level at which the oldest raw rows are deleted in batches, whatever the policy says.</summary>
    public int EmergencyPercent { get; set; } = 97;

    /// <summary>How many emergency batches one cycle runs before it yields and measures again.</summary>
    /// <summary>
    /// How many emergency batches one cycle may run before it yields, measures again and
    /// decides whether to carry on. Bounded so a runaway purge cannot hold the database in a
    /// single long transaction-shaped loop: each batch commits, then the engine looks at the
    /// measurement before committing to more.
    /// </summary>
    /// <summary>
    /// How many emergency batches one cycle may run before it yields, measures again and decides
    /// whether to carry on. Bounded so a runaway purge cannot turn into one endless loop: every
    /// batch commits on its own, and the engine looks at the new measurement before committing
    /// to more of them.
    /// </summary>
    public int EmergencyMaxBatchesPerCycle { get; set; } = 200;

    /// <summary>The polling interval, never shorter than a minute or longer than a day.</summary>
    public TimeSpan PollInterval => TimeSpan.FromMinutes(Math.Clamp(PollMinutes, 1, 1440));

    /// <summary>
    /// The budget percentage actually used: clamped by hand rather than with
    /// <c>Math.Clamp</c>, whose decimal overload is not available on every target framework this
    /// project may be built against.
    /// </summary>
    public decimal EffectiveBudgetTargetPercent =>
        BudgetTargetPercent < 10m ? 10m : BudgetTargetPercent > 99m ? 99m : BudgetTargetPercent;

    /// <summary>
    /// The four thresholds, ordered and clamped, so a hand-edited configuration cannot
    /// produce a ladder that climbs before it descends. Values outside 1-100 are pulled back
    /// into range and duplicates collapse onto each other, which leaves the ladder with fewer
    /// rungs to climb rather than with two rungs at the same height.
    /// </summary>
    public (int CompactEarly, int Trim, int HealthOnly, int Emergency) OrderedThresholds
    {
        get
        {
            var thresholds = new[]
            {
                Math.Clamp(CompactEarlyPercent, 1, 100),
                Math.Clamp(TrimPercent, 1, 100),
                Math.Clamp(HealthOnlyPercent, 1, 100),
                Math.Clamp(EmergencyPercent, 1, 100)
            };

            Array.Sort(thresholds);

            return (thresholds[0], thresholds[1], thresholds[2], thresholds[3]);
        }
    }

    /// <summary>How many batches one emergency cycle may run, however the configuration is typed.</summary>
    /// <summary>How many batches one emergency cycle may run, however the configuration is typed.</summary>
    public int EmergencyBatchBudget => Math.Clamp(EmergencyMaxBatchesPerCycle, 1, 100_000);
}