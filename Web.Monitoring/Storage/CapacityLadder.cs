namespace Web.Monitoring.Storage;

/// <summary>
/// Turns the raw numbers a database reports into a decision: what the ceiling is, what share
/// of it the monitor is willing to use, and which rung of the ladder the measurement landed
/// on. Pure arithmetic on purpose - the same function decides in production and in a test.
/// </summary>
public static class CapacityLadder
{
    /// <summary>
    /// Evaluates one measurement.
    /// </summary>
    /// <param name="databaseName">Reported on the snapshot so several databases can be told apart.</param>
    /// <param name="measurements">What <c>sys.database_files</c> and <c>sys.allocation_units</c> said.</param>
    /// <param name="options">Budget and thresholds; nothing here is a size, they are all percentages.</param>
    /// <param name="measuredAtUtc">Stamped on the snapshot.</param>
    public static CapacitySnapshot Evaluate(
        string databaseName,
        CapacityMeasurements measurements,
        CapacityOptions options,
        DateTime measuredAtUtc)
    {
        var notes = new List<string>();
        var budgetTarget = options.EffectiveBudgetTargetPercent;

        // The ceiling is the smaller of "what the file is allowed to grow to" and "what the
        // plan (or the operator) says this monitor should ever take". A file with no growth
        // limit has no ceiling of its own, so the configured cap decides - and without one,
        // there is nothing to measure a percentage of, which is said out loud rather than
        // guessed at with a hard-coded number.
        long ceilingMb;
        if (measurements.MaxIsUnlimited)
        {
            if (options.MaxDatabaseSizeMb is { } configuredCap && configuredCap > 0)
            {
                ceilingMb = configuredCap;
                notes.Add(
                    $"The database file has no growth limit, so Capacity:MaxDatabaseSizeMb ({configuredCap} MB) is the ceiling in force.");
            }
            else
            {
                ceilingMb = 0;
                notes.Add(
                    "The database file has no growth limit and Capacity:MaxDatabaseSizeMb is not set, so fill percentage cannot be measured. "
                    + "Set a ceiling to enable the ladder; until then only the schedule and the event triggers run.");
            }
        }
        else
        {
            ceilingMb = Math.Max(1, measurements.MaxFileMb);

            if (options.MaxDatabaseSizeMb is { } configuredCap && configuredCap > 0 && configuredCap < ceilingMb)
            {
                notes.Add(
                    $"The file may grow to {ceilingMb} MB but Capacity:MaxDatabaseSizeMb caps this monitor at {configuredCap} MB.");
                ceilingMb = configuredCap;
            }
        }

        var budgetMb = ceilingMb <= 0
            ? 0
            : (long)Math.Floor(ceilingMb * budgetTarget / 100m);

        var usedPercentOfMax = ceilingMb <= 0 ? 0d : Math.Round(measurements.UsedMb * 100d / ceilingMb, 1);
        var usedPercentOfBudget = budgetMb <= 0 ? 0d : Math.Round(measurements.UsedMb * 100d / budgetMb, 1);

        if (measurements.UsedMb > measurements.DataFileMb && measurements.DataFileMb > 0)
        {
            notes.Add(
                $"Allocated pages ({measurements.UsedMb} MB) exceed the size the data files report ({measurements.DataFileMb} MB); "
                + "the measurement is conservative and may overstate usage.");
        }

        var level = EvaluateLevel(usedPercentOfMax, options);

        if (level != CapacityLevel.Normal)
        {
            notes.Add(CapacityLevel.Describe(level));
        }

        return new CapacitySnapshot(
            databaseName,
            measurements.UsedMb,
            measurements.DataFileMb,
            ceilingMb,
            budgetMb,
            usedPercentOfMax,
            usedPercentOfBudget,
            level,
            measuredAtUtc,
            notes);
    }

    /// <summary>The rung of the ladder a fill percentage lands on.</summary>
    public static string EvaluateLevel(double usedPercentOfMax, CapacityOptions options)
    {
        // Read through the ordered view: a configuration that typed the rungs out of order still
        // describes a ladder that climbs, which is the only kind worth evaluating against.
        var (compactEarly, trim, healthOnly, emergency) = options.OrderedThresholds;

        if (usedPercentOfMax >= emergency)
        {
            return CapacityLevel.Emergency;
        }

        if (usedPercentOfMax >= healthOnly)
        {
            return CapacityLevel.HealthOnly;
        }

        if (usedPercentOfMax >= trim)
        {
            return CapacityLevel.Trim;
        }

        if (usedPercentOfMax >= compactEarly)
        {
            return CapacityLevel.CompactEarly;
        }

        return CapacityLevel.Normal;
    }
}

/// <summary>What the catalog views reported for one database, before any decision is made on it.</summary>
/// <param name="UsedMb">Pages allocated to objects, i.e. the space the data really occupies.</param>
/// <param name="DataFileMb">Space the data files occupy on disk.</param>
/// <param name="MaxFileMb">Sum of the data files' growth limits, or 0 when at least one is unlimited.</param>
/// <param name="MaxIsUnlimited">True when any data file may grow without a limit (<c>max_size = -1</c>).</param>
/// <param name="LogFileMb">Space the log file occupies, reported for context only.</param>
public readonly record struct CapacityMeasurements(
    long UsedMb,
    long DataFileMb,
    long MaxFileMb,
    bool MaxIsUnlimited,
    long LogFileMb);