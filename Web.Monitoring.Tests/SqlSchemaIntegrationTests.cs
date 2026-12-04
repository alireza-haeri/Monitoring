using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

namespace Web.Monitoring.Tests;

/// <summary>
/// Runs the monitor's SQL against a real SQL Server.
/// <para>
/// Everything else that checks the schema compares it against itself: a column list read from the
/// same text as the query that uses it, a reserved-word list applied to a string. That catches
/// spelling. It does not catch the two failures that actually reached a host - a batch that will
/// not parse, and a job that queries a table nobody created, which SQL Server reports as
/// "Invalid object name" and which reads like a broken deployment rather than a missing CREATE.
/// Only a server can tell the difference.
/// </para>
/// <para>
/// It needs a server, and the test suite does not get to require one - a developer cloning this
/// repository should be able to run <c>dotnet test</c> and have it pass. So the server address
/// comes from the <c>MONITORING_TEST_SQLSERVER</c> environment variable, and with no variable set
/// every test here does nothing at all. That is a real gap in local coverage and it is written
/// down rather than hidden: <c>quick</c> in CI sets the variable, so these run there.
/// </para>
/// <para>
/// The variable holds a connection string to a <i>server</i>, not a database. Each run creates a
/// database of its own and drops it afterwards, so nothing is shared between runs and a leftover
/// from a crashed run is harmless.
/// </para>
/// </summary>
public sealed class SqlSchemaIntegrationTests : IAsyncLifetime
{
    private const string ServerVariable = "MONITORING_TEST_SQLSERVER";

    private string _server = string.Empty;
    private string _database = string.Empty;

    /// <summary>False when no server is configured, which is the normal case on a laptop.</summary>
    private bool Configured => !string.IsNullOrWhiteSpace(_server);

    public async Task InitializeAsync()
    {
        _server = Environment.GetEnvironmentVariable(ServerVariable) ?? string.Empty;
        if (!Configured)
        {
            return;
        }

        // A name of our own, so two runs on one server cannot see each other's tables.
        _database = $"monitoring_schema_{Guid.NewGuid():N}";

        await using var connection = await OpenAsync("master");
        await using var command = new SqlCommand($"CREATE DATABASE [{_database}]", connection)
        {
            // A cold SQL Server container takes its time to accept the first DDL.
            CommandTimeout = 240
        };
        await command.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        if (!Configured)
        {
            return;
        }

        try
        {
            await using var connection = await OpenAsync("master");

            // Alone on the database first: a connection left open by the run being torn down
            // otherwise holds it and the drop fails, which fails the test for the wrong reason.
            await using var alone = new SqlCommand($"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE", connection)
            {
                CommandTimeout = 120
            };
            await alone.ExecuteNonQueryAsync();

            await using var drop = new SqlCommand($"DROP DATABASE [{_database}]", connection)
            {
                CommandTimeout = 240
            };
            await drop.ExecuteNonQueryAsync();
        }
        catch (SqlException)
        {
            // Teardown must not turn a passing run into a failing one. A database left behind is
            // untidy; a red suite over cleanup is a suite people start ignoring.
        }
    }

    /// <summary>
    /// The batch that creates everything. Run twice: the second run is the one that matters,
    /// because the schema is created lazily by whichever job notices it is missing, so on a real
    /// host this statement runs many times against a database that already has the tables.
    /// </summary>
    [Fact]
    public async Task TheSchemaBatchRunsAgainstASqlServerAndRunningItAgainChangesNothing()
    {
        if (!Configured)
        {
            return;
        }

        await ExecuteAsync(MonitoringSchema.MaintenanceTablesSql);
        await ExecuteAsync(MonitoringSchema.MaintenanceTablesSql);
    }

    /// <summary>
    /// The five tables the maintenance jobs need, present after one run. Counted rather than
    /// listed, so adding a table means deciding whether it belongs to the schema.
    /// </summary>
    [Fact]
    public async Task EveryTableTheJobsNeedIsThereAfterOneRun()
    {
        if (!Configured)
        {
            return;
        }

        await ExecuteAsync(MonitoringSchema.MaintenanceTablesSql);

        var rows = await QueryAsync(
            "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = 'dbo' ORDER BY TABLE_NAME");

        var actual = rows.Select(row => Convert.ToString(row["TABLE_NAME"], System.Globalization.CultureInfo.InvariantCulture))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[] { "HealthChecks", "HealthRollups", "MaintenanceRuns", "MetricRollups", "MetricSamples" },
            actual);
    }

    /// <summary>
    /// The two columns that have to be bracketed exist under the names the inserts use.
    /// <para>
    /// This is the assertion that would have caught the reserved word without anyone reading the
    /// DDL: an unquoted <c>Trigger</c> fails the whole batch, so the table is absent, so the column
    /// is absent. It also catches the quieter version of the same mistake - a column created but
    /// named something the insert does not send.
    /// </para>
    /// </summary>
    [Fact]
    public async Task TheColumnsTheInsertsSendExistUnderThoseNames()
    {
        if (!Configured)
        {
            return;
        }

        await ExecuteAsync(MonitoringSchema.MaintenanceTablesSql);

        var rows = await QueryAsync(
            "SELECT TABLE_NAME, COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS " +
            "WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'MaintenanceRuns' ORDER BY ORDINAL_POSITION");

        var columns = rows
            .Select(row => Convert.ToString(row["COLUMN_NAME"], System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();

        Assert.Contains("Trigger", columns);
        Assert.Contains("Message", columns);

        // And the ones the journal records a pass with.
        Assert.Contains("StartedAtUtc", columns);
        Assert.Contains("RawDeleted", columns);
        Assert.Contains("RollupsInserted", columns);
    }

    /// <summary>
    /// The capacity measurement, which is what a host reports as "the database could not be
    /// measured" whenever the schema batch above fails. Read-only catalog views, so it runs against
    /// a database that holds nothing at all - which is the state a first run is in.
    /// </summary>
    /// <remarks>
    /// The column <i>types</i> are asserted as well as the values. A query that returns the right
    /// number in the wrong type is the failure this test was written after: <c>SUM</c> over an
    /// <c>int</c> column is an <c>int</c>, the reader asked the driver for a <c>bigint</c>, and the
    /// measurement came back as an exception rather than a number.
    /// </remarks>
    [Fact]
    public async Task TheCapacityQueriesReturnWholeNumbersInTheWidthTheReaderAsksFor()
    {
        if (!Configured)
        {
            return;
        }

        var capacity = await QueryAsync(MonitoringSchema.CapacitySql);
        var single = Assert.Single(capacity);

        Assert.NotNull(single["database_name"]);

        foreach (var column in new[] { "data_file_mb", "data_max_mb", "log_file_mb", "used_mb" })
        {
            var value = single[column];
            Assert.NotNull(value);
            Assert.IsType<long>(value);
        }

        // A count of files, so the reader accepts either width. Pinning it would be asserting SQL
        // Server's type inference rather than anything this test is for.
        Assert.True(
            single["unlimited_files"] is int or long or short or byte,
            $"unlimited_files came back as {single["unlimited_files"]?.GetType().Name ?? "null"}");

        var files = await QueryAsync(MonitoringSchema.DataFileNamesSql);
        Assert.NotEmpty(files);
    }

    /// <summary>
    /// The whole path a host takes: <see cref="MaintenanceRepository.ReadCapacityAsync"/> against a
    /// database that exists and holds nothing.
    /// </summary>
    /// <remarks>
    /// This is the test that should have existed from the start, and the reason the others were not
    /// enough. Running the SQL text proves the text is valid; it says nothing about whether the code
    /// that consumes the result can read it. The defect that reached a host lived exactly in that
    /// gap - valid SQL, valid numbers, and a cast that threw on the way out.
    /// </remarks>
    [Fact]
    public async Task TheRepositoryMeasuresADatabaseItHasNeverSeen()
    {
        if (!Configured)
        {
            return;
        }

        var project = new ProjectConfig
        {
            Name = "schema-integration",
            ConnectionString = new SqlConnectionStringBuilder(_server) { InitialCatalog = _database }.ConnectionString
        };

        var repository = new MaintenanceRepository(
            project,
            new StorageState(project.Capacity),
            NullLogger<MaintenanceRepository>.Instance);

        var snapshot = await repository.ReadCapacityAsync(CancellationToken.None);

        Assert.Equal(_database, snapshot.DatabaseName);

        // What the measurement has to be true of, rather than what one particular database happens
        // to hold. The ceiling is deliberately not asserted: a file with no growth limit has none,
        // and CapacityLadder says so in a note instead of inventing a number - which is correct
        // behaviour, and asserting MaxMb > 0 would have been a test of the container's default
        // growth limit rather than of this code.
        Assert.True(snapshot.UsedMb >= 0, $"used {snapshot.UsedMb} MB is not a measurement");
        Assert.True(snapshot.DataFileMb > 0, $"the data files measure {snapshot.DataFileMb} MB");

        // The assertion that catches a measurement which overflowed. Pages times eight overflows an
        // int at about two terabytes, and a negative used figure reads as empty space - a fill
        // percentage below zero, which no database can have.
        Assert.InRange(snapshot.UsedPercentOfMax, 0d, 100d);

        // A database this size is nowhere near a threshold, so the ladder must not have invented an
        // emergency.
        Assert.Equal(CapacityLevel.Normal, snapshot.Level);
    }

    /// <summary>
    /// A pass the host switched off part-way through still writes its row to the journal.
    /// </summary>
    /// <remarks>
    /// This is the assertion behind a question an operator actually asked: "I pressed Compact now
    /// and then stopped the host - did it run?" The database said 1,167 summary rows and an empty
    /// journal, so the answer was unreadable from the monitor itself.
    /// <para>
    /// The cause was the cancellation token. The pass was interrupted, so it composed the sentence
    /// "shutdown interrupted the pass", and then wrote it to the journal with the token that had
    /// already been cancelled - which threw on the way in, so the row never existed and the console
    /// went on saying "no pass yet" forever. The journal is the evidence; a cancelled token must not
    /// be allowed to destroy the evidence.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task APassTheHostStoppedStillLeavesItsRowInTheJournal()
    {
        if (!Configured)
        {
            return;
        }

        await ExecuteAsync(MonitoringSchema.MaintenanceTablesSql);

        var project = new ProjectConfig
        {
            Name = "schema-integration",
            ConnectionString = new SqlConnectionStringBuilder(_server) { InitialCatalog = _database }.ConnectionString
        };

        var repository = new MaintenanceRepository(
            project,
            new StorageState(project.Capacity),
            NullLogger<MaintenanceRepository>.Instance);

        using var shutdown = new CancellationTokenSource();
        shutdown.Cancel();

        var run = await repository.EmergencyPurgeAsync(90d, shutdown.Token);

        Assert.Equal(CompactionTrigger.Status.Partial, run.Status);

        var rows = await QueryAsync("SELECT COUNT(*) AS runs FROM dbo.MaintenanceRuns");
        var written = Convert.ToInt64(rows[0]["runs"], System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(1L, written);

        // And the row says what happened, which is the whole point of keeping it.
        var recorded = await QueryAsync("SELECT [Kind], [Status], [Message] FROM dbo.MaintenanceRuns");
        var row = Assert.Single(recorded);

        Assert.Equal("emergency-purge", Convert.ToString(row["Kind"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(CompactionTrigger.Status.Partial, Convert.ToString(row["Status"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains(
            "interrupted",
            Convert.ToString(row["Message"], System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Every statement the maintenance engine sends, executed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Written after a real failure. Five of these - the batched deletes and the journal prune -
    /// had been in the code since the storage engine was written and had never once run against a
    /// SQL Server, because in a maintenance pass the jobs come before the purges and every earlier
    /// host died before reaching a purge. The first host to get that far rejected them all with
    /// error 156, and the pass failed at startup, every time.
    /// </para>
    /// <para>
    /// Nothing short of a server could have caught it. The statements are valid text, they are in
    /// the same file as the statements that work, and a grammar check cannot tell an idiom one
    /// edition accepts from one it does not. So this runs them, against a database with nothing in
    /// it, and asserts that none of them throws.
    /// </para>
    /// <para>
    /// The summarising statements are not here on purpose: they need rows to summarise and they are
    /// the ones a host has already proven by producing summary rows. These are the ones that had no
    /// proof at all.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task EveryMaintenanceStatementRunsAgainstASqlServer()
    {
        if (!Configured)
        {
            return;
        }

        await ExecuteAsync(MonitoringSchema.MaintenanceTablesSql);

        var cutoff = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var window = cutoff.AddDays(-30);
        const string matchesEverything = "1 = 1";

        // Reads. Each one has to answer, not merely parse.
        await QueryAsync(MaintenanceSql.OldestHealthSql, ("@Cutoff", cutoff));
        await QueryAsync(MaintenanceSql.OldestMetricSql(matchesEverything), ("@Cutoff", cutoff));
        await QueryAsync(MaintenanceSql.CountHealthRowsSql, ("@From", window), ("@To", cutoff));
        await QueryAsync(MaintenanceSql.CountMetricRowsSql(matchesEverything), ("@From", window), ("@To", cutoff));

        // The batched deletes - the five that had never run. Against an empty database they delete
        // nothing, which is the point: what is being asserted is that they are accepted.
        await ExecuteAsync(MaintenanceSql.DeleteHealthRawSql, ("@From", window), ("@To", cutoff), ("@Cutoff", cutoff));
        await ExecuteAsync(MaintenanceSql.DeleteMetricRawSql(matchesEverything), ("@From", window), ("@To", cutoff), ("@Cutoff", cutoff));

        await ExecuteAsync(
            MaintenanceSql.PurgeHealthRollupsSql,
            ("@BatchRows", 500), ("@BucketMinutes", 60), ("@ExpiresBefore", cutoff));
        await ExecuteAsync(
            MaintenanceSql.PurgeMetricRollupsSql(matchesEverything),
            ("@BatchRows", 500), ("@BucketMinutes", 60), ("@ExpiresBefore", cutoff));

        await ExecuteAsync(MaintenanceSql.EmergencyMetricSql, ("@BatchRows", 500), ("@Cutoff", cutoff));
        await ExecuteAsync(MaintenanceSql.EmergencyHealthSql, ("@BatchRows", 500), ("@Cutoff", cutoff));
        await ExecuteAsync(MaintenanceSql.PruneRunLogSql, ("@BatchRows", 500), ("@Cutoff", cutoff));

        // The journal INSERT is not here. It takes ten typed parameters, and hand-building them
        // would test the test rather than the statement: APassTheHostStoppedStillLeavesItsRowInTheJournal
        // runs the real TryRecordRunAsync, which builds those parameters from a pass that actually
        // happened. That is the proof this line could not have been.
    }

    /// <summary>
    /// A whole pass, start to finish, against a database that holds nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the test whose absence let five statements ship unexecuted. Every other test here
    /// runs one statement; a pass is the sequence a host actually runs, and the order matters - the
    /// purges come last, which is why every earlier host died before reaching them and the fault
    /// survived every test that existed.
    /// </para>
    /// <para>
    /// And it asserts what the result <i>says</i>, because the message is the only evidence a pass
    /// leaves. It used to open with the planner's warnings - three sentences about how retention
    /// rules share a chain, identical on every pass of every day - which pushed the one thing an
    /// operator came to read to the back of the line, and on a failure crowded the real error out
    /// of a 900-character column.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task AWholePassRunsAndSaysWhatItDid()
    {
        if (!Configured)
        {
            return;
        }

        await ExecuteAsync(MonitoringSchema.MaintenanceTablesSql);

        var project = new ProjectConfig
        {
            Name = "schema-integration",
            ConnectionString = new SqlConnectionStringBuilder(_server) { InitialCatalog = _database }.ConnectionString
        };

        var storage = new StorageState(project.Capacity);
        var planner = new CompactionPlanner(new RetentionPolicyEngine(() => project.Retention), project.Storage);

        var repository = new MaintenanceRepository(project, storage, NullLogger<MaintenanceRepository>.Instance);
        var plan = planner.Build(DateTime.UtcNow, CapacityLevel.Normal);

        var run = await repository.RunPassAsync(plan, CompactionTrigger.Manual, CancellationToken.None);

        Assert.Equal(CompactionTrigger.Status.Completed, run.Status);

        // The result describes the pass. The planner's warnings are written to the log where they
        // are produced and are the same every time, so they do not belong in what a pass reports
        // it did - and on a failure they would have crowded the error out of the column.
        foreach (var warning in plan.Warnings)
        {
            Assert.DoesNotContain(warning, run.Message ?? string.Empty);
        }

        // And the pass is in the journal, which is the point of running one.
        var journal = await QueryAsync("SELECT COUNT(*) AS runs FROM dbo.MaintenanceRuns");
        Assert.Equal(
            1L,
            Convert.ToInt64(journal[0]["runs"], System.Globalization.CultureInfo.InvariantCulture));
    }

    // -----------------------------------------------------------------------
    // Plumbing.
    // -----------------------------------------------------------------------

    private async Task<SqlConnection> OpenAsync(string database)
    {
        var builder = new SqlConnectionStringBuilder(_server)
        {
            InitialCatalog = database,

            // The certificates a development container ships with are not the ones a client trusts,
            // and encryption is on by default in the driver the product uses.
            TrustServerCertificate = true
        };

        var connection = new SqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync();
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await OpenAsync(_database);
        await using var command = new SqlCommand(sql, connection)
        {
            CommandTimeout = 240
        };

        AddParameters(command, parameters);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<Dictionary<string, object?>>> QueryAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await OpenAsync(_database);
        await using var command = new SqlCommand(sql, connection)
        {
            CommandTimeout = 240
        };

        AddParameters(command, parameters);

        var rows = new List<Dictionary<string, object?>>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var index = 0; index < reader.FieldCount; index++)
            {
                row[reader.GetName(index)] = reader.IsDBNull(index) ? null : reader.GetValue(index);
            }

            rows.Add(row);
        }

        return rows;
    }

    /// <summary>
    /// Adds the parameters a statement declares. Named and typed here rather than inferred, because
    /// a statement that is handed a parameter it does not declare fails on the server with a message
    /// about the parameter, not about the test.
    /// </summary>
    private static void AddParameters(SqlCommand command, (string Name, object Value)[] parameters)
    {
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
    }
}