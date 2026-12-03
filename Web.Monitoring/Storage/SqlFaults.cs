namespace Web.Monitoring.Storage;

/// <summary>
/// Recognises the SQL Server errors that mean "the database is out of room", and nothing
/// else.
/// <para>
/// The previous build of this monitor keyed its emergency cleanup on error 1105 alone. The
/// database in production refused writes with 1101 instead, so the escape hatch never fired
/// and the monitor spent weeks reporting the same failure every minute. Every code that can
/// mean "no room" is therefore listed here, and the message is checked as well as the number,
/// because the same condition surfaces under different numbers depending on the edition,
/// the filegroup layout and whether the log or the data file ran out.
/// </para>
/// </summary>
public static class SqlFaults
{
    /// <summary>Could not allocate a new page: the filegroup has no room left.</summary>
    public const int CouldNotAllocatePage = 1101;

    /// <summary>Filegroup full, or the file has reached its maximum size.</summary>
    public const int FilegroupFull = 1105;

    /// <summary>The transaction log is full.</summary>
    public const int LogFull = 9002;

    /// <summary>
    /// True when the exception (or any error inside it - SqlBulkCopy and batched statements
    /// surface the real cause as a child error) means the database ran out of room.
    /// </summary>
    public static bool IsSpaceFault(SqlException? exception)
    {
        if (exception is null)
        {
            return false;
        }

        foreach (SqlError error in exception.Errors)
        {
            if (IsSpaceError(error.Number, error.Message))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The number-and-message test on its own, so it can be exercised without a server.
    /// A known code settles it; an unknown code is still accepted when the text leaves no
    /// doubt, which is what covers the editions that report this differently.
    /// </summary>
    public static bool IsSpaceError(int number, string? message)
    {
        if (number is CouldNotAllocatePage or FilegroupFull or LogFull)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        // An unknown number is still accepted when the text leaves no doubt: the same
        // condition is reported under different numbers by different editions, by the log
        // file rather than the data file, and by bulk-load paths.
        return ContainsAny(
            message,
            "not enough free disk space",
            "filegroup",
            "maximum size",
            "has reached the maximum",
            "log file",
            "The transaction log for database",
            "database is full",
            "Could not allocate new page");
    }

    /// <summary>A short, loggable description of every error in the exception.</summary>
    public static string Describe(SqlException? exception)
    {
        if (exception is null)
        {
            return "(no exception)";
        }

        var parts = new List<string>();

        foreach (SqlError error in exception.Errors)
        {
            parts.Add($"[{error.Number}] {error.Message}");
        }

        return parts.Count == 0 ? exception.Message : string.Join(" | ", parts);
    }

    /// <summary>
    /// True when the failure looks transient (a connection blip, a failover, a deadlock) and
    /// is therefore worth retrying with a backoff rather than reporting as a configuration
    /// problem.
    /// </summary>
    public static bool IsTransient(SqlException? exception)
    {
        if (exception is null)
        {
            return false;
        }

        foreach (SqlError error in exception.Errors)
        {
            // 233, 10053-10054, 10060, -2: network and instance-level trouble.
            // 1205: deadlock. 1222: lock timeout. 1101/1105/9002 are *not* transient - they
            // need space, not patience - and are excluded here on purpose.
            if (error.Number is -2 or 233 or 615 or 1205 or 1222 or 10053 or 10054 or 10060 or 4060 or 40197 or 40501 or 40540)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsAny(string message, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (message.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Thrown when a write was refused because the database is out of room. It carries the
/// measurement that was current when the write failed, so the log says not only "it failed"
/// but "it failed at 98% of a 1 GB file" - which is the sentence that turns a mysterious 503
/// into an action.
/// </summary>
public sealed class StorageCapacityException : InvalidOperationException
{
    public StorageCapacityException(string message, CapacitySnapshot? capacity, Exception? inner)
        : base(BuildMessage(message, capacity), inner)
    {
        Capacity = capacity;
    }

    /// <summary>The capacity measurement that was current, when one was available.</summary>
    public CapacitySnapshot? Capacity { get; }

    private static string BuildMessage(string message, CapacitySnapshot? capacity) =>
        capacity is null
            ? message
            : $"{message} (database {capacity.DatabaseName} is at {capacity.UsedPercentOfMax:0.#}% of its {capacity.MaxMb} MB ceiling, level {capacity.Level}).";
}