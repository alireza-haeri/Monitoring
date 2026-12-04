namespace Web.Monitoring.Storage;

/// <summary>
/// Every statement that creates something in a monitoring database, in one place.
/// <para>
/// All of it is guarded, so running the whole thing against a database that already has the
/// objects is a no-op. That matters twice over: the schema is created by the first probe
/// rather than at startup (an unreachable database must not stop the host), and the maintenance
/// jobs run against databases this instance has never seen, including ones the previous build
/// already prepared.
/// </para>
/// <para>
/// The two raw tables are deliberately byte-for-byte what they have always been. The shipped
/// Grafana dashboard reads them directly, and a rewrite that changed their shape would blank
/// eighty panels to fix a storage problem the dashboard knows nothing about.
/// </para>
/// </summary>
public static class MonitoringSchema
{
    /// <summary><c>dbo.MetricSamples</c> and <c>dbo.HealthChecks</c>: the raw time series.</summary>
    public const string RawTablesSql = """
        IF OBJECT_ID(N'dbo.MetricSamples', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.MetricSamples
            (
                Id             BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_MetricSamples PRIMARY KEY,
                CollectedAtUtc DATETIME2(3)   NOT NULL,
                MetricName     NVARCHAR(200)  NOT NULL,
                MetricType     NVARCHAR(32)   NULL,
                Labels         NVARCHAR(1000) NULL,
                Value          FLOAT          NOT NULL
            );

            CREATE INDEX IX_MetricSamples_CollectedAtUtc ON dbo.MetricSamples (CollectedAtUtc);
            CREATE INDEX IX_MetricSamples_MetricName ON dbo.MetricSamples (MetricName, CollectedAtUtc);
        END

        IF OBJECT_ID(N'dbo.HealthChecks', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.HealthChecks
            (
                Id             BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_HealthChecks PRIMARY KEY,
                CheckedAtUtc   DATETIME2(3)   NOT NULL,
                Target         NVARCHAR(100)  NOT NULL,
                Status         NVARCHAR(32)   NOT NULL,
                HttpStatusCode INT            NULL,
                DurationMs     INT            NOT NULL,
                Payload        NVARCHAR(MAX)  NULL,
                [Error]        NVARCHAR(1000) NULL
            );

            CREATE INDEX IX_HealthChecks_Target_CheckedAtUtc ON dbo.HealthChecks (Target, CheckedAtUtc);
        END
        """;

    /// <summary>
    /// The summarised layers. They live in their own tables rather than as flagged rows inside
    /// the raw ones, for three reasons that each mattered: the dashboard keeps reading the raw
    /// tables unchanged; a counter is summarised as first/last rather than averaged, because an
    /// average of a counter means nothing; and a layer can be deleted on its own schedule without
    /// touching the rows below it.
    /// </summary>
    public const string RollupTablesSql = """
        IF OBJECT_ID(N'dbo.MetricRollups', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.MetricRollups
            (
                Id             BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_MetricRollups PRIMARY KEY,
                BucketStartUtc DATETIME2(3)   NOT NULL,
                BucketMinutes  INT            NOT NULL,
                MetricName     NVARCHAR(200)  NOT NULL,
                MetricType     NVARCHAR(32)   NULL,
                Labels         NVARCHAR(1000) NULL,
                ValueFirst     FLOAT          NOT NULL,
                ValueLast      FLOAT          NOT NULL,
                ValueAvg       FLOAT          NOT NULL,
                ValueMin       FLOAT          NOT NULL,
                ValueMax       FLOAT          NOT NULL,
                SampleCount    BIGINT         NOT NULL
            );

            CREATE INDEX IX_MetricRollups_BucketStartUtc ON dbo.MetricRollups (BucketStartUtc, BucketMinutes);
            CREATE INDEX IX_MetricRollups_MetricName ON dbo.MetricRollups (MetricName, BucketStartUtc);
        END

        IF OBJECT_ID(N'dbo.HealthRollups', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.HealthRollups
            (
                Id                 BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_HealthRollups PRIMARY KEY,
                BucketStartUtc     DATETIME2(3)   NOT NULL,
                BucketMinutes      INT            NOT NULL,
                Target             NVARCHAR(100)  NOT NULL,
                LastStatus         NVARCHAR(32)   NOT NULL,
                LastHttpStatusCode INT            NULL,
                AvgDurationMs      INT            NOT NULL,
                MaxDurationMs      INT            NOT NULL,
                HealthyCount       BIGINT         NOT NULL,
                UnhealthyCount     BIGINT         NOT NULL,
                SampleCount        BIGINT         NOT NULL
            );

            CREATE INDEX IX_HealthRollups_BucketStartUtc ON dbo.HealthRollups (BucketStartUtc, BucketMinutes);
            CREATE INDEX IX_HealthRollups_Target ON dbo.HealthRollups (Target, BucketStartUtc);
        END
        """;

    /// <summary>
    /// The maintenance journal: one row per pass, with what triggered it and what it did.
    /// <para>
    /// It exists because "the database changed shape overnight" has to be answerable from the
    /// database itself. On shared hosting there is no log file to read and no SQL Agent job
    /// history to look at, so the monitor keeps its own evidence.
    /// </para>
    /// <para>
    /// Two column names here are bracketed, and both have to be. <c>TRIGGER</c> is reserved in
    /// T-SQL, and <c>MESSAGE</c> is reserved in some compatibility levels. An unquoted reserved
    /// word is not a local fault: this batch is all-or-nothing, so one bad word takes the four
    /// other <c>CREATE TABLE</c> statements down with it, and every maintenance job then reports
    /// a table that does not exist. The inserts have always bracketed both; these creates were
    /// the only place that did not.
    /// </para>
    /// <para>
    /// The comments inside this script are <c>--</c>. They are not C# comments: <c>//</c> is a
    /// division operator to SQL Server, and writing one here once cost a debugging round.
    /// </para>
    /// </summary>
    public const string RunLogTableSql = """
        IF OBJECT_ID(N'dbo.MaintenanceRuns', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.MaintenanceRuns
            (
                Id               BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_MaintenanceRuns PRIMARY KEY,
                StartedAtUtc     DATETIME2(3)   NOT NULL,
                FinishedAtUtc    DATETIME2(3)   NULL,
                -- [Trigger] and [Message] are bracketed on purpose; see the remarks above.
                [Trigger]        NVARCHAR(32)   NOT NULL,
                Kind             NVARCHAR(32)   NOT NULL,
                Status           NVARCHAR(32)   NOT NULL,
                RawDeleted       BIGINT         NOT NULL DEFAULT 0,
                RollupsInserted  BIGINT         NOT NULL DEFAULT 0,
                Spans            INT            NOT NULL DEFAULT 0,
                DurationMs       BIGINT         NOT NULL DEFAULT 0,
                [Message]        NVARCHAR(1000) NULL
            );

            CREATE INDEX IX_MaintenanceRuns_StartedAtUtc ON dbo.MaintenanceRuns (StartedAtUtc);
        END
        """;

    /// <summary>Everything the maintenance jobs need, in one batch.</summary>
    public const string MaintenanceTablesSql = RawTablesSql + "\n\n" + RollupTablesSql + "\n\n" + RunLogTableSql;

    /// <summary>Reads the database name, the space in use, and what the data files are allowed to grow to.</summary>
    /// <remarks>
    /// Every column the reader asks for as a whole number is <c>BIGINT</c>, and that is not a style
    /// choice. <c>size</c> and <c>max_size</c> are <c>int</c>, counted in 8-kilobyte pages;
    /// <c>SUM</c> over an <c>int</c> is an <c>int</c>; and multiplying pages by 8 overflows an
    /// <c>int</c> at about two terabytes. So the un-cast version of this query was wrong twice
    /// over: the column's type did not match what the C# asked the driver for, and past two
    /// terabytes the measurement wrapped around to a negative number instead of failing. Casting
    /// inside the <c>CASE</c> settles both - the sum is then a <c>bigint</c> sum, and so is the
    /// column.
    /// </remarks>
    public const string CapacitySql = """
        SET NOCOUNT ON;

        SELECT
            database_name   = DB_NAME(),
            data_file_mb    = SUM(CASE WHEN type = 0 THEN CAST(size AS BIGINT) ELSE 0 END) * 8 / 1024,
            data_max_mb     = SUM(CASE WHEN type = 0 AND max_size <> -1 THEN CAST(max_size AS BIGINT) ELSE 0 END) * 8 / 1024,
            unlimited_files = SUM(CASE WHEN type = 0 AND max_size = -1 THEN 1 ELSE 0 END),
            log_file_mb     = SUM(CASE WHEN type = 1 THEN CAST(size AS BIGINT) ELSE 0 END) * 8 / 1024,
            used_mb         = ISNULL((SELECT SUM(CAST(total_pages AS BIGINT)) * 8 / 1024 FROM sys.allocation_units), 0)
        FROM sys.database_files;
        """;

    /// <summary>Names of the data files, for the optional shrink.</summary>
    public const string DataFileNamesSql = """
        SET NOCOUNT ON;
        SELECT name FROM sys.database_files WHERE type = 0 ORDER BY file_id;
        """;
}