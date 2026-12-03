namespace Web.Monitoring.Storage;

/// <summary>
/// One measurement of one database: how much it holds, how much it may hold, how much of that
/// the monitor is willing to use, and where that puts it on the ladder.
/// <para>
/// Produced by a read-only query against <c>sys.database_files</c> and
/// <c>sys.allocation_units</c>, so it works on a shared host where nothing can be
/// configured and no DMAs beyond the default ones are granted.
/// </para>
/// </summary>
/// <param name="DatabaseName">The database the numbers describe.</param>
/// <param name="UsedMb">Space actually allocated to data inside the database.</param>
/// <param name="DataFileMb">Space the data files currently occupy on disk.</param>
/// <param name="MaxMb">The largest the data files are allowed to grow, in megabytes.</param>
/// <param name="BudgetMb">What the monitor aims to stay inside: the plan ceiling, or the file limit, times the budget percentage.</param>
/// <param name="UsedPercentOfMax">How full the database is of what it may become. This is what decides the ladder level.</param>
/// <param name="UsedPercentOfBudget">How much of the monitor's own budget is used. Above 100 means the budget is being outgrown.</param>
/// <param name="Level">The rung of the ladder this measurement landed on.</param>
/// <param name="MeasuredAtUtc">When the measurement was taken.</param>
/// <param name="Notes">Free-form observations: a plan ceiling in force, a file that cannot grow, a measurement that was refused.</param>
public sealed record CapacitySnapshot(
    string DatabaseName,
    long UsedMb,
    long DataFileMb,
    long MaxMb,
    long BudgetMb,
    double UsedPercentOfMax,
    double UsedPercentOfBudget,
    string Level,
    DateTime MeasuredAtUtc,
    IReadOnlyList<string> Notes)
{
    /// <summary>How much room is left before the budget is reached, in megabytes (never negative).</summary>
    public long HeadroomMb => Math.Max(0, BudgetMb - UsedMb);

    /// <summary>True when the database is growing faster than the budget allows and retention has to bite.</summary>
    public bool OverBudget => UsedPercentOfBudget > 100d;

    public override string ToString() =>
        $"{DatabaseName}: {UsedMb} MB used of {MaxMb} MB ({UsedPercentOfMax:0.#}% of max, {UsedPercentOfBudget:0.#}% of budget), level {Level}";
}