using Microsoft.Data.Sqlite;

namespace Web.Monitoring.Configuration;

/// <summary>
/// The configuration database: a small SQLite file beside the monitor that holds every project,
/// every probe, the retention policy and the admin accounts.
/// <para>
/// SQLite rather than SQL Server, and that is a deliberate split. This file is kilobytes, is
/// read on every probe interval, and must be available before any database connection can be
/// made - so it lives on the disk the monitor is already running on, with no server, no login
/// and nothing to install. The *monitored data* stays in SQL Server, one database per project,
/// because that is tens of thousands of rows a day and the dashboards read it with T-SQL.
/// </para>
/// <para>
/// Every write bumps a revision number. The running host re-reads that one integer every few
/// seconds and reloads only when it has moved, which is what makes an edit made in the admin
/// panel reach the probes without a restart - and what makes the cost of checking near zero.
/// </para>
/// </summary>
public sealed class ConfigStore
{
    /// <summary>The file created next to the monitor when nothing else is configured.</summary>
    public const string DefaultFileName = "App_Data/monitoring-config.db";

    private readonly string _connectionString;
    private readonly ILogger<ConfigStore> _logger;

    public ConfigStore(string? path, ILogger<ConfigStore> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Fully qualified: the property below is called Path, and inside this class the simple
        // name would find the property rather than the type.
        var file = string.IsNullOrWhiteSpace(path) ? DefaultFileName : path.Trim();
        Path = System.IO.Path.GetFullPath(file);

        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path }.ToString();
    }

    /// <summary>The absolute path of the configuration file.</summary>
    public string Path { get; }

    /// <summary>
    /// False when the file could not be opened at all - a read-only folder, a path that cannot
    /// be created. The host then runs from <c>appsettings.json</c> alone: degraded, but running,
    /// which is the right trade for a monitor.
    /// </summary>
    public bool Available { get; private set; } = true;

    /// <summary>Why the store is unavailable, for the log and for <c>/health</c>.</summary>
    public string? UnavailableReason { get; private set; }

    /// <summary>Creates the file, the tables and the revision row. Never throws.</summary>
    public async Task InitialiseAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory))
            {
                System.IO.Directory.CreateDirectory(directory);
            }

            await using var connection = await OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = SchemaSql;
            await command.ExecuteNonQueryAsync(cancellationToken);

            // The revision row has to exist before anything can bump it.
            command.CommandText = """
                INSERT INTO ConfigRevision (Id, Version, UpdatedAtUtc) VALUES (1, 0, '')
                ON CONFLICT(Id) DO NOTHING;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);

            Available = true;
            UnavailableReason = null;
            _logger.LogInformation("Configuration database is ready at {Path}.", Path);
        }
        catch (Exception exception)
        {
            Available = false;
            UnavailableReason = exception.Message;
            _logger.LogError(
                exception,
                "The configuration database could not be opened at {Path}, so the host will run from appsettings.json alone. "
                + "Nothing is written there and no edit made anywhere is remembered until this is fixed.",
                Path);
        }
    }

    /// <summary>The current revision, or 0 when it has never been written to.</summary>
    public async Task<long> ReadVersionAsync(CancellationToken cancellationToken = default)
    {
        if (!Available)
        {
            return 0;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Version FROM ConfigRevision WHERE Id = 1;";

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? 0 : Convert.ToInt64(result);
    }

    /// <summary>Every project, in display order, each with its health targets attached.</summary>
    public async Task<IReadOnlyList<ProjectConfig>> ReadProjectsAsync(CancellationToken cancellationToken = default)
    {
        var projects = new List<ProjectConfig>();
        if (!Available)
        {
            return projects;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.Name, p.ConnectionString, p.Enabled, p.SortOrder,
                   p.MetricProbeJson, p.RetentionJson, p.StorageJson, p.CapacityJson, p.CompactionJson,
                   t.Name, t.Url, t.Token, t.Enabled, t.IntervalSeconds, t.InitialDelaySeconds
            FROM Projects p
            LEFT JOIN HealthTargets t ON t.ProjectId = p.Id
            ORDER BY p.SortOrder, p.Name, t.InitialDelaySeconds, t.Name;
            """;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        ProjectConfig? current = null;

        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);

            if (current is null || !string.Equals(current.Name, name, StringComparison.Ordinal))
            {
                current = ReadProject(reader);
                projects.Add(current);
            }

            // A LEFT JOIN produces one row with a null target for a project that has none.
            if (reader.IsDBNull(9))
            {
                continue;
            }

            current.HealthTargets.Add(ReadTarget(reader));
        }

        return projects;
    }

    /// <summary>The host settings, or defaults when nothing has been written yet.</summary>
    public async Task<HostSettings> ReadHostSettingsAsync(CancellationToken cancellationToken = default)
    {
        if (!Available)
        {
            return new HostSettings();
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Json FROM HostSettingsRow WHERE Id = 1;";

        var result = await command.ExecuteScalarAsync(cancellationToken);
        var json = result as string;

        if (ConfigJson.IsUnreadable<HostSettings>(json))
        {
            _logger.LogError("The stored host settings could not be read and the defaults are in force.");
            return new HostSettings();
        }

        return ConfigJson.ReadOrNew<HostSettings>(json);
    }

    /// <summary>Writes the host settings and bumps the revision, so the change reaches the loops.</summary>
    public async Task WriteHostSettingsAsync(HostSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        RequireAvailable();

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO HostSettingsRow (Id, Json, UpdatedAtUtc) VALUES (1, @json, @now)
            ON CONFLICT(Id) DO UPDATE SET Json = excluded.Json, UpdatedAtUtc = excluded.UpdatedAtUtc;
            """;
        Add(command, "@json", ConfigJson.Write(settings));
        Add(command, "@now", Now());
        await command.ExecuteNonQueryAsync(cancellationToken);

        await BumpAsync(connection, cancellationToken);
    }

    /// <summary>
    /// Inserts the project when it is new and replaces it when it is not, and stores every health
    /// target the project came with.
    /// <para>
    /// Targets that arrive are written; targets that do not arrive are left alone. A project edit
    /// must never delete a target the operator configured last week, so removing one is a separate
    /// call - but a project saved together with its targets keeps them, because a caller that
    /// handed them over meant for them to be stored.
    /// </para>
    /// </summary>
    public async Task UpsertProjectAsync(ProjectConfig project, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        RequireAvailable();
        Validate(project);

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Projects
                (Name, ConnectionString, Enabled, SortOrder, MetricProbeJson, RetentionJson,
                 StorageJson, CapacityJson, CompactionJson, UpdatedAtUtc)
            VALUES
                (@name, @connectionString, @enabled, @sortOrder, @metricProbe, @retention,
                 @storage, @capacity, @compaction, @now)
            ON CONFLICT(Name) DO UPDATE SET
                ConnectionString = excluded.ConnectionString,
                Enabled          = excluded.Enabled,
                SortOrder        = excluded.SortOrder,
                MetricProbeJson  = excluded.MetricProbeJson,
                RetentionJson    = excluded.RetentionJson,
                StorageJson      = excluded.StorageJson,
                CapacityJson     = excluded.CapacityJson,
                CompactionJson   = excluded.CompactionJson,
                UpdatedAtUtc     = excluded.UpdatedAtUtc;
            """;

        Add(command, "@name", project.Name.Trim());
        Add(command, "@connectionString", project.ConnectionString.Trim());
        Add(command, "@enabled", project.Enabled ? 1 : 0);
        Add(command, "@sortOrder", project.SortOrder);
        Add(command, "@metricProbe", ConfigJson.Write(project.MetricProbe));
        Add(command, "@retention", ConfigJson.Write(project.Retention));
        Add(command, "@storage", ConfigJson.Write(project.Storage));
        Add(command, "@capacity", ConfigJson.Write(project.Capacity));
        Add(command, "@compaction", ConfigJson.Write(project.Compaction));
        Add(command, "@now", Now());
        await command.ExecuteNonQueryAsync(cancellationToken);

        foreach (var target in project.HealthTargets)
        {
            await WriteTargetAsync(connection, project.Name, target, cancellationToken);
        }

        await BumpAsync(connection, cancellationToken);
    }

    /// <summary>Removes a project and every health target under it.</summary>
    public async Task<bool> DeleteProjectAsync(string name, CancellationToken cancellationToken = default)
    {
        RequireAvailable();

        await using var connection = await OpenAsync(cancellationToken);

        await using (var find = connection.CreateCommand())
        {
            find.CommandText = "SELECT Id FROM Projects WHERE Name = @name;";
            Add(find, "@name", name);
            var existing = await find.ExecuteScalarAsync(cancellationToken);
            if (existing is null || existing is DBNull)
            {
                return false;
            }

            await using var deleteTargets = connection.CreateCommand();
            deleteTargets.CommandText = "DELETE FROM HealthTargets WHERE ProjectId = @id;";
            Add(deleteTargets, "@id", Convert.ToInt64(existing));
            await deleteTargets.ExecuteNonQueryAsync(cancellationToken);

            await using var deleteProject = connection.CreateCommand();
            deleteProject.CommandText = "DELETE FROM Projects WHERE Id = @id;";
            Add(deleteProject, "@id", Convert.ToInt64(existing));
            await deleteProject.ExecuteNonQueryAsync(cancellationToken);
        }

        await BumpAsync(connection, cancellationToken);
        return true;
    }

    /// <summary>Adds or replaces one health target of one project.</summary>
    public async Task UpsertHealthTargetAsync(string projectName, ProbeOptions target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        RequireAvailable();

        var name = target.Target?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            throw new ArgumentException("A health target must have a name; rows are stored under it.", nameof(target));
        }

        await using var connection = await OpenAsync(cancellationToken);

        var projectId = await FindProjectIdAsync(connection, projectName, cancellationToken);
        if (projectId is null)
        {
            throw new ArgumentException($"No project named '{projectName}'.", nameof(projectName));
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO HealthTargets
                (ProjectId, Name, Url, Token, Enabled, IntervalSeconds, InitialDelaySeconds, UpdatedAtUtc)
            VALUES
                (@projectId, @name, @url, @token, @enabled, @interval, @delay, @now)
            ON CONFLICT(ProjectId, Name) DO UPDATE SET
                Url                = excluded.Url,
                Token              = excluded.Token,
                Enabled            = excluded.Enabled,
                IntervalSeconds    = excluded.IntervalSeconds,
                InitialDelaySeconds = excluded.InitialDelaySeconds,
                UpdatedAtUtc       = excluded.UpdatedAtUtc;
            """;

        Add(command, "@projectId", projectId.Value);
        Add(command, "@name", name);
        Add(command, "@url", target.Url?.Trim());
        Add(command, "@token", target.Token);
        Add(command, "@enabled", target.Enabled ? 1 : 0);
        Add(command, "@interval", Math.Max(1, target.IntervalSeconds));
        Add(command, "@delay", Math.Max(0, target.InitialDelaySeconds));
        Add(command, "@now", Now());
        await command.ExecuteNonQueryAsync(cancellationToken);

        await BumpAsync(connection, cancellationToken);
    }

    /// <summary>Removes one health target. True when there was one.</summary>
    public async Task<bool> DeleteHealthTargetAsync(string projectName, string targetName, CancellationToken cancellationToken = default)
    {
        RequireAvailable();

        await using var connection = await OpenAsync(cancellationToken);

        var projectId = await FindProjectIdAsync(connection, projectName, cancellationToken);
        if (projectId is null)
        {
            return false;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM HealthTargets WHERE ProjectId = @projectId AND Name = @name;";
        Add(command, "@projectId", projectId.Value);
        Add(command, "@name", targetName);

        var removed = await command.ExecuteNonQueryAsync(cancellationToken);
        if (removed > 0)
        {
            await BumpAsync(connection, cancellationToken);
        }

        return removed > 0;
    }

    /// <summary>
    /// True when the store has never been written to, which is when appsettings may seed it.
    /// <para>
    /// An empty project list on its own does not answer that, and treating it as if it did is how a
    /// deletion stopped being a deletion: an operator who removes the last project has also emptied
    /// the list, so the next start-up seeds from appsettings and the deleted project is back. The
    /// revision tells the two apart - every write bumps it, and a store that has never been touched
    /// has none.
    /// </para>
    /// </summary>
    public async Task<bool> IsEmptyAsync(CancellationToken cancellationToken = default)
    {
        if (!Available)
        {
            return true;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(1) FROM Projects;";

        var result = await command.ExecuteScalarAsync(cancellationToken);
        if (result is not null and not DBNull && Convert.ToInt64(result) > 0)
        {
            return false;
        }

        command.CommandText = "SELECT Version FROM ConfigRevision WHERE Id = 1;";

        var version = await command.ExecuteScalarAsync(cancellationToken);
        return version is null or DBNull || Convert.ToInt64(version) <= 0;
    }

    /// <summary>
    /// Seeds the store from whatever the host was configured with. Only ever called when the
    /// project list is empty, so an operator's edits are never overwritten by a restart.
    /// </summary>
    public async Task SeedAsync(IReadOnlyList<ProjectConfig> projects, HostSettings host, CancellationToken cancellationToken = default)
    {
        if (!Available || projects.Count == 0)
        {
            return;
        }

        // Guarded here rather than only at the call site: seeding is the one write that can
        // destroy an operator's work, so it refuses to run against a store that already holds
        // projects no matter who asks.
        if (!await IsEmptyAsync(cancellationToken))
        {
            // Either it holds projects, or it holds none and has been written to - in which case
            // the operator emptied it on purpose and a seed would undo that.
            _logger.LogInformation("The configuration database has already been written to, so the seed was skipped.");
            return;
        }

        await using var connection = await OpenAsync(cancellationToken);

        foreach (var project in projects)
        {
            await WriteProjectAsync(connection, project, cancellationToken);

            foreach (var target in project.HealthTargets)
            {
                await WriteTargetAsync(connection, project.Name, target, cancellationToken);
            }
        }

        await using (var hostCommand = connection.CreateCommand())
        {
            hostCommand.CommandText = """
                INSERT INTO HostSettingsRow (Id, Json, UpdatedAtUtc) VALUES (1, @json, @now)
                ON CONFLICT(Id) DO UPDATE SET Json = excluded.Json, UpdatedAtUtc = excluded.UpdatedAtUtc;
                """;
            Add(hostCommand, "@json", ConfigJson.Write(host));
            Add(hostCommand, "@now", Now());
            await hostCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await BumpAsync(connection, cancellationToken);
        _logger.LogInformation("Configuration database seeded with {Count} project(s).", projects.Count);
    }

    // ---------------------------------------------------------------- admin accounts

    public async Task<AdminUser?> FindUserAsync(string username, CancellationToken cancellationToken = default)
    {
        if (!Available || string.IsNullOrWhiteSpace(username))
        {
            return null;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Username, PasswordHash, Salt, Iterations, FailedAttempts, LockedUntilUtc
            FROM AdminUsers WHERE Username = @username COLLATE NOCASE;
            """;
        Add(command, "@username", username.Trim());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadUser(reader) : null;
    }

    public async Task<bool> CreateUserAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        RequireAvailable();

        var hash = PasswordHasher.Hash(password, out var salt);

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO AdminUsers (Username, PasswordHash, Salt, Iterations, CreatedAtUtc, UpdatedAtUtc)
            VALUES (@username, @hash, @salt, @iterations, @now, @now);
            """;
        Add(command, "@username", username.Trim());
        Add(command, "@hash", hash);
        Add(command, "@salt", salt);
        Add(command, "@iterations", PasswordHasher.DefaultIterations);
        Add(command, "@now", Now());

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            // UNIQUE constraint: the account already exists.
            return false;
        }

        return true;
    }

    /// <summary>
    /// Counts a failed login and locks the account once the limit is reached. The lock is stored
    /// as a moment rather than as a counter that has to be watched, so a restart cannot be used
    /// to clear it.
    /// </summary>
    public async Task RecordFailedLoginAsync(string username, int maxAttempts, int lockMinutes, CancellationToken cancellationToken = default)
    {
        if (!Available)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE AdminUsers
            SET FailedAttempts = FailedAttempts + 1,
                LockedUntilUtc = CASE
                    WHEN FailedAttempts + 1 >= @max THEN @lockedUntil
                    ELSE LockedUntilUtc
                END,
                UpdatedAtUtc = @now
            WHERE Username = @username COLLATE NOCASE;
            """;
        Add(command, "@max", Math.Max(1, maxAttempts));
        Add(command, "@lockedUntil", DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, lockMinutes)).ToString("O"));
        Add(command, "@now", Now());
        Add(command, "@username", username.Trim());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Clears the failure count after a successful login.</summary>
    public async Task RecordSuccessfulLoginAsync(string username, CancellationToken cancellationToken = default)
    {
        if (!Available)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE AdminUsers SET FailedAttempts = 0, LockedUntilUtc = NULL, UpdatedAtUtc = @now
            WHERE Username = @username COLLATE NOCASE;
            """;
        Add(command, "@now", Now());
        Add(command, "@username", username.Trim());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Records what an operator did. The panel is a live system, so its edits are logged.</summary>
    public async Task WriteAuditAsync(string actor, string action, string? detail, CancellationToken cancellationToken = default)
    {
        if (!Available)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO AuditLog (AtUtc, Actor, Action, Detail) VALUES (@at, @actor, @action, @detail);";
        Add(command, "@at", Now());
        Add(command, "@actor", actor);
        Add(command, "@action", action);

        // The column is NOT NULL with an empty-string default, and an operation with nothing to
        // say - changing a password, for one - has nothing to say. Passing null here failed the
        // insert and turned a successful password change into a 500, after the new hash was
        // already stored: the change took effect and the operator was told it had not.
        Add(command, "@detail", detail ?? string.Empty);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AuditEntry>> ReadAuditAsync(int take, CancellationToken cancellationToken = default)
    {
        var entries = new List<AuditEntry>();
        if (!Available)
        {
            return entries;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT AtUtc, Actor, Action, Detail FROM AuditLog
            ORDER BY Id DESC LIMIT @take;
            """;
        Add(command, "@take", Math.Clamp(take, 1, 500));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(new AuditEntry(
                ReadTime(reader, 0) ?? DateTimeOffset.MinValue,
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return entries;
    }

    /// <summary>Replaces an account's password hash, salt and iteration count.</summary>
    public async Task<bool> ReplacePasswordAsync(
        string username,
        string passwordHash,
        string salt,
        int iterations,
        CancellationToken cancellationToken = default)
    {
        RequireAvailable();

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE AdminUsers
            SET PasswordHash = @hash, Salt = @salt, Iterations = @iterations,
                FailedAttempts = 0, LockedUntilUtc = NULL, UpdatedAtUtc = @now
            WHERE Username = @username COLLATE NOCASE;
            """;
        Add(command, "@hash", passwordHash);
        Add(command, "@salt", salt);
        Add(command, "@iterations", iterations);
        Add(command, "@now", Now());
        Add(command, "@username", username);

        var changed = await command.ExecuteNonQueryAsync(cancellationToken);
        return changed > 0;
    }

    /// <summary>True when the account exists, is not locked, and the password matches.</summary>
    public async Task<bool> VerifyPasswordAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        var user = await FindUserAsync(username, cancellationToken);
        return user is not null && !user.IsLocked && PasswordHasher.Verify(password, user.PasswordHash, user.Salt, user.Iterations);
    }

    // ---------------------------------------------------------------- secrets

    /// <summary>
    /// Reads a secret the host has to remember across restarts - today the key that signs admin
    /// sessions. It lives in the same file as the configuration, which is no more secret than the
    /// file already is: the protection is the file permissions on the machine, and the point of
    /// storing it is that a restart does not log every open browser out.
    /// </summary>
    public async Task<string?> ReadSecretAsync(string name, CancellationToken cancellationToken = default)
    {
        if (!Available || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM Secrets WHERE Name = @name;";
        Add(command, "@name", name);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result as string;
    }

    /// <summary>Stores a secret, and only if it is not already there. Never bumps the revision.</summary>
    public async Task WriteSecretAsync(string name, string value, CancellationToken cancellationToken = default)
    {
        if (!Available || string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(value))
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Secrets (Name, Value, CreatedAtUtc) VALUES (@name, @value, @now) ON CONFLICT(Name) DO NOTHING;";
        Add(command, "@name", name);
        Add(command, "@value", value);
        Add(command, "@now", Now());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // ---------------------------------------------------------------- internals

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS ConfigRevision
        (
            Id           INTEGER PRIMARY KEY CHECK (Id = 1),
            Version      INTEGER NOT NULL DEFAULT 0,
            UpdatedAtUtc TEXT    NOT NULL DEFAULT ''
        );

        CREATE TABLE IF NOT EXISTS Projects
        (
            Id               INTEGER PRIMARY KEY AUTOINCREMENT,
            Name             TEXT    NOT NULL UNIQUE,
            ConnectionString TEXT    NOT NULL DEFAULT '',
            Enabled          INTEGER NOT NULL DEFAULT 1,
            SortOrder        INTEGER NOT NULL DEFAULT 0,
            MetricProbeJson  TEXT    NOT NULL DEFAULT '{}',
            RetentionJson    TEXT    NOT NULL DEFAULT '',
            StorageJson      TEXT    NOT NULL DEFAULT '',
            CapacityJson     TEXT    NOT NULL DEFAULT '',
            CompactionJson   TEXT    NOT NULL DEFAULT '',
            UpdatedAtUtc     TEXT    NOT NULL DEFAULT ''
        );

        CREATE TABLE IF NOT EXISTS HealthTargets
        (
            Id                 INTEGER PRIMARY KEY AUTOINCREMENT,
            ProjectId          INTEGER NOT NULL,
            Name               TEXT    NOT NULL,
            Url                TEXT,
            Token              TEXT,
            Enabled            INTEGER NOT NULL DEFAULT 1,
            IntervalSeconds    INTEGER NOT NULL DEFAULT 60,
            InitialDelaySeconds INTEGER NOT NULL DEFAULT 0,
            UpdatedAtUtc       TEXT    NOT NULL DEFAULT '',
            UNIQUE (ProjectId, Name)
        );

        CREATE TABLE IF NOT EXISTS HostSettingsRow
        (
            Id           INTEGER PRIMARY KEY CHECK (Id = 1),
            Json         TEXT NOT NULL DEFAULT '',
            UpdatedAtUtc TEXT NOT NULL DEFAULT ''
        );

        CREATE TABLE IF NOT EXISTS AdminUsers
        (
            Id              INTEGER PRIMARY KEY AUTOINCREMENT,
            Username        TEXT    NOT NULL UNIQUE,
            PasswordHash    TEXT    NOT NULL,
            Salt            TEXT    NOT NULL,
            Iterations      INTEGER NOT NULL DEFAULT 100000,
            FailedAttempts  INTEGER NOT NULL DEFAULT 0,
            LockedUntilUtc  TEXT,
            CreatedAtUtc    TEXT    NOT NULL DEFAULT '',
            UpdatedAtUtc    TEXT    NOT NULL DEFAULT ''
        );

        CREATE TABLE IF NOT EXISTS AuditLog
        (
            Id     INTEGER PRIMARY KEY AUTOINCREMENT,
            AtUtc  TEXT NOT NULL DEFAULT '',
            Actor  TEXT NOT NULL DEFAULT '',
            Action TEXT NOT NULL DEFAULT '',
            Detail TEXT NOT NULL DEFAULT ''
        );

        CREATE TABLE IF NOT EXISTS Secrets
        (
            Name  TEXT PRIMARY KEY,
            Value TEXT NOT NULL,
            CreatedAtUtc TEXT NOT NULL DEFAULT ''
        );

        CREATE INDEX IF NOT EXISTS IX_HealthTargets_Project ON HealthTargets (ProjectId);
        CREATE INDEX IF NOT EXISTS IX_AuditLog_AtUtc ON AuditLog (AtUtc);
        """;

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        // WAL, so a reader never blocks the writer that is bumping the revision, and a busy
        // timeout, so two writes in the same second queue instead of failing.
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);

        return connection;
    }

    private static async Task BumpAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO ConfigRevision (Id, Version, UpdatedAtUtc) VALUES (1, 1, @now)
            ON CONFLICT(Id) DO UPDATE SET Version = Version + 1, UpdatedAtUtc = excluded.UpdatedAtUtc;
            """;
        Add(command, "@now", Now());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long?> FindProjectIdAsync(SqliteConnection connection, string name, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id FROM Projects WHERE Name = @name;";
        Add(command, "@name", name);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? null : Convert.ToInt64(result);
    }

    private async Task WriteProjectAsync(SqliteConnection connection, ProjectConfig project, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Projects
                (Name, ConnectionString, Enabled, SortOrder, MetricProbeJson, RetentionJson,
                 StorageJson, CapacityJson, CompactionJson, UpdatedAtUtc)
            VALUES
                (@name, @connectionString, @enabled, @sortOrder, @metricProbe, @retention,
                 @storage, @capacity, @compaction, @now)
            ON CONFLICT(Name) DO UPDATE SET
                ConnectionString = excluded.ConnectionString,
                Enabled          = excluded.Enabled,
                SortOrder        = excluded.SortOrder,
                MetricProbeJson  = excluded.MetricProbeJson,
                RetentionJson    = excluded.RetentionJson,
                StorageJson      = excluded.StorageJson,
                CapacityJson     = excluded.CapacityJson,
                CompactionJson   = excluded.CompactionJson,
                UpdatedAtUtc     = excluded.UpdatedAtUtc;
            """;

        Add(command, "@name", project.Name.Trim());
        Add(command, "@connectionString", project.ConnectionString.Trim());
        Add(command, "@enabled", project.Enabled ? 1 : 0);
        Add(command, "@sortOrder", project.SortOrder);
        Add(command, "@metricProbe", ConfigJson.Write(project.MetricProbe));
        Add(command, "@retention", ConfigJson.Write(project.Retention));
        Add(command, "@storage", ConfigJson.Write(project.Storage));
        Add(command, "@capacity", ConfigJson.Write(project.Capacity));
        Add(command, "@compaction", ConfigJson.Write(project.Compaction));
        Add(command, "@now", Now());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task WriteTargetAsync(SqliteConnection connection, string projectName, ProbeOptions target, CancellationToken cancellationToken)
    {
        var name = target.Target?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            return;
        }

        var projectId = await FindProjectIdAsync(connection, projectName, cancellationToken);
        if (projectId is null)
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO HealthTargets
                (ProjectId, Name, Url, Token, Enabled, IntervalSeconds, InitialDelaySeconds, UpdatedAtUtc)
            VALUES
                (@projectId, @name, @url, @token, @enabled, @interval, @delay, @now)
            ON CONFLICT(ProjectId, Name) DO UPDATE SET
                Url                 = excluded.Url,
                Token               = excluded.Token,
                Enabled             = excluded.Enabled,
                IntervalSeconds     = excluded.IntervalSeconds,
                InitialDelaySeconds = excluded.InitialDelaySeconds,
                UpdatedAtUtc        = excluded.UpdatedAtUtc;
            """;

        Add(command, "@projectId", projectId.Value);
        Add(command, "@name", name);
        Add(command, "@url", target.Url?.Trim());
        Add(command, "@token", target.Token);
        Add(command, "@enabled", target.Enabled ? 1 : 0);
        Add(command, "@interval", Math.Max(1, target.IntervalSeconds));
        Add(command, "@delay", Math.Max(0, target.InitialDelaySeconds));
        Add(command, "@now", Now());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static ProjectConfig ReadProject(SqliteDataReader reader) => new()
    {
        Name = reader.GetString(0),
        ConnectionString = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
        Enabled = !reader.IsDBNull(2) && Convert.ToInt64(reader.GetValue(2)) != 0,
        SortOrder = reader.IsDBNull(3) ? 0 : Convert.ToInt32(reader.GetValue(3)),
        MetricProbe = ConfigJson.ReadOrNew<ProbeOptions>(reader.IsDBNull(4) ? null : reader.GetString(4)),
        Retention = ConfigJson.ReadOrNew<RetentionOptions>(reader.IsDBNull(5) ? null : reader.GetString(5)),
        Storage = ConfigJson.ReadOrNew<StorageOptions>(reader.IsDBNull(6) ? null : reader.GetString(6)),
        Capacity = ConfigJson.ReadOrNew<CapacityOptions>(reader.IsDBNull(7) ? null : reader.GetString(7)),
        Compaction = ConfigJson.ReadOrNew<CompactionOptions>(reader.IsDBNull(8) ? null : reader.GetString(8))
    };

    private static ProbeOptions ReadTarget(SqliteDataReader reader) => new()
    {
        Target = reader.GetString(9),
        Url = reader.IsDBNull(10) ? null : reader.GetString(10),
        Token = reader.IsDBNull(11) ? null : reader.GetString(11),
        Enabled = !reader.IsDBNull(12) && Convert.ToInt64(reader.GetValue(12)) != 0,
        IntervalSeconds = reader.IsDBNull(13) ? 60 : Convert.ToInt32(reader.GetValue(13)),
        InitialDelaySeconds = reader.IsDBNull(14) ? 0 : Convert.ToInt32(reader.GetValue(14))
    };

    private static AdminUser ReadUser(SqliteDataReader reader)
    {
        var lockedUntil = ReadTime(reader, 5);

        return new AdminUser(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? PasswordHasher.DefaultIterations : Convert.ToInt32(reader.GetValue(3)),
            reader.IsDBNull(4) ? 0 : Convert.ToInt32(reader.GetValue(4)),
            lockedUntil,
            lockedUntil is { } until && until > DateTimeOffset.UtcNow);
    }

    private static DateTimeOffset? ReadTime(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        var text = reader.GetString(ordinal);
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed.ToUniversalTime()
            : null;
    }

    private static void Add(SqliteCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private static string Now() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    private static void Validate(ProjectConfig project)
    {
        if (string.IsNullOrWhiteSpace(project.Name))
        {
            throw new ArgumentException("A project must have a name; every row it writes is attributed to it.", nameof(project));
        }
    }

    private void RequireAvailable()
    {
        if (!Available)
        {
            throw new InvalidOperationException(
                $"The configuration database is unavailable ({UnavailableReason}), so nothing can be changed at runtime.");
        }
    }
}

/// <summary>One admin account, as stored. The password is never in here - only its hash.</summary>
/// <param name="Username">The name the operator types.</param>
/// <param name="PasswordHash">PBKDF2-SHA256 of the password, base64.</param>
/// <param name="Salt">The random salt the hash was made with, base64.</param>
/// <param name="Iterations">Stored per account, so raising the default does not invalidate anyone.</param>
/// <param name="FailedAttempts">Consecutive failures, cleared by a successful login.</param>
/// <param name="LockedUntilUtc">When the lock expires, or null when the account is not locked.</param>
/// <param name="IsLocked">True while the lock is still in force.</param>
public sealed record AdminUser(
    string Username,
    string PasswordHash,
    string Salt,
    int Iterations,
    int FailedAttempts,
    DateTimeOffset? LockedUntilUtc,
    bool IsLocked);

/// <summary>One line of the audit trail: who did what, when.</summary>
public sealed record AuditEntry(DateTimeOffset AtUtc, string Actor, string Action, string? Detail);