namespace Web.Monitoring.Storage;

/// <summary>What asked a maintenance pass to run. Recorded on every run, because "who decided
/// this ran at 03:14" is the first question asked when a database changes shape overnight.</summary>
public static class CompactionTrigger
{
    /// <summary>The clock: one of the configured UTC hours.</summary>
    public const string Schedule = "schedule";

    /// <summary>The poll found raw rows old enough to be summarised.</summary>
    public const string Event = "event";

    /// <summary>The capacity ladder: the database is above the compact-early threshold.</summary>
    public const string Capacity = "capacity";

    /// <summary>A write was refused for lack of room.</summary>
    public const string WriteFault = "write-fault";

    /// <summary>An operator asked for it, from the panel or the command line.</summary>
    public const string Manual = "manual";

    /// <summary>The engine asked for one shortly after start-up, to drain a backlog it inherited.</summary>
    public const string Startup = "startup";

    /// <summary>The words used for how a pass ended.</summary>
    public static class Status
    {
        /// <summary>Every span and every purge ran.</summary>
        public const string Completed = "completed";

        /// <summary>It ran out of its span budget and will resume on the next trigger.</summary>
        public const string Partial = "partial";

        /// <summary>It failed. The error is on the run record.</summary>
        public const string Failed = "failed";
    }
}