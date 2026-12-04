using System.Globalization;

namespace Web.Monitoring.Storage;

/// <summary>
/// The T-SQL the maintenance jobs run, and nothing else: every method here returns text, and
/// the repository supplies the parameters and the transaction. Keeping the two apart is what
/// makes the statements reviewable - the interesting question about a compaction is whether the
/// aggregation is right, and that is hard to answer while it is buried in C# string building
/// inside a loop.
/// <para>
/// Bucket widths are written as literals and only time bounds, name filters and batch sizes are
/// parameters. A handful of distinct bucket widths means a handful of cached plans, and in
/// exchange no statement depends on a parameter the caller could get wrong.
/// </para>
/// <para>
/// <paramref name="nameFilter"/> is the fragment that decides which metrics a job owns -
/// <c>(MetricName LIKE @n0 AND MetricName NOT LIKE @n1)</c> and so on. It is never empty for a
/// metric job, because two jobs must never summarise or delete the same series: the first one to
/// delete the raw rows would leave the second one summarising a window it can no longer read,
/// and the summary would quietly lose what was already gone.
/// </para>
/// <para>
/// Three rules every statement here follows, each learned from the build that filled a database:
/// </para>
/// <list type="number">
/// <item><description>
/// <b>Everything is scoped to a time range.</b> No statement says "older than" without also
/// saying "and not newer than", so a pass works in bounded spans instead of one transaction
/// that swallows the whole backlog and dies on a command timeout.
/// </description></item>
/// <item><description>
/// <b>A summarising insert is always preceded by the delete of what it replaces.</b> That is
/// what makes a pass idempotent: a crash half way through leaves the database as it was, and
/// the next pass redoes the same span from the same raw rows.
/// </description></item>
/// <item><description>
/// <b>No lock hints.</b> The previous build carried <c>ROWLOCK</c>, which buys nothing: SQL
/// Server escalates to a table lock at five thousand rows whatever the hint says, and the hint
/// only adds overhead and forces plan choices the optimiser would not have made.
/// </description></item>
/// </list>
/// </summary>
public static class MaintenanceSql
{
    /// <summary>Oldest raw metric row older than a cutoff and inside a job's name filter.</summary>
    public static string OldestMetricSql(string nameFilter) =>
        $$"""
        SET NOCOUNT ON;
        SELECT MIN(CollectedAtUtc) FROM dbo.MetricSamples
        WHERE CollectedAtUtc < @Cutoff AND {{nameFilter}};
        """;

    /// <summary>Oldest raw health row older than a cutoff, or null when there is nothing to do.</summary>
    public const string OldestHealthSql = """
        SET NOCOUNT ON;
        SELECT MIN(CheckedAtUtc) FROM dbo.HealthChecks WHERE CheckedAtUtc < @Cutoff;
        """;

    /// <summary>How many raw rows a span holds: what says whether the span was too big for one transaction.</summary>
    public static string CountMetricRowsSql(string nameFilter) =>
        $$"""
        SET NOCOUNT ON;
        SELECT COUNT_BIG(*) FROM dbo.MetricSamples
        WHERE CollectedAtUtc >= @From AND CollectedAtUtc < @To AND {{nameFilter}};
        """;

    /// <summary>The same, for health rows.</summary>
    public const string CountHealthRowsSql = """
        SET NOCOUNT ON;
        SELECT COUNT_BIG(*) FROM dbo.HealthChecks WHERE CheckedAtUtc >= @From AND CheckedAtUtc < @To;
        """;

    // -----------------------------------------------------------------------
    // Summarising: delete the window, then insert the summaries of it.
    // -----------------------------------------------------------------------

    /// <summary>Removes the metric summaries of one bucket width inside one time window.</summary>
    public static string DeleteMetricRollupWindow(int bucketMinutes, string nameFilter) =>
        $$"""
        DELETE FROM dbo.MetricRollups
        WHERE BucketMinutes = {{Literal(bucketMinutes)}}
          AND BucketStartUtc >= @From AND BucketStartUtc < @To
          AND {{nameFilter}};
        """;

    /// <summary>Removes the health summaries of one bucket width inside one time window.</summary>
    public static string DeleteHealthRollupWindow(int bucketMinutes) =>
        $$"""
        DELETE FROM dbo.HealthRollups
        WHERE BucketMinutes = {{Literal(bucketMinutes)}} AND BucketStartUtc >= @From AND BucketStartUtc < @To;
        """;

    /// <summary>
    /// Summarises raw metric rows into one layer.
    /// <para>
    /// First and last are taken by row number over the bucket, not by <c>MIN</c>/<c>MAX</c> of
    /// the value: a counter that went 10, 11, 12 has to summarise as first 10 / last 12, so that
    /// <c>ValueLast - ValueFirst</c> is the real increase over the bucket. Averaging those three
    /// gives 11 - a number that never existed, and one a rate panel would read as a story that
    /// never happened.
    /// </para>
    /// </summary>
    public static string InsertMetricsFromRaw(int bucketMinutes, string nameFilter) =>
        $$"""
        ;WITH bucketed AS
        (
            SELECT
                bucket = {{BucketOf("CollectedAtUtc", bucketMinutes)}},
                s.MetricName,
                s.MetricType,
                s.Labels,
                s.Value,
                s.CollectedAtUtc,
                s.Id
            FROM dbo.MetricSamples AS s
            WHERE s.CollectedAtUtc >= @From AND s.CollectedAtUtc < @To AND {{nameFilter}}
        ),
        ranked AS
        (
            SELECT
                bucket, MetricName, MetricType, Labels, Value, CollectedAtUtc,
                first_in_bucket = ROW_NUMBER() OVER (PARTITION BY bucket, MetricName, Labels ORDER BY CollectedAtUtc ASC, Id ASC),
                last_in_bucket  = ROW_NUMBER() OVER (PARTITION BY bucket, MetricName, Labels ORDER BY CollectedAtUtc DESC, Id DESC)
            FROM bucketed
        )
        INSERT INTO dbo.MetricRollups
            (BucketStartUtc, BucketMinutes, MetricName, MetricType, Labels,
             ValueFirst, ValueLast, ValueAvg, ValueMin, ValueMax, SampleCount)
        SELECT
            bucket,
            {{Literal(bucketMinutes)}},
            MetricName,
            MAX(MetricType),
            MAX(Labels),
            MAX(CASE WHEN first_in_bucket = 1 THEN Value END),
            MAX(CASE WHEN last_in_bucket = 1 THEN Value END),
            AVG(Value),
            MIN(Value),
            MAX(Value),
            COUNT_BIG(*)
        FROM ranked
        GROUP BY bucket, MetricName, Labels;
        """;

    /// <summary>Summarises one layer of metric rollups into the next one, coarser.</summary>
    public static string InsertMetricsFromRollups(int sourceBucketMinutes, int targetBucketMinutes, string nameFilter) =>
        $$"""
        ;WITH src AS
        (
            SELECT
                bucket = {{BucketOf("BucketStartUtc", targetBucketMinutes)}},
                MetricName, MetricType, Labels,
                ValueFirst, ValueLast, ValueAvg, ValueMin, ValueMax, SampleCount
            FROM dbo.MetricRollups
            WHERE BucketMinutes = {{Literal(sourceBucketMinutes)}}
              AND BucketStartUtc >= @From AND BucketStartUtc < @To
              AND {{nameFilter}}
        )
        INSERT INTO dbo.MetricRollups
            (BucketStartUtc, BucketMinutes, MetricName, MetricType, Labels,
             ValueFirst, ValueLast, ValueAvg, ValueMin, ValueMax, SampleCount)
        SELECT
            bucket,
            {{Literal(targetBucketMinutes)}},
            MetricName,
            MAX(MetricType),
            MAX(Labels),
            MIN(ValueFirst),
            MAX(ValueLast),
            -- Weighted by how many samples each source bucket held, so a bucket built from a
            -- quiet hour is not averaged with one built from a busy hour as if the two were equal.
            SUM(ValueAvg * SampleCount) / NULLIF(SUM(SampleCount), 0),
            MIN(ValueMin),
            MAX(ValueMax),
            SUM(SampleCount)
        FROM src
        GROUP BY bucket, MetricName, Labels;
        """;

    /// <summary>
    /// Summarises raw health rows into one layer: the last answer of the bucket, plus how the
    /// bucket behaved overall.
    /// </summary>
    public static string InsertHealthFromRaw(int bucketMinutes) =>
        $$"""
        ;WITH bucketed AS
        (
            SELECT
                bucket = {{BucketOf("CheckedAtUtc", bucketMinutes)}},
                h.Target,
                h.Status,
                h.HttpStatusCode,
                h.DurationMs,
                h.CheckedAtUtc,
                h.Id
            FROM dbo.HealthChecks AS h
            WHERE h.CheckedAtUtc >= @From AND h.CheckedAtUtc < @To
        ),
        ranked AS
        (
            SELECT
                bucket, Target, Status, HttpStatusCode, DurationMs, CheckedAtUtc,
                last_in_bucket = ROW_NUMBER() OVER (PARTITION BY bucket, Target ORDER BY CheckedAtUtc DESC, Id DESC)
            FROM bucketed
        )
        INSERT INTO dbo.HealthRollups
            (BucketStartUtc, BucketMinutes, Target, LastStatus, LastHttpStatusCode,
             AvgDurationMs, MaxDurationMs, HealthyCount, UnhealthyCount, SampleCount)
        SELECT
            bucket,
            {{Literal(bucketMinutes)}},
            Target,
            MAX(CASE WHEN last_in_bucket = 1 THEN Status END),
            MAX(CASE WHEN last_in_bucket = 1 THEN HttpStatusCode END),
            CAST(AVG(1.0 * DurationMs) AS INT),
            MAX(DurationMs),
            SUM(CASE WHEN Status = N'Healthy' THEN 1 ELSE 0 END),
            SUM(CASE WHEN Status <> N'Healthy' THEN 1 ELSE 0 END),
            COUNT_BIG(*)
        FROM ranked
        GROUP BY bucket, Target;
        """;

    /// <summary>Summarises one layer of health rollups into the next one.</summary>
    public static string InsertHealthFromRollups(int sourceBucketMinutes, int targetBucketMinutes) =>
        $$"""
        ;WITH src AS
        (
            SELECT
                bucket = {{BucketOf("BucketStartUtc", targetBucketMinutes)}},
                Target, LastStatus, LastHttpStatusCode,
                AvgDurationMs, MaxDurationMs, HealthyCount, UnhealthyCount, SampleCount,
                last_in_bucket = ROW_NUMBER() OVER (
                    PARTITION BY {{BucketOf("BucketStartUtc", targetBucketMinutes)}}, Target
                    ORDER BY BucketStartUtc DESC)
            FROM dbo.HealthRollups
            WHERE BucketMinutes = {{Literal(sourceBucketMinutes)}} AND BucketStartUtc >= @From AND BucketStartUtc < @To
        )
        INSERT INTO dbo.HealthRollups
            (BucketStartUtc, BucketMinutes, Target, LastStatus, LastHttpStatusCode,
             AvgDurationMs, MaxDurationMs, HealthyCount, UnhealthyCount, SampleCount)
        SELECT
            bucket,
            {{Literal(targetBucketMinutes)}},
            Target,
            MAX(CASE WHEN last_in_bucket = 1 THEN LastStatus END),
            MAX(CASE WHEN last_in_bucket = 1 THEN LastHttpStatusCode END),
            -- Weighted the same way, and in float first: integer division of two BIGINTs would
            -- throw away the fraction of every hour's average before it is rounded.
            CAST(SUM(1.0 * AvgDurationMs * SampleCount) / NULLIF(SUM(SampleCount), 0) AS INT),
            MAX(MaxDurationMs),
            SUM(HealthyCount),
            SUM(UnhealthyCount),
            SUM(SampleCount)
        FROM src
        GROUP BY bucket, Target;
        """;

    // -----------------------------------------------------------------------
    // Deleting.
    // -----------------------------------------------------------------------

    /// <summary>
    /// Deletes the raw metric rows of one span that a job owns and has outlived its retention.
    /// <para>
    /// One statement per span, on purpose. It makes the span the unit that is either entirely
    /// done or entirely not: a half-deleted span could be summarised again from the rows that
    /// survived, and the summary would quietly lose the rows already gone.
    /// </para>
    /// </summary>
    public static string DeleteMetricRawSql(string nameFilter) =>
        $$"""
        DELETE FROM dbo.MetricSamples
        WHERE CollectedAtUtc >= @From
          AND CollectedAtUtc < @To
          AND CollectedAtUtc < @Cutoff
          AND {{nameFilter}};
        """;

    /// <summary>Deletes the raw health rows of one span.</summary>
    public const string DeleteHealthRawSql = """
        DELETE FROM dbo.HealthChecks
        WHERE CheckedAtUtc >= @From
          AND CheckedAtUtc < @To
          AND CheckedAtUtc < @Cutoff;
        """;

    /// <summary>Deletes metric rollups of one layer that have outlived it, in batches.</summary>
    public static string PurgeMetricRollupsSql(string nameFilter) =>
        BatchedDelete(
            "dbo.MetricRollups",
            "BucketMinutes = @BucketMinutes AND BucketStartUtc < @ExpiresBefore AND " + nameFilter,
            "BucketStartUtc");

    /// <summary>Deletes health rollups of one layer that have outlived it, in batches.</summary>
    public static readonly string PurgeHealthRollupsSql = BatchedDelete(
        "dbo.HealthRollups",
        "BucketMinutes = @BucketMinutes AND BucketStartUtc < @ExpiresBefore",
        "BucketStartUtc");

    /// <summary>The emergency purge: the oldest raw metric rows, however young the policy says they are.</summary>
    public static readonly string EmergencyMetricSql = BatchedDelete(
        "dbo.MetricSamples",
        "CollectedAtUtc < @Cutoff",
        "CollectedAtUtc");

    /// <summary>The emergency purge for health rows.</summary>
    public static readonly string EmergencyHealthSql = BatchedDelete(
        "dbo.HealthChecks",
        "CheckedAtUtc < @Cutoff",
        "CheckedAtUtc");

    /// <summary>Drops maintenance-journal entries older than the configured history, in batches.</summary>
    public static readonly string PruneRunLogSql = BatchedDelete(
        "dbo.MaintenanceRuns",
        "StartedAtUtc < @Cutoff",
        "StartedAtUtc");

    /// <summary>Records one pass in the maintenance journal.</summary>
    public const string InsertRunSql = """
        INSERT INTO dbo.MaintenanceRuns
            (StartedAtUtc, FinishedAtUtc, [Trigger], Kind, Status, RawDeleted, RollupsInserted, Spans, DurationMs, [Message])
        VALUES
            (@StartedAtUtc, @FinishedAtUtc, @Trigger, @Kind, @Status, @RawDeleted, @RollupsInserted, @Spans, @DurationMs, @Message);
        """;

    /// <summary>
    /// Builds <c>DBCC SHRINKFILE</c> for one data file. The name comes from
    /// <c>sys.database_files</c> and is escaped here, because a DBCC argument cannot be a
    /// parameter.
    /// </summary>
    public static string ShrinkFile(string fileName)
    {
        // A DBCC argument cannot be a parameter, so the name from sys.database_files is
        // escaped here instead. Single quotes are doubled, which is the only escape T-SQL
        // understands inside a string literal.
        var escaped = fileName.Replace("'", "''");
        return $"DBCC SHRINKFILE (N'{escaped}');";
    }

    /// <summary>
    /// Builds a batched delete: at most <c>@BatchRows</c> rows matching a predicate, chosen oldest
    /// first, by key.
    /// </summary>
    /// <remarks>
    /// <para>
    /// These five statements were written as <c>DELETE TOP (@BatchRows) ... ORDER BY</c> and were
    /// rejected by the host's SQL Server with error 156, "Incorrect syntax near the keyword
    /// 'ORDER'". Nothing caught it because nothing had ever run them: the maintenance jobs came
    /// before the purges in a pass, and every earlier host failed before reaching a purge. The
    /// keyset form below is the same work in a shape that does not depend on how a given edition or
    /// compatibility level feels about <c>ORDER BY</c> inside a <c>DELETE</c>.
    /// </para>
    /// <para>
    /// It is also exact where the old form was not. <c>DELETE TOP</c> deletes "up to N" in an order
    /// the server is free to ignore, so a batch could pass over the oldest rows; the inner select
    /// names the keys and the outer statement deletes precisely those.
    /// </para>
    /// <para>
    /// Both halves carry the predicate. The inner one chooses which keys are oldest; the outer one
    /// deletes those keys and nothing else, so a row that has become eligible between the two is
    /// not swept up by a statement that counted rows before it existed.
    /// </para>
    /// </remarks>
    private static string BatchedDelete(string table, string predicate, string oldestFirst) =>
        $$"""
        DELETE FROM {{table}}
        WHERE {{predicate}}
          AND Id IN (
              SELECT TOP (@BatchRows) Id FROM {{table}}
              WHERE {{predicate}}
              ORDER BY {{oldestFirst}});
        """;

    /// <summary>The anchor both this file and <see cref="BucketMath.EpochUtc"/> count buckets from.</summary>
    public const string EpochParameter = "@EpochUtc";

    /// <summary>
    /// The bucket a timestamp falls into, in the same integer arithmetic <see cref="BucketMath"/>
    /// uses: minutes since the epoch, divided by the bucket width, multiplied back. Integer
    /// division truncates, which for any timestamp after the epoch is the same as rounding down -
    /// and every monitoring row is after the epoch.
    /// </summary>
    private static string BucketOf(string column, int bucketMinutes)
    {
        var width = Literal(bucketMinutes);
        return $"DATEADD(MINUTE, (DATEDIFF(MINUTE, {EpochParameter}, {column}) / {width}) * {width}, {EpochParameter})";
    }

    private static string Literal(int value) => value.ToString(CultureInfo.InvariantCulture);
}