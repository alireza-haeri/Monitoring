namespace Web.Monitoring.Storage;

/// <summary>
/// The only place that talks to SQL Server: it creates the two tables once, then appends
/// rows. Both tables are plain time series - a UTC timestamp, a name and a value - so
/// pointing a Grafana MSSQL data source at the database is all the wiring it needs.
/// </summary>
public sealed class MonitoringRepository
{
    /// <summary>
    /// Written to run every time a probe opens the database until it succeeds once; every
    /// statement is guarded, so running it twice is harmless. The schema is created by the
    /// first probe rather than at startup so an unreachable database cannot stop the host.
    /// </summary>
    private const string SchemaSql = """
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

    private const string InsertHealthSql = """
        INSERT INTO dbo.HealthChecks (CheckedAtUtc, Target, Status, HttpStatusCode, DurationMs, Payload, [Error])
        VALUES (@CheckedAtUtc, @Target, @Status, @HttpStatusCode, @DurationMs, @Payload, @Error);
        """;

    private const int PayloadMaxLength = 20000;
    private const int ErrorMaxLength = 1000;

    private readonly string _connectionString;
    private readonly ILogger<MonitoringRepository> _logger;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _schemaReady;

    public MonitoringRepository(IOptions<MonitoringOptions> options, ILogger<MonitoringRepository> logger)
    {
        _connectionString = options.Value.ConnectionString;
        _logger = logger;
    }

    public async Task WriteMetricsAsync(IReadOnlyList<MetricSample> samples, CancellationToken cancellationToken)
    {
        if (samples.Count == 0)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);

        // Bulk copy: one scrape is dozens of samples, and a single INSERT per row would
        // turn a scrape into dozens of round trips.
        using var table = BuildMetricsTable(samples);
        using var bulkCopy = new SqlBulkCopy(connection)
        {
            DestinationTableName = "dbo.MetricSamples",
            BulkCopyTimeout = 120,
            BatchSize = 500
        };

        foreach (DataColumn column in table.Columns)
        {
            bulkCopy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        }

        await bulkCopy.WriteToServerAsync(table, cancellationToken);
    }

    public async Task WriteHealthCheckAsync(HealthSample sample, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new SqlCommand(InsertHealthSql, connection);

        command.Parameters.AddWithValue("@CheckedAtUtc", sample.CheckedAtUtc);
        command.Parameters.AddWithValue("@Target", Truncate(sample.Target, 100));
        command.Parameters.AddWithValue("@Status", Truncate(sample.Status, 32));
        command.Parameters.AddWithValue("@HttpStatusCode", (object?)sample.HttpStatusCode ?? DBNull.Value);
        command.Parameters.AddWithValue("@DurationMs", sample.DurationMs);
        command.Parameters.AddWithValue("@Payload", (object?)Truncate(sample.Payload, PayloadMaxLength) ?? DBNull.Value);
        command.Parameters.AddWithValue("@Error", (object?)Truncate(sample.Error, ErrorMaxLength) ?? DBNull.Value);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            throw new InvalidOperationException(
                "Monitoring:ConnectionString is not configured, so there is nowhere to store what the probes collect.");
        }

        await EnsureSchemaAsync(cancellationToken);

        var connection = new SqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaReady)
        {
            return;
        }

        await _schemaLock.WaitAsync(cancellationToken);
        try
        {
            if (_schemaReady)
            {
                return;
            }

            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(SchemaSql, connection) { CommandTimeout = 60 };
            await command.ExecuteNonQueryAsync(cancellationToken);

            _schemaReady = true;
            _logger.LogInformation("Monitoring schema is ready in the configured database.");
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    private static DataTable BuildMetricsTable(IReadOnlyList<MetricSample> samples)
    {
        var table = new DataTable();
        table.Columns.Add("CollectedAtUtc", typeof(DateTime));
        table.Columns.Add("MetricName", typeof(string));
        table.Columns.Add("MetricType", typeof(string));
        table.Columns.Add("Labels", typeof(string));
        table.Columns.Add("Value", typeof(double));

        foreach (var sample in samples)
        {
            table.Rows.Add(
                sample.CollectedAtUtc,
                Truncate(sample.MetricName, 200),
                (object?)sample.MetricType ?? DBNull.Value,
                (object?)Truncate(sample.Labels, 1000) ?? DBNull.Value,
                sample.Value);
        }

        return table;
    }

    /// <summary>
    /// An over-long string would fail the whole batch, so it is cut to the column width
    /// instead of losing the row.
    /// </summary>
    private static string? Truncate(string? value, int maxLength) =>
        value is null || value.Length <= maxLength ? value : value[..maxLength];
}
