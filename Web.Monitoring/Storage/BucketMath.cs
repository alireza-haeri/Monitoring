namespace Web.Monitoring.Storage;

/// <summary>
/// The arithmetic the maintenance jobs are built on: which bucket a timestamp falls into, and
/// how a backlog is cut into spans.
/// <para>
/// Everything here is integer arithmetic on a fixed epoch, and the generated T-SQL uses
/// exactly the same formula (<c>DATEDIFF(MINUTE, @EpochUtc, t) / @BucketMinutes * @BucketMinutes</c>),
/// so the bucket a row is summarised into in the database is the bucket the engine thinks it
/// is in. That agreement is what makes a pass resumable: after a crash the engine re-reads the
/// oldest surviving row and lands on the same span it was working on, with the same edges.
/// </para>
/// </summary>
public static class BucketMath
{
    /// <summary>
    /// The instant buckets are counted from. A fixed, arbitrary, round epoch keeps the
    /// arithmetic identical in C# and in T-SQL, and keeps buckets aligned on clock hours and
    /// days no matter when the monitor was installed.
    /// </summary>
    public static readonly DateTime EpochUtc = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The bucket a timestamp belongs to: the start of the window of <paramref name="bucketMinutes"/> containing it.</summary>
    public static DateTime FloorToBucket(DateTime timestampUtc, int bucketMinutes)
    {
        if (bucketMinutes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketMinutes), bucketMinutes, "A bucket must be at least one minute wide.");
        }

        var timestamp = EnsureUtc(timestampUtc);
        var minutes = (long)Math.Floor((timestamp - EpochUtc).TotalMinutes / bucketMinutes);

        // A clock behind the epoch would push the bucket before the year 2000, which no
        // monitoring row can legitimately have.
        return minutes <= 0 ? EpochUtc : EpochUtc.AddMinutes(minutes * bucketMinutes);
    }

    /// <summary>
    /// The span width a chain of buckets should be processed in: at least
    /// <paramref name="minimumSpanMinutes"/>, and always a whole number of the widest bucket,
    /// so no bucket of any layer is ever cut in half by a span boundary. A bucket that is split
    /// across two spans would be summarised twice, and the second half would win.
    /// </summary>
    public static int SpanMinutes(int widestBucketMinutes, int minimumSpanMinutes)
    {
        var widest = Math.Max(1, widestBucketMinutes);
        var minimum = Math.Max(1, minimumSpanMinutes);
        var spans = (long)Math.Ceiling((double)minimum / widest);

        return (int)Math.Clamp(spans * widest, 1, 100_800);
    }

    /// <summary>
    /// The first span boundary at or before <paramref name="from"/>, so a pass starts on a
    /// boundary instead of wherever the oldest row happens to be - and so a pass that resumes
    /// after a crash lands on the span it was already working on.
    /// </summary>
    public static DateTime AlignToSpan(DateTime from, int spanMinutes)
    {
        var span = Math.Max(1, spanMinutes);
        var minutes = (long)Math.Floor((EnsureUtc(from) - EpochUtc).TotalMinutes / span);

        return minutes <= 0 ? EpochUtc : EpochUtc.AddMinutes(minutes * span);
    }

    /// <summary>
    /// Walks <c>[from, to)</c> in spans of <paramref name="spanMinutes"/>, aligned to the epoch,
    /// stopping after <paramref name="maxSpans"/> so one pass stays bounded and can resume.
    /// </summary>
    public static IReadOnlyList<TimeRange> Spans(DateTime from, DateTime to, int spanMinutes, int maxSpans)
    {
        var start = AlignToSpan(from, spanMinutes);
        var end = EnsureUtc(to);
        var span = Math.Max(1, spanMinutes);
        var limit = Math.Max(1, maxSpans);

        if (start >= end)
        {
            return Array.Empty<TimeRange>();
        }

        var ranges = new List<TimeRange>();
        var cursor = start;

        while (cursor < end && ranges.Count < limit)
        {
            var next = cursor.AddMinutes(span);
            ranges.Add(new TimeRange(cursor, next > end ? end : next));
            cursor = next;
        }

        return ranges;
    }

    /// <summary>How many spans fit between two instants, for logging and for the resume path.</summary>
    public static int CountSpans(DateTime from, DateTime to, int spanMinutes)
    {
        if (to <= from)
        {
            return 0;
        }

        var span = Math.Max(1, spanMinutes);
        return (int)Math.Ceiling((EnsureUtc(to) - EnsureUtc(from)).TotalMinutes / span);
    }

    private static DateTime EnsureUtc(DateTime timestamp) =>
        timestamp.Kind == DateTimeKind.Utc ? timestamp : timestamp.ToUniversalTime();
}

/// <summary>A half-open time range <c>[From, To)</c>: the unit every maintenance statement works in.</summary>
/// <param name="From">Inclusive start, UTC.</param>
/// <param name="To">Exclusive end, UTC.</param>
public readonly record struct TimeRange(DateTime From, DateTime To)
{
    public double Minutes => (To - From).TotalMinutes;

    public bool Contains(DateTime timestamp) => timestamp >= From && timestamp < To;

    public override string ToString() =>
        $"{From:yyyy-MM-dd HH:mm} .. {To:yyyy-MM-dd HH:mm} UTC ({Minutes:0.#} min)";
}