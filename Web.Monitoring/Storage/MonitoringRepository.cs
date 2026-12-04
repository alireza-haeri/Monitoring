namespace Web.Monitoring.Storage;

/// <summary>
/// Builds the storage section of <c>/health</c> for a host that may be watching several databases.
/// <para>
/// The flat fields describe the first active project, so a reader that only knows the old single
/// database shape keeps working; <c>Projects</c> carries every one of them. "The database is full"
/// only means something once it says which one.
/// </para>
/// </summary>
public static class StorageReport
{
    public static StorageSnapshot Of(ProjectRegistry projects, ProjectSupervisor supervisor)
    {
        var active = projects.ActiveProjects;

        if (active.Count == 0)
        {
            return new StorageSnapshot(
                EngineEnabled: false,
                Capacity: null,
                LastCapacityCheckUtc: null,
                LastCompaction: null,
                LastEmergencyPurge: null,
                WriteFaults: 0,
                MetricWritesPaused: false,
                LastError: new StorageErrorSnapshot(
                    "configuration",
                    "No project is configured, so no database is being watched.",
                    DateTimeOffset.UtcNow))
            {
                Projects = Array.Empty<ProjectStorageSnapshot>()
            };
        }

        var reports = new List<ProjectStorageSnapshot>(active.Count);

        foreach (var project in active)
        {
            var running = supervisor.FindStorage(project.Name);

            // A project with no engine running is reported rather than omitted: "this project is
            // configured but nothing is watching its database" is a fact an operator needs, and a
            // panel that quietly dropped it would look like a project that was never configured.
            var storage = running?.StorageSnapshot() ?? NotRunning(project);

            reports.Add(new ProjectStorageSnapshot(project.Name, storage));
        }

        var first = reports[0].Storage;

        return first with { Projects = reports };
    }

    private static StorageSnapshot NotRunning(ProjectConfig project) => new(
        EngineEnabled: project.Capacity.Enabled,
        Capacity: null,
        LastCapacityCheckUtc: null,
        LastCompaction: null,
        LastEmergencyPurge: null,
        WriteFaults: 0,
        MetricWritesPaused: false,
        LastError: new StorageErrorSnapshot(
            "storage",
            "The storage engine for this project is not running.",
            DateTimeOffset.UtcNow));
}

/// <summary>
/// The append path: the only place that writes new rows, and the one part of storage that has to
/// stay simple enough to trust. It creates the two raw tables once and then bulk-copies them.
/// <para>
/// What happens when a write is <em>refused</em> lives here too, and it is the lesson the previous
/// build did not learn. Its emergency cleanup keyed on one SQL Server error number; production
/// refused writes with a different one, so the escape hatch never fired and the monitor spent weeks
/// reporting the same failure every minute. Every write therefore goes through
/// <see cref="SqlFaults"/>, and a refusal does three things at once: it is counted, it wakes the
/// capacity engine, and it asks for a compaction pass immediately.
/// </para>
/// </summary>
public sealed class MonitoringRepository
{
    private const int PayloadMaxLength = 20000;
    private const int ErrorMaxLength = 1000;
    private const int SchemaCommandTimeoutSeconds = 60;

    private readonly string _connectionString;
    private readonly StorageOptions _storage;
    private readonly StorageState _state;
    private readonly MaintenanceCoordinator _coordinator;
    private readonly ILogger<MonitoringRepository> _logger;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);

    /// <summary>
    /// The payload and status stored for each target last time, used only when payload
    /// de-duplication is switched on. Bounded by the number of configured targets, never by the
    /// number of rows.
    /// </summary>
    private readonly ConcurrentDictionary<string, (string Status, string? Payload)> _lastPayloads = new(StringComparer.Ordinal);

    private bool _schemaReady;

    public MonitoringRepository(
        ProjectConfig project,
        StorageState state,
        MaintenanceCoordinator coordinator,
        ILogger<MonitoringRepository> logger)
    {
        ArgumentNullException.ThrowIfNull(project);

        // One project, one database. Everything the append path needs is read from the project
        // it was built for, so two projects can never write to each other's tables by accident.
        _connectionString = project.ConnectionString;
        _storage = project.Storage;
        _state = state;
        _coordinator = coordinator;
        _logger = logger;
    }

    /// <summary>
    /// Appends one scrape. Bulk copy rather than one INSERT per row: a scrape is dozens of samples
    /// and a single statement per row would turn every probe into dozens of round trips.
    /// </summary>
    public async Task WriteMetricsAsync(IReadOnlyList<MetricSample> samples, CancellationToken cancellationToken)
    {
        if (samples.Count == 0)
        {
            return;
        }

        // The collectors already stop scraping at this rung; this is the second net, for a scrape
        // that was already in flight when the ladder moved. One read of one flag, no waiting.
        if (_state.MetricWritesPaused)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);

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

        try
        {
            await bulkCopy.WriteToServerAsync(table, cancellationToken);
        }
        catch (SqlException exception) when (SqlFaults.IsSpaceFault(exception))
        {
            ReportRefusedWrite("storing metric samples", exception);
            throw new StorageCapacityException("Metric samples could not be stored.", _state.Capacity, exception);
        }
    }

    /// <summary>Appends one probe result.</summary>
    public async Task WriteHealthCheckAsync(HealthSample sample, CancellationToken cancellationToken)
    {
        // The ladder is asked before the connection is opened, not after the insert fails: a
        // measurement that already says "health only" is enough reason to skip, and skipping is
        // what keeps a full database from being filled by the last rows that still fit. The
        // append path never waits for anything - it reads one flag and carries on.
        if (_state.MetricWritesPaused)
        {
            return;
        }

        var stored = _storage.DeduplicatePayloads ? Deduplicate(sample) : sample;

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new SqlCommand(InsertHealthSql, connection) { CommandTimeout = 60 };

        command.Parameters.Add(new SqlParameter("@CheckedAtUtc", SqlDbType.DateTime2) { Value = stored.CheckedAtUtc });
        command.Parameters.Add(new SqlParameter("@Target", SqlDbType.NVarChar, 100) { Value = Truncate(stored.Target, 100) });
        command.Parameters.Add(new SqlParameter("@Status", SqlDbType.NVarChar, 32) { Value = Truncate(stored.Status, 32) });
        command.Parameters.Add(new SqlParameter("@HttpStatusCode", SqlDbType.Int) { Value = (object?)stored.HttpStatusCode ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@DurationMs", SqlDbType.Int) { Value = stored.DurationMs });
        command.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1) { Value = (object?)Truncate(stored.Payload, PayloadMaxLength) ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@Error", SqlDbType.NVarChar, ErrorMaxLength) { Value = (object?)Truncate(stored.Error, ErrorMaxLength) ?? DBNull.Value });

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException exception) when (SqlFaults.IsSpaceFault(exception))
        {
            ReportRefusedWrite("storing a health check", exception);
            throw new StorageCapacityException("The health check could not be stored.", _state.Capacity, exception);
        }
    }

    // -----------------------------------------------------------------------

    private async Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            throw new InvalidOperationException(
                "Monitoring:ConnectionString is not configured, so there is nowhere to store what the probes collect.");
        }

        var connection = new SqlConnection(_connectionString);

        try
        {
            await connection.OpenAsync(cancellationToken);

            // The schema is created on the connection that is already open rather than on a second
            // one: an unreachable database must not stop the host, and a probe should not pay for
            // two connections to write one row.
            await EnsureSchemaAsync(connection, cancellationToken);

            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Creates the raw tables once per instance. Every statement is guarded, so running it against
    /// a database that already has them changes nothing.
    /// </summary>
    private async Task EnsureSchemaAsync(SqlConnection connection, CancellationToken cancellationToken)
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

            await using var command = new SqlCommand(MonitoringSchema.RawTablesSql, connection)
            {
                CommandTimeout = SchemaCommandTimeoutSeconds
            };

            await command.ExecuteNonQueryAsync(cancellationToken);
            _schemaReady = true;

            _logger.LogInformation("Monitoring schema is ready in the configured database.");
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    /// <summary>
    /// Records a refused write and wakes everything that can react to it. The count is what turns
    /// "it failed again" into "it has been full for an hour".
    /// </summary>
    private void ReportRefusedWrite(string operation, SqlException exception)
    {
        var description = SqlFaults.Describe(exception);
        var faults = _state.ReportWriteFault($"{operation} was refused for lack of room: {description}", null);

        _coordinator.RequestCapacityCheck();
        _coordinator.RequestCompaction(CompactionTrigger.WriteFault);

        _logger.LogError(
            exception,
            "{Operation} was refused for lack of room ({Faults} refused writes since start). The capacity engine has been "
            + "woken and a compaction pass requested. {Description}",
            operation, faults, description);
    }

    /// <summary>
    /// Drops the body of a health row whose status and payload are identical to the one stored last
    /// time for the same target. Off by default: the shipped dashboard reads the body of every row
    /// through <c>OPENJSON</c>, and a row without a body would draw a gap in those panels.
    /// </summary>
    private HealthSample Deduplicate(HealthSample sample)
    {
        if (sample.Payload is null)
        {
            return sample;
        }

        var key = sample.Target ?? string.Empty;

        if (_lastPayloads.TryGetValue(key, out var previous)
            && string.Equals(previous.Status, sample.Status, StringComparison.Ordinal)
            && string.Equals(previous.Payload, sample.Payload, StringComparison.Ordinal))
        {
            return sample with { Payload = null };
        }

        _lastPayloads[key] = (sample.Status ?? string.Empty, sample.Payload);
        return sample;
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

    private const string InsertHealthSql = """
        INSERT INTO dbo.HealthChecks (CheckedAtUtc, Target, Status, HttpStatusCode, DurationMs, Payload, [Error])
        VALUES (@CheckedAtUtc, @Target, @Status, @HttpStatusCode, @DurationMs, @Payload, @Error);
        """;

    /// <summary>
    /// An over-long string would fail the whole batch, so it is cut to the column width instead of
    /// losing the row.
    /// </summary>
    private static string? Truncate(string? value, int maxLength) =>
        value is null || value.Length <= maxLength ? value : value[..maxLength];
}