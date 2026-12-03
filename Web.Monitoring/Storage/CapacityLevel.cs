namespace Web.Monitoring.Storage;

/// <summary>
/// The fill levels the capacity ladder steps through, from "nothing to do" to "delete now".
/// They are strings rather than an enum because they travel through the configuration
/// snapshot, the <c>/health</c> body and the admin panel, and a readable word beats a number
/// in all three.
/// </summary>
public static class CapacityLevel
{
    /// <summary>Inside the budget: compaction follows its schedule and nothing else happens.</summary>
    public const string Normal = "normal";

    /// <summary>Above the compact-early threshold: a pass runs now instead of waiting for its hour.</summary>
    public const string CompactEarly = "compact-early";

    /// <summary>Above the trim threshold: the longest retention tiers are shortened and heavy scrapes pause.</summary>
    public const string Trim = "trim";

    /// <summary>Above the health-only threshold: metric writes back off, health rows keep being stored.</summary>
    public const string HealthOnly = "health-only";

    /// <summary>Above the emergency threshold: the oldest raw rows are deleted in batches, whatever the policy says.</summary>
    public const string Emergency = "emergency";

    private static readonly string[] Order = { Normal, CompactEarly, Trim, HealthOnly, Emergency };

    /// <summary>Position on the ladder, 0 for <see cref="Normal"/> and 4 for <see cref="Emergency"/>.</summary>
    public static int Rank(string? level)
    {
        var index = Array.IndexOf(Order, level ?? Normal);
        return index < 0 ? 0 : index;
    }

    /// <summary>
    /// Whether raw metric rows may still be written. Below <see cref="HealthOnly"/> they may:
    /// a database that has stopped accepting the thing it exists to store is not protecting
    /// itself, it is failing, so the cutoff is drawn at "health rows and nothing else".
    /// </summary>
    public static bool AllowsMetricWrites(string? level) => Rank(level) < Rank(HealthOnly);

    /// <summary>True at or above <paramref name="threshold"/>.</summary>
    public static bool IsAtOrAbove(string? level, string threshold) => Rank(level) >= Rank(threshold);

    /// <summary>The plain-language reason a level was chosen, for the log and for <c>/health</c>.</summary>
    public static string Describe(string? level) => level switch
    {
        CompactEarly => "Fill is above the compact-early threshold, so compaction runs ahead of its schedule.",
        Trim => "Fill is above the trim threshold, so the longest retention tiers are shortened and heavy scrapes pause.",
        HealthOnly => "Fill is above the health-only threshold, so metric writes are paused and only health rows are stored.",
        Emergency => "Fill is above the emergency threshold, so the oldest raw rows are being deleted in batches.",
        _ => "Inside the budget."
    };
}