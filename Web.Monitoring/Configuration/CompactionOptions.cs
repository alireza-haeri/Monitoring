namespace Web.Monitoring.Configuration;

/// <summary>
/// When the compaction pass runs, and what it does with the space it frees.
/// <para>
/// Three independent triggers, because a schedule alone is what let the previous build
/// fill a database: the clock says "2 a.m." while the disk says "97% full, now".
/// </para>
/// <list type="bullet">
/// <item><description><b>Schedule</b> - the UTC hours in <see cref="RunAtHoursUtc"/>, several per day.</description></item>
/// <item><description><b>Event</b> - every <see cref="PollMinutes"/> the engine asks whether there is anything old enough to summarise.</description></item>
/// <item><description><b>Capacity</b> - the ladder in <see cref="CapacityOptions"/> calls it directly, and a refused write calls it too.</description></item>
/// </list>
/// </summary>
public sealed class CompactionOptions
{
    public const string SectionName = "Monitoring:Compaction";

    /// <summary>Master switch. Off means the probes keep writing and nothing is ever summarised or deleted.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// UTC hours at which a scheduled pass starts. Several per day is the point: four passes
    /// a day delete at most six hours of backlog each, instead of one pass that has to swallow
    /// a whole day inside a single transaction.
    /// </summary>
    public int[] RunAtHoursUtc { get; set; } = { 2, 8, 14, 20 };

    /// <summary>
    /// Legacy single-hour setting kept so an existing <c>Monitoring:Compaction:RunAtHourUtc</c>
    /// keeps working. It is used only when <see cref="RunAtHoursUtc"/> is empty, and the engine
    /// says so in the log once.
    /// </summary>
    public int? RunAtHourUtc { get; set; }

    /// <summary>How often the engine checks for work that is due, in minutes.</summary>
    public int PollMinutes { get; set; } = 15;

    /// <summary>
    /// Legacy name of <see cref="PollMinutes"/>. Used only when <see cref="PollMinutes"/> was
    /// left at its default and this one was set explicitly.
    /// </summary>
    public int? PollIntervalMinutes { get; set; }

    /// <summary>
    /// Smallest gap between two passes of the same kind, in minutes. It stops a database that
    /// is permanently above the compact-early threshold from being compacted every poll.
    /// </summary>
    public int MinIntervalMinutes { get; set; } = 120;

    /// <summary>Let the capacity ladder start a pass on its own.</summary>
    public bool TriggerOnCapacity { get; set; } = true;

    /// <summary>
    /// Run <c>DBCC SHRINKFILE</c> after a pass that deleted a meaningful amount of data.
    /// <b>Off by default:</b> deleting rows never gives space back to the operating system on
    /// its own, but shrinking a database file on shared hosting is frequently refused (and is
    /// slow and index-fragmenting when it is allowed). When it is refused the engine logs a
    /// warning and carries on - the retention budget, not the shrink, is what keeps the
    /// database inside its limit.
    /// </summary>
    public bool ShrinkAfterCompaction { get; set; }

    /// <summary>
    /// How much a pass must delete before a shrink is even considered, in megabytes of freed
    /// rows. Below that, shrinking would spend more time than it saves.
    /// </summary>
    public int ShrinkMinimumDeletedRows { get; set; } = 50_000;

    /// <summary>Seconds the engine waits for a whole pass before cancelling it.</summary>
    public int PassTimeoutSeconds { get; set; } = 1800;

    public TimeSpan PollInterval => TimeSpan.FromMinutes(Math.Clamp(EffectivePollMinutes, 1, 1440));

    public TimeSpan MinInterval => TimeSpan.FromMinutes(Math.Clamp(MinIntervalMinutes, 0, 100_800));

    public TimeSpan PassTimeout => TimeSpan.FromSeconds(Math.Clamp(PassTimeoutSeconds, 60, 86_400));

    /// <summary>The hours a scheduled pass runs at, deduplicated and reduced to 0-23.</summary>
    public IReadOnlyList<int> EffectiveRunAtHoursUtc
    {
        get
        {
            var configured = RunAtHoursUtc ?? Array.Empty<int>();
            var hours = new List<int>();

            foreach (var hour in configured)
            {
                if (hour >= 0 && hour <= 23 && !hours.Contains(hour))
                {
                    hours.Add(hour);
                }
            }

            if (hours.Count == 0 && RunAtHourUtc is { } legacy && legacy is >= 0 and <= 23)
            {
                hours.Add(legacy);
            }

            hours.Sort();
            return hours;
        }
    }

    /// <summary>Whether the legacy <see cref="PollIntervalMinutes"/> has to be honoured.</summary>
    public int EffectivePollMinutes =>
        PollIntervalMinutes is { } legacy && legacy > 0 && PollMinutes == 15 ? legacy : PollMinutes;

    /// <summary>True when the configuration still carries the old single-hour setting.</summary>
    public bool UsesLegacySingleHour => (RunAtHoursUtc is null || RunAtHoursUtc.Length == 0) && RunAtHourUtc is not null;
}