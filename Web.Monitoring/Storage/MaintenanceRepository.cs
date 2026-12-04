using Web.Monitoring.Diagnostics;

namespace Web.Monitoring.Storage;

/// <summary>
/// Everything that reads or rewrites what is already in a monitoring database: the capacity
/// measurement, the summarise-and-delete passes, the expired-summary purges, the emergency purge
/// and the journal they all write to.
/// <para>
/// It is deliberately separate from <see cref="MonitoringRepository"/>, which only appends. The
/// two have opposite shapes - one is a hot path that must never block, the other is a background
/// job that may take minutes - and keeping them apart is what lets the append path stay simple
/// enough to trust while the maintenance path stays complicated enough to be safe.
/// </para>
/// <para>
/// Every statement runs against one connection opened for that operation. Connections are pooled,
/// so this costs nothing and means a long maintenance pass never holds a connection the probes
/// need, and a probe never waits behind one.
/// </para>
/// </summary>
public sealed class MaintenanceRepository
{
    private const int MaxMessageLength = 900;

    /// <summary>
    /// How long the journal write is given once the host has begun shutting down. Long enough for
    /// one <c>INSERT</c> on a database that is merely slow, short enough that a write which cannot
    /// complete does not turn a shutdown into a hang.
    /// </summary>
    private static readonly TimeSpan JournalWriteBudget = TimeSpan.FromSeconds(20);

    private readonly string _connectionString;
    private readonly StorageOptions _storage;
    private readonly CapacityOptions _capacity;
    private readonly StorageState _state;
    private readonly ILogger<MaintenanceRepository> _logger;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);

    private bool _schemaReady;

    public MaintenanceRepository(
        ProjectConfig project,
        StorageState state,
        ILogger<MaintenanceRepository> logger)
    {
        ArgumentNullException.ThrowIfNull(project);

        _connectionString = project.ConnectionString;
        _storage = project.Storage;
        _capacity = project.Capacity;
        _state = state;
        _logger = logger;
    }

    /// <summary>
    /// Creates the tables the maintenance jobs need. Guarded, so running it against a database
    /// that already has them changes nothing, and called lazily by the first job rather than at
    /// startup so an unreachable database cannot stop the host.
    /// </summary>
    public async Task EnsureSchemaAsync(CancellationToken cancellationToken)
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

            await using var connection = await OpenAsync(cancellationToken);
            await using var command = new SqlCommand(MonitoringSchema.MaintenanceTablesSql, connection)
            {
                CommandTimeout = _storage.CommandTimeout
            };

            await command.ExecuteNonQueryAsync(cancellationToken);
            _schemaReady = true;

            _logger.LogInformation("Storage engine schema is ready: rollup tables and the maintenance journal exist.");
        }
        catch (Exception exception)
        {
            // Said here, at the script that failed, rather than left to whoever catches it. The
            // caller of this is a capacity measurement, and "the database could not be measured"
            // sends an operator to look at the network when the fault is a script that will not
            // run - which is what happened, and it cost a debugging round to find.
            _logger.LogError(
                exception,
                "The storage engine's tables could not be created. Until this succeeds nothing is written, summarised or purged.");

            throw;
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    /// <summary>
    /// Measures the database: how much it holds, how much it may hold, and which rung of the
    /// ladder that puts it on. Read-only catalog views, so it works with the least privileged
    /// login a shared host will hand out.
    /// </summary>
    public async Task<CapacitySnapshot> ReadCapacityAsync(CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(MonitoringSchema.CapacitySql, connection)
        {
            CommandTimeout = _storage.CommandTimeout
        };

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("The capacity query returned no row, which means sys.database_files is empty.");
        }

        var measurements = new CapacityMeasurements(
            UsedMb: ReadInt64(reader, "used_mb"),
            DataFileMb: ReadInt64(reader, "data_file_mb"),
            MaxFileMb: ReadInt64(reader, "data_max_mb"),
            MaxIsUnlimited: ReadInt32(reader, "unlimited_files") > 0,
            LogFileMb: ReadInt64(reader, "log_file_mb"));

        var databaseName = reader.IsDBNull(0) ? "(unknown)" : reader.GetString(0);

        var snapshot = CapacityLadder.Evaluate(
            databaseName,
            measurements,
            _capacity,
            DateTime.UtcNow);

        _logger.LogDebug(
            "Capacity of {Database}: {Used} MB used of a {Max} MB ceiling ({Percent:0.#}%), budget {Budget} MB, log {Log} MB.",
            snapshot.DatabaseName, snapshot.UsedMb, snapshot.MaxMb, snapshot.UsedPercentOfMax, snapshot.BudgetMb, measurements.LogFileMb);

        return snapshot;
    }

    /// <summary>
    /// Runs one maintenance pass: every job in the plan, then every expired-summary purge.
    /// <para>
    /// A pass that runs out of its span budget reports <see cref="CompactionTrigger.Status.Partial"/>
    /// rather than failing - the spans it committed stay committed, and the next trigger picks the
    /// same work up where it stopped. That is the property that makes a first run against a
    /// three-week backlog safe: it does not have to finish in one go.
    /// </para>
    /// </summary>
    public async Task<CompactionRunSnapshot> RunPassAsync(
        MaintenancePlan plan,
        string trigger,
        CancellationToken cancellationToken)
    {
        var startedAtUtc = DateTime.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        var rawDeleted = 0L;
        var rollupsInserted = 0L;
        var spansProcessed = 0;
        var status = CompactionTrigger.Status.Completed;

        // Not seeded with plan.Warnings. Those describe the plan rather than what this pass did,
        // they are already written to the log as warnings where they are produced, and they are
        // the same three sentences on every pass of every day. Putting them here meant the one
        // line an operator reads - "what did the pass do?" - opened with 330 characters of
        // configuration trivia, and on a failure they crowded the actual error out of a column
        // that holds 900.
        var messages = new List<string>();

        try
        {
            // The pass reads and writes the rollup tables, so it creates them first rather than
            // assuming another job has. It used to: the capacity engine runs the same script on
            // every measurement, so on a healthy host the tables were always there by the time the
            // first compaction ran. On a host where that measurement had not succeeded yet - a
            // database that was briefly unreachable, a table this script could not create - the
            // pass reached an INSERT into a table that did not exist and reported it as a missing
            // object, which reads like a broken deployment rather than like a first run.
            await EnsureSchemaAsync(cancellationToken);

            foreach (var job in plan.Jobs)
            {
                var outcome = await RunJobAsync(job, cancellationToken);
                rawDeleted += outcome.RawDeleted;
                rollupsInserted += outcome.RollupsInserted;
                spansProcessed += outcome.Spans;

                if (outcome.Message is not null)
                {
                    messages.Add(outcome.Message);
                }

                if (!outcome.Finished)
                {
                    status = CompactionTrigger.Status.Partial;
                    break;
                }
            }

            foreach (var purge in plan.Purges)
            {
                rawDeleted += await PurgeExpiredSummariesAsync(purge, cancellationToken);
            }
        }
        catch (SqlException exception) when (SqlFaults.IsSpaceFault(exception))
        {
            // The database refused the maintenance write itself. Stopping here and letting the
            // emergency purge take over is the whole point: a compaction that cannot allocate a
            // page must not keep retrying into a wall.
            var description = SqlFaults.Describe(exception);
            status = CompactionTrigger.Status.Failed;
            messages.Add("The database refused the maintenance write for lack of room, so the pass stopped and the emergency purge takes over. " + description);

            _logger.LogError(
                exception,
                "Maintenance pass ({Trigger}) stopped: the database is out of room. {Description}",
                trigger, description);
            _state.ReportError("compaction", description);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            status = CompactionTrigger.Status.Partial;
            messages.Add("Shutdown interrupted the pass. The spans that were committed stay committed; the rest resume on the next trigger.");
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            status = CompactionTrigger.Status.Failed;
            messages.Add(exception.Message);

            FaultLog.Report(_logger, PassKey(trigger), exception, "Maintenance pass ({Trigger}) failed.", trigger);
            _state.ReportError("compaction", exception.Message);
        }

        var snapshot = new CompactionRunSnapshot(
            Trigger: trigger,
            Status: status,
            StartedAtUtc: startedAtUtc,
            FinishedAtUtc: DateTime.UtcNow,
            RawDeleted: rawDeleted,
            RollupsInserted: rollupsInserted,
            Spans: spansProcessed,
            ElapsedMilliseconds: (long)stopwatch.Elapsed.TotalMilliseconds,
            Message: JoinMessages(messages));

        await TryRecordRunAsync(snapshot, "compaction", cancellationToken);
        return snapshot;
    }

    /// <summary>
    /// Deletes the oldest raw rows in batches until the database is back under
    /// <paramref name="stopWhenBelowPercentOfMax"/>, or until the batch budget runs out.
    /// <para>
    /// This is the last resort, and it ignores the retention policy on purpose: it deletes rows
    /// the policy says to keep, because a database that refuses every write has already lost the
    /// data the policy was protecting. It is also the code path the previous build was missing -
    /// its emergency cleanup keyed on one error number that production never threw.
    /// </para>
    /// </summary>
    public async Task<CompactionRunSnapshot> EmergencyPurgeAsync(
        double stopWhenBelowPercentOfMax,
        CancellationToken cancellationToken)
    {
        var startedAtUtc = DateTime.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        var deleted = 0L;
        var batches = 0;
        var status = CompactionTrigger.Status.Completed;
        var messages = new List<string>();
        var batchRows = _storage.EffectiveEmergencyBatchRows;
        var maxBatches = _capacity.EmergencyBatchBudget;

        try
        {
            await EnsureSchemaAsync(cancellationToken);

            while (batches < maxBatches)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var batchDeleted = 0L;

                await using (var connection = await OpenAsync(cancellationToken))
                {
                    // One cutoff for the whole batch. The two deletes are a single decision about
                    // what "old enough" means, so they must not be taken milliseconds apart.
                    var cutoffUtc = DateTime.UtcNow;

                    batchDeleted += await ExecuteAsync(
                        connection,
                        null,
                        MaintenanceSql.EmergencyMetricSql,
                        new[] { Int32Parameter("@BatchRows", batchRows), Date2Parameter("@Cutoff", cutoffUtc) },
                        cancellationToken);

                    batchDeleted += await ExecuteAsync(
                        connection,
                        null,
                        MaintenanceSql.EmergencyHealthSql,
                        new[] { Int32Parameter("@BatchRows", batchRows), Date2Parameter("@Cutoff", cutoffUtc) },
                        cancellationToken);
                }

                deleted += batchDeleted;
                batches++;

                if (batchDeleted == 0)
                {
                    messages.Add("There was nothing old enough left to delete, so the purge stopped.");
                    break;
                }

                var measured = await ReadCapacityAsync(cancellationToken);
                if (measured.UsedPercentOfMax < stopWhenBelowPercentOfMax)
                {
                    messages.Add(
                        $"Purged {deleted} raw rows in {batches} batches; the database is back to {measured.UsedPercentOfMax:0.#}% of its ceiling.");
                    break;
                }

                if (batches < maxBatches)
                {
                    await Task.Delay(_storage.EmergencyPause, cancellationToken);
                }
            }

            if (status != CompactionTrigger.Status.Failed && batches >= maxBatches)
            {
                status = CompactionTrigger.Status.Partial;
                messages.Add(
                    $"The batch budget ({maxBatches}) ran out; the next cycle continues where this one stopped.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            status = CompactionTrigger.Status.Partial;
            messages.Add("Shutdown interrupted the purge.");
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            status = CompactionTrigger.Status.Failed;
            messages.Add(exception.Message);

            _logger.LogError(exception, "The emergency purge failed.");
            _state.ReportError("emergency-purge", exception.Message);
        }

        var snapshot = new CompactionRunSnapshot(
            Trigger: CompactionTrigger.Capacity,
            Status: status,
            StartedAtUtc: startedAtUtc,
            FinishedAtUtc: DateTime.UtcNow,
            RawDeleted: deleted,
            RollupsInserted: 0,
            Spans: batches,
            ElapsedMilliseconds: (long)stopwatch.Elapsed.TotalMilliseconds,
            Message: JoinMessages(messages));

        await TryRecordRunAsync(snapshot, "emergency-purge", cancellationToken);
        return snapshot;
    }

    /// <summary>
    /// Gives the space back to the operating system, when the configuration asks for it.
    /// <para>
    /// Off by default, and never fatal: deleting rows does not shrink a file, but shrinking on
    /// shared hosting is frequently refused, and a refusal here must not take a working monitor
    /// down with it. The retention budget is what keeps the database inside its limit; the shrink
    /// is a courtesy.
    /// </para>
    /// </summary>
    public async Task ShrinkDataFilesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);

        var fileNames = new List<string>();

        await using (var command = new SqlCommand(MonitoringSchema.DataFileNamesSql, connection)
                     {
                         CommandTimeout = _storage.CommandTimeout
                     })
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                fileNames.Add(reader.GetString(0));
            }
        }

        foreach (var fileName in fileNames)
        {
            try
            {
                await ExecuteAsync(
                    connection,
                    null,
                    MaintenanceSql.ShrinkFile(fileName),
                    Array.Empty<SqlParameter>(),
                    cancellationToken);

                _logger.LogInformation("Data file {File} was shrunk.", fileName);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    exception,
                    "DBCC SHRINKFILE on {File} was refused or failed. The database keeps the space it has; "
                    + "the retention budget, not the shrink, is what keeps it inside its limit.",
                    fileName);
            }
        }
    }

    // -----------------------------------------------------------------------
    // One job.
    // -----------------------------------------------------------------------

    private async Task<JobOutcome> RunJobAsync(CompactionJob job, CancellationToken cancellationToken)
    {
        var oldest = job.IsHealth
            ? await ReadOldestAsync(MaintenanceSql.OldestHealthSql, job.CutoffUtc, null, Array.Empty<SqlParameter>(), cancellationToken)
            : await ReadOldestAsync(
                MaintenanceSql.OldestMetricSql(job.NameFilterSql),
                job.CutoffUtc,
                job.NameFilterSql,
                FilterParameters(job),
                cancellationToken);

        if (oldest is null)
        {
            return JobOutcome.None;
        }

        var totalSpans = BucketMath.CountSpans(oldest.Value, job.CutoffUtc, job.SpanMinutes);
        var spans = BucketMath.Spans(oldest.Value, job.CutoffUtc, job.SpanMinutes, _storage.EffectiveMaxSpansPerPass);

        if (spans.Count == 0)
        {
            return JobOutcome.None;
        }

        var rawDeleted = 0L;
        var rollupsInserted = 0L;
        var message = (string?)null;
        var rowsBudget = _storage.EffectiveMaxRowsPerTransaction;

        foreach (var span in spans)
        {
            var rows = await CountRowsAsync(job, span, cancellationToken);

            rollupsInserted += await SummariseSpanAsync(job, span, cancellationToken);
            rawDeleted += await DeleteRawAsync(job, span, cancellationToken);

            if (rows > rowsBudget && message is null)
            {
                message =
                    $"{job.Name}: one span held {rows} raw rows, more than the {rowsBudget} rows a transaction is sized for. "
                    + "It completed, but Storage:SpanMinutes or Storage:MaxRowsPerTransaction is worth a look.";

                _logger.LogWarning("{Message}", message);
            }
        }

        var finished = spans.Count >= totalSpans;

        if (!finished)
        {
            message =
                $"{job.Name}: {spans.Count} of {totalSpans} spans processed; the rest resume on the next trigger. "
                + "Raise Storage:MaxSpansPerPass to finish a deep backlog in one pass.";
        }

        return new JobOutcome(rawDeleted, rollupsInserted, spans.Count, finished, message);
    }

    /// <summary>
    /// Summarises one span through the whole layer chain, in a single transaction.
    /// <para>
    /// One transaction for the whole chain is what makes the span the unit of safety: either every
    /// layer has the span's summaries or none of them do, and the raw rows are only deleted after
    /// this has committed. A crash in between leaves the raw rows untouched, so the next pass
    /// rebuilds the same summaries from the same rows and nothing is lost.
    /// </para>
    /// </summary>
    private async Task<long> SummariseSpanAsync(CompactionJob job, TimeRange span, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);

        var inserted = 0L;
        var chain = job.BucketMinutesChain;

        for (var index = 0; index < chain.Count; index++)
        {
            var bucket = chain[index];

            var deleteSql = job.IsHealth
                ? MaintenanceSql.DeleteHealthRollupWindow(bucket)
                : MaintenanceSql.DeleteMetricRollupWindow(bucket, job.NameFilterSql);

            var insertSql = index == 0
                ? job.IsHealth
                    ? MaintenanceSql.InsertHealthFromRaw(bucket)
                    : MaintenanceSql.InsertMetricsFromRaw(bucket, job.NameFilterSql)
                : job.IsHealth
                    ? MaintenanceSql.InsertHealthFromRollups(chain[index - 1], bucket)
                    : MaintenanceSql.InsertMetricsFromRollups(chain[index - 1], bucket, job.NameFilterSql);

            inserted += await ExecuteAsync(connection, transaction, deleteSql, WindowParameters(job, span), cancellationToken);
            inserted += await ExecuteAsync(connection, transaction, insertSql, WindowParameters(job, span), cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return inserted;
    }

    /// <summary>
    /// Deletes the raw rows of one span that this job owns and has outlived. One statement, so the
    /// span is either entirely deleted or not at all - a half-deleted span would be summarised
    /// again from the rows that survived, and the summary would lose what was already gone.
    /// </summary>
    private async Task<long> DeleteRawAsync(CompactionJob job, TimeRange span, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);

        var sql = job.IsHealth
            ? MaintenanceSql.DeleteHealthRawSql
            : MaintenanceSql.DeleteMetricRawSql(job.NameFilterSql);

        var parameters = new List<SqlParameter>
        {
            Date2Parameter("@From", span.From),
            Date2Parameter("@To", span.To),
            Date2Parameter("@Cutoff", job.CutoffUtc)
        };

        if (!job.IsHealth)
        {
            AddFilterParameters(parameters, job.NameFilterParameters);
        }

        return await ExecuteAsync(connection, null, sql, parameters, cancellationToken);
    }

    private async Task<long> PurgeExpiredSummariesAsync(RollupPurge purge, CancellationToken cancellationToken)
    {
        var batchRows = _storage.EffectiveEmergencyBatchRows;
        var total = 0L;

        await using var connection = await OpenAsync(cancellationToken);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var sql = purge.IsHealth
                ? MaintenanceSql.PurgeHealthRollupsSql
                : MaintenanceSql.PurgeMetricRollupsSql(purge.NameFilterSql);

            var parameters = new List<SqlParameter>
            {
                Int32Parameter("@BatchRows", batchRows),
                Int32Parameter("@BucketMinutes", purge.BucketMinutes),
                Date2Parameter("@ExpiresBefore", purge.ExpiresBeforeUtc)
            };

            if (!purge.IsHealth)
            {
                AddFilterParameters(parameters, purge.NameFilterParameters);
            }

            var deleted = await ExecuteAsync(connection, null, sql, parameters, cancellationToken);
            total += deleted;

            if (deleted < batchRows)
            {
                return total;
            }

            await Task.Delay(_storage.EmergencyPause, cancellationToken);
        }
    }

    // -----------------------------------------------------------------------
    // Small reads and writes.
    // -----------------------------------------------------------------------

    private async Task<DateTime?> ReadOldestAsync(
        string sql,
        DateTime cutoffUtc,
        string? nameFilterSql,
        IReadOnlyList<SqlParameter> filterParameters,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = _storage.CommandTimeout };

        command.Parameters.Add(Date2Parameter("@Cutoff", cutoffUtc));

        // The caller bound the job's name filter already, so the operands arrive as parameters
        // rather than as the pattern strings AddFilterParameters starts from.
        foreach (var parameter in filterParameters)
        {
            command.Parameters.Add(parameter);
        }

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is DateTime value ? value : null;
    }

    private async Task<long> CountRowsAsync(CompactionJob job, TimeRange span, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);

        var sql = job.IsHealth ? MaintenanceSql.CountHealthRowsSql : MaintenanceSql.CountMetricRowsSql(job.NameFilterSql);

        var parameters = new List<SqlParameter>
        {
            Date2Parameter("@From", span.From),
            Date2Parameter("@To", span.To)
        };

        if (!job.IsHealth)
        {
            AddFilterParameters(parameters, job.NameFilterParameters);
        }

        return await ExecuteAsync(connection, null, sql, parameters, cancellationToken, scalar: true);
    }

    /// <summary>
    /// Writes one row to the maintenance journal.
    /// </summary>
    /// <param name="cancellationToken">The caller's token, honoured only for deciding whether a failure is worth reporting.</param>
    /// <remarks>
    /// <para>
    /// The write does not inherit the caller's cancellation. A pass that was stopped mid-flight has
    /// still earned its row - the journal exists to answer "what happened while nobody was
    /// watching", and a host switched off part-way through a pass is the most interesting thing
    /// that can happen to it. Inheriting the token made the write throw on the way in, so the
    /// sentence the pass had just composed - "shutdown interrupted the pass" - was discarded, the
    /// journal stayed empty, and the console went on reading "no pass yet" for a database that had
    /// in fact been summarised.
    /// </para>
    /// <para>
    /// The replacement token has a deadline of its own, so a write that cannot complete cannot hold
    /// the shutdown open either.
    /// </para>
    /// </remarks>
    private async Task TryRecordRunAsync(CompactionRunSnapshot run, string kind, CancellationToken cancellationToken)
    {
        using var lease = new CancellationTokenSource();
        var token = cancellationToken;

        if (cancellationToken.IsCancellationRequested)
        {
            lease.CancelAfter(JournalWriteBudget);
            token = lease.Token;
        }

        try
        {
            await using var connection = await OpenAsync(token);

            await using (var command = new SqlCommand(MaintenanceSql.InsertRunSql, connection)
                         {
                             CommandTimeout = _storage.CommandTimeout
                         })
            {
                command.Parameters.Add(Date2Parameter("@StartedAtUtc", run.StartedAtUtc.UtcDateTime));
                command.Parameters.Add(Date2Parameter("@FinishedAtUtc", run.FinishedAtUtc?.UtcDateTime ?? run.StartedAtUtc.UtcDateTime));
                command.Parameters.Add(StringParameter("@Trigger", run.Trigger));
                command.Parameters.Add(StringParameter("@Kind", kind));
                command.Parameters.Add(StringParameter("@Status", run.Status));
                command.Parameters.Add(Int64Parameter("@RawDeleted", run.RawDeleted));
                command.Parameters.Add(Int64Parameter("@RollupsInserted", run.RollupsInserted));
                command.Parameters.Add(Int32Parameter("@Spans", run.Spans));
                command.Parameters.Add(Int64Parameter("@DurationMs", run.ElapsedMilliseconds));
                command.Parameters.Add(StringParameter("@Message", run.Message ?? string.Empty));

                await command.ExecuteNonQueryAsync(token);
            }

            await PruneRunLogAsync(connection, token);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The journal is evidence, not a dependency: failing to write it must not turn a
            // successful pass into a failed one.
            //
            // Keyed on the caller's token rather than the lease's, deliberately. When the host is
            // going away, a journal write that failed is not news worth a line in the log - the
            // write was attempted, and complaining about it on the way out would read as a fault
            // in the monitor rather than in the shutdown.
            FaultLog.Report(
                _logger,
                "maintenance-run-log",
                exception,
                "The maintenance run could not be recorded in dbo.MaintenanceRuns.");
        }
    }

    /// <summary>
    /// The key a repeating pass failure is filed under, per trigger: a scheduled pass failing every
    /// hour and an on-demand one failing on click are different faults and get different reports.
    /// </summary>
    private static string PassKey(string trigger) => "maintenance-pass:" + trigger;

    private async Task PruneRunLogAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var cutoffUtc = DateTime.UtcNow.AddDays(-_storage.EffectiveRunLogRetentionDays);
        var batchRows = _storage.EffectiveEmergencyBatchRows;

        while (true)
        {
            var deleted = await ExecuteAsync(
                connection,
                null,
                MaintenanceSql.PruneRunLogSql,
                new[] { Int32Parameter("@BatchRows", batchRows), Date2Parameter("@Cutoff", cutoffUtc) },
                cancellationToken);

            if (deleted < batchRows)
            {
                return;
            }
        }
    }

    // -----------------------------------------------------------------------
    // Plumbing.
    // -----------------------------------------------------------------------

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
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
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task<long> ExecuteAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        string sql,
        IReadOnlyList<SqlParameter> parameters,
        CancellationToken cancellationToken,
        bool scalar = false)
    {
        await using var command = new SqlCommand(sql, connection, transaction)
        {
            CommandTimeout = _storage.CommandTimeout
        };

        foreach (var parameter in parameters)
        {
            command.Parameters.Add(parameter);
        }

        if (scalar)
        {
            var result = await command.ExecuteScalarAsync(cancellationToken);
            return result is null or DBNull ? 0 : Convert.ToInt64(result, CultureInfo.InvariantCulture);
        }

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static SqlParameter[] WindowParameters(CompactionJob job, TimeRange span)
    {
        var parameters = new List<SqlParameter>
        {
            Date2Parameter("@From", span.From),
            Date2Parameter("@To", span.To),
            Date2Parameter(MaintenanceSql.EpochParameter, BucketMath.EpochUtc)
        };

        if (!job.IsHealth)
        {
            AddFilterParameters(parameters, job.NameFilterParameters);
        }

        return parameters.ToArray();
    }

    private static SqlParameter[] FilterParameters(CompactionJob job)
    {
        var parameters = new List<SqlParameter>();
        AddFilterParameters(parameters, job.NameFilterParameters);
        return parameters.ToArray();
    }

    /// <summary>
    /// Binds the <c>@n0, @n1, ...</c> placeholders <see cref="MetricNameFilter"/> emitted. The
    /// names are positional, so the parameters and the statement cannot drift apart.
    /// </summary>
    private static void AddFilterParameters(List<SqlParameter> parameters, IReadOnlyList<string> operands)
    {
        for (var index = 0; index < operands.Count; index++)
        {
            parameters.Add(StringParameter("@n" + index.ToString(CultureInfo.InvariantCulture), operands[index]));
        }
    }

    private static SqlParameter Date2Parameter(string name, DateTime value) =>
        new(name, SqlDbType.DateTime2) { Value = value };

    private static SqlParameter StringParameter(string name, string value) =>
        new(name, SqlDbType.NVarChar, -1) { Value = value };

    private static SqlParameter Int32Parameter(string name, int value) =>
        new(name, SqlDbType.Int) { Value = value };

    private static SqlParameter Int64Parameter(string name, long value) =>
        new(name, SqlDbType.BigInt) { Value = value };

    /// <summary>
    /// Reads a whole number out of a result set, whatever width the column turned out to be.
    /// </summary>
    /// <remarks>
    /// <c>GetInt64</c> is not used, on purpose. A column's type is decided by SQL Server from the
    /// expression that produced it, and <c>SUM</c> over an <c>int</c> column is an <c>int</c>:
    /// asking the driver for <see cref="SqlDataReader.GetInt64"/> of one throws
    /// <see cref="InvalidCastException"/>. That is how a measurement that had been handed a
    /// perfectly good number came back as "the database could not be measured" - the capacity query
    /// now says <c>BIGINT</c> explicitly, and this reads whatever integral type arrives anyway,
    /// because a monitor that stops reporting over a column's width is worse than one that rounds.
    /// </remarks>
    private static long ReadInt64(SqlDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? 0 : Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    /// <summary>The same, for the counts that are never larger than an <c>int</c>.</summary>
    private static int ReadInt32(SqlDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? 0 : Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    private static string JoinMessages(List<string> messages)
    {
        if (messages.Count == 0)
        {
            return string.Empty;
        }

        var joined = string.Join(" ", messages.Where(message => !string.IsNullOrWhiteSpace(message)));

        return joined.Length <= MaxMessageLength ? joined : joined[..MaxMessageLength] + "…";
    }

    private readonly record struct JobOutcome(
        long RawDeleted,
        long RollupsInserted,
        int Spans,
        bool Finished,
        string? Message)
    {
        public static JobOutcome None { get; } = new(0, 0, 0, true, null);
    }
}