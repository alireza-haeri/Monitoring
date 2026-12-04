using Microsoft.Extensions.Logging.Abstractions;

namespace Web.Monitoring.Tests;

/// <summary>
/// The configuration database, exercised against a real SQLite file rather than a fake.
/// <para>
/// A fake would prove nothing here: what this class is for is the parts that only exist in a real
/// driver - the upsert, the revision counter every write has to bump, the way a nested settings
/// object survives a round trip, and the fact that a database which cannot be opened says so
/// instead of throwing at the worst possible moment.
/// </para>
/// </summary>
public sealed class ConfigStoreTests : IAsyncLifetime
{
    // Not readonly: the fixture is set up by the runner between construction and the first test,
    // which is also where the database is opened. A field that has to be written there cannot be
    // one the compiler is told never changes again.
    private string _path = string.Empty;
    private ConfigStore _store = null!;

    public async Task InitializeAsync()
    {
        _path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "monitoring-config-" + Guid.NewGuid().ToString("N") + ".db");

        _store = new ConfigStore(_path, NullLogger<ConfigStore>.Instance);
        await _store.InitialiseAsync();
    }

    public Task DisposeAsync()
    {
        // WAL leaves two side files behind; removing the database without them leaks a handle.
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            var file = _path + suffix;
            try
            {
                if (System.IO.File.Exists(file))
                {
                    System.IO.File.Delete(file);
                }
            }
            catch (IOException)
            {
                // A test that cannot clean up after itself has failed for a different reason.
            }
        }

        return Task.CompletedTask;
    }

    [Fact]
    public void InitialiseMakesTheStoreAvailable()
    {
        // Nothing here is awaited: the store was opened by the fixture, and what this checks is
        // the state that opening left behind.
        Assert.True(_store.Available);
        Assert.Null(_store.UnavailableReason);
        Assert.True(System.IO.File.Exists(_path));
    }

    [Fact]
    public async Task AStoreThatCannotBeOpenedSaysSoInsteadOfThrowing()
    {
        // A directory that does not exist and cannot be created: the path is a file, so creating
        // the directory fails, which is exactly the shape of a read-only deployment folder.
        var blocker = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "monitoring-blocker-" + Guid.NewGuid().ToString("N"));
        System.IO.File.WriteAllText(blocker, "not a directory");

        try
        {
            var store = new ConfigStore(
                System.IO.Path.Combine(blocker, "nested", "config.db"),
                NullLogger<ConfigStore>.Instance);

            await store.InitialiseAsync();

            Assert.False(store.Available);
            Assert.False(string.IsNullOrWhiteSpace(store.UnavailableReason));

            // And every read is safe: an empty configuration, never an exception at three in the
            // morning while a probe is trying to find out what to do.
            var projects = await store.ReadProjectsAsync();
            Assert.Empty(projects);
            Assert.Equal(0, await store.ReadVersionAsync());
        }
        finally
        {
            System.IO.File.Delete(blocker);
        }
    }

    [Fact]
    public async Task AProjectSurvivesTheRoundTripWithEverythingItCarried()
    {
        var project = SampleProject("alpha");
        project.Retention.Rules.Add(new RetentionRule
        {
            Name = "business",
            Pattern = "*_business_*",
            RawRetentionMinutes = 2880,
            Levels = { new RollupLevel(5, 14), new RollupLevel(60, 90) }
        });

        await _store.UpsertProjectAsync(project);

        var loaded = Assert.Single(await _store.ReadProjectsAsync());

        Assert.Equal("alpha", loaded.Name);
        Assert.Equal(project.ConnectionString, loaded.ConnectionString);
        Assert.True(loaded.Enabled);
        Assert.Equal(7, loaded.SortOrder);
        Assert.Equal("https://alpha.example/metrics", loaded.MetricProbe.Url);
        Assert.Equal("secret-token", loaded.MetricProbe.Token);
        Assert.Equal(90, loaded.MetricProbe.IntervalSeconds);

        // The nested chain is the part that would silently flatten if the settings were stored as
        // columns instead of a document: two layers, in order, with their own retention.
        var rule = Assert.Single(loaded.Retention.Rules);
        Assert.Equal("*_business_*", rule.Pattern);
        Assert.Equal(2880, rule.RawRetentionMinutes);
        Assert.Equal(new[] { 5, 60 }, rule.Levels.Select(level => level.BucketMinutes).ToArray());
        Assert.Equal(new[] { 14, 90 }, rule.Levels.Select(level => level.RetentionDays).ToArray());

        Assert.Equal(1234, loaded.Capacity.TrimPercent);
        Assert.Equal(new[] { 1, 2, 3 }, loaded.Compaction.RunAtHoursUtc);
    }

    [Fact]
    public async Task EveryWriteMovesTheRevisionAndEveryReadOfItIsOneInteger()
    {
        Assert.Equal(0, await _store.ReadVersionAsync());

        await _store.UpsertProjectAsync(SampleProject("alpha"));
        var afterFirst = await _store.ReadVersionAsync();
        Assert.Equal(1, afterFirst);

        await _store.UpsertProjectAsync(SampleProject("beta"));
        Assert.Equal(2, await _store.ReadVersionAsync());

        // Writing the same project twice is still a change: the revision counts edits, not rows.
        await _store.UpsertProjectAsync(SampleProject("beta"));
        Assert.Equal(3, await _store.ReadVersionAsync());
    }

    [Fact]
    public async Task HealthTargetsBelongToTheirProjectAndComeBackWithIt()
    {
        await _store.UpsertProjectAsync(SampleProject("alpha"));
        await _store.UpsertProjectAsync(SampleProject("beta"));

        await _store.UpsertHealthTargetAsync("alpha", new ProbeOptions { Target = "api", Url = "https://alpha/health" });
        await _store.UpsertHealthTargetAsync("beta", new ProbeOptions { Target = "panel", Url = "https://beta/health" });

        var projects = await _store.ReadProjectsAsync();

        Assert.Equal(new[] { "api" }, projects.Single(p => p.Name == "alpha").HealthTargets.Select(t => t.Target).ToArray());
        Assert.Equal(new[] { "panel" }, projects.Single(p => p.Name == "beta").HealthTargets.Select(t => t.Target).ToArray());
    }

    [Fact]
    public async Task DeletingAProjectTakesItsTargetsWithIt()
    {
        await _store.UpsertProjectAsync(SampleProject("alpha"));
        await _store.UpsertHealthTargetAsync("alpha", new ProbeOptions { Target = "api", Url = "https://alpha/health" });

        Assert.True(await _store.DeleteProjectAsync("alpha"));
        Assert.False(await _store.DeleteProjectAsync("alpha"));

        Assert.Empty(await _store.ReadProjectsAsync());
    }

    [Fact]
    public async Task ATargetWithoutANameIsRefusedRatherThanStored()
    {
        await _store.UpsertProjectAsync(SampleProject("alpha"));

        // Rows are stored under the target name; one without it could not be told apart from any
        // other, so the store refuses instead of writing something unreadable.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _store.UpsertHealthTargetAsync("alpha", new ProbeOptions { Target = "  ", Url = "https://alpha/health" }));
    }

    [Fact]
    public async Task HostSettingsRoundTripAndDefaultWhenNothingWasWritten()
    {
        Assert.Equal(20, (await _store.ReadHostSettingsAsync()).ConfigPollSeconds);

        var settings = new HostSettings { ConfigPollSeconds = 5, WatchdogStaleFactor = 9 };
        await _store.WriteHostSettingsAsync(settings);

        var loaded = await _store.ReadHostSettingsAsync();
        Assert.Equal(5, loaded.ConfigPollSeconds);
        Assert.Equal(9, loaded.WatchdogStaleFactor);

        // Everything the document did not mention comes back at its default, which is what makes
        // a settings object written by an older build readable by a newer one.
        Assert.Equal(15, loaded.HttpTimeoutSeconds);
    }

    [Fact]
    public async Task SeedWritesWhatTheHostWasConfiguredWithAndOnlyOnce()
    {
        Assert.True(await _store.IsEmptyAsync());

        await _store.SeedAsync(new[] { SampleProject("alpha"), SampleProject("beta") }, new HostSettings());

        Assert.False(await _store.IsEmptyAsync());
        Assert.Equal(
            new[] { "alpha", "beta" },
            (await _store.ReadProjectsAsync()).Select(project => project.Name).OrderBy(name => name).ToArray());

        // Seeding twice would be a restart overwriting an operator's edits, so the guard matters.
        await _store.SeedAsync(new[] { SampleProject("gamma") }, new HostSettings());
        Assert.DoesNotContain("gamma", (await _store.ReadProjectsAsync()).Select(project => project.Name));
    }

    [Fact]
    public async Task AnAdminAccountIsCreatedHashedAndVerifiesOnlyTheRightPassword()
    {
        Assert.True(await _store.CreateUserAsync("admin", "correct horse battery"));

        // Creating the same account twice is refused rather than silently replacing the password.
        Assert.False(await _store.CreateUserAsync("admin", "something else"));

        var user = await _store.FindUserAsync("admin");
        Assert.NotNull(user);
        Assert.False(user.IsLocked);

        // What is stored is not the password: the hash and the salt are what an attacker reading
        // the file on the server would get.
        Assert.NotEqual("correct horse battery", user.PasswordHash);
        Assert.False(string.IsNullOrWhiteSpace(user.Salt));

        Assert.True(await _store.VerifyPasswordAsync("admin", "correct horse battery"));
        Assert.False(await _store.VerifyPasswordAsync("admin", "wrong"));
        Assert.Null(await _store.FindUserAsync("nobody"));
    }

    [Fact]
    public async Task RepeatedFailuresLockTheAccountAndASuccessfulLoginClearsThem()
    {
        await _store.CreateUserAsync("admin", "correct horse battery");

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await _store.RecordFailedLoginAsync("admin", maxAttempts: 3, lockMinutes: 15);
        }

        var locked = await _store.FindUserAsync("admin");
        Assert.NotNull(locked);
        Assert.Equal(3, locked.FailedAttempts);
        Assert.True(locked.IsLocked);
        Assert.NotNull(locked.LockedUntilUtc);

        await _store.RecordSuccessfulLoginAsync("admin");

        var cleared = await _store.FindUserAsync("admin");
        Assert.NotNull(cleared);
        Assert.Equal(0, cleared.FailedAttempts);
        Assert.False(cleared.IsLocked);
    }

    [Fact]
    public async Task ChangingThePasswordInvalidatesTheOldOne()
    {
        await _store.CreateUserAsync("admin", "correct horse battery");
        Assert.True(await _store.VerifyPasswordAsync("admin", "correct horse battery"));

        var hash = PasswordHasher.Hash("a new password", out var salt);
        Assert.True(await _store.ReplacePasswordAsync("admin", hash, salt, PasswordHasher.DefaultIterations));

        Assert.False(await _store.VerifyPasswordAsync("admin", "correct horse battery"));
        Assert.True(await _store.VerifyPasswordAsync("admin", "a new password"));
    }

    [Fact]
    public async Task TheAuditTrailRecordsWhatAnOperatorDid()
    {
        await _store.WriteAuditAsync("admin", "project-updated", "alpha");
        await _store.WriteAuditAsync("admin", "target-deleted", "alpha/api");

        var entries = await _store.ReadAuditAsync(10);

        Assert.Equal(2, entries.Count);

        // Newest first, so the panel shows what just happened at the top.
        Assert.Equal("target-deleted", entries[0].Action);
        Assert.Equal("alpha/api", entries[0].Detail);

        // Two of the panel's changes have nothing to say about a row - the host settings and the
        // password - and are written with no detail at all. The column is NOT NULL, and a null
        // reaching it failed the insert *after* the change had already taken effect: the operator
        // was told the password had not changed, and it had. The store answers that with an empty
        // string, which is what comes back out.
        await _store.WriteAuditAsync("admin", "password-changed", null);

        var withNothingToSay = await _store.ReadAuditAsync(10);
        Assert.Equal(3, withNothingToSay.Count);
        Assert.Equal("password-changed", withNothingToSay[0].Action);
        Assert.Equal(string.Empty, withNothingToSay[0].Detail);
    }

    [Fact]
    public async Task ASecretIsStoredOnceAndReadBack()
    {
        Assert.Null(await _store.ReadSecretAsync("admin-session-key"));

        await _store.WriteSecretAsync("admin-session-key", "first");
        await _store.WriteSecretAsync("admin-session-key", "second");

        // Written once on purpose: a restart must not invent a new signing key, or every open
        // browser is logged out and every session token in flight stops working.
        Assert.Equal("first", await _store.ReadSecretAsync("admin-session-key"));
    }

    private static ProjectConfig SampleProject(string name) => new()
    {
        Name = name,
        ConnectionString = $"Server=localhost,1433;Database={name};User ID=sa;Password=hunter2;TrustServerCertificate=True",
        Enabled = true,
        SortOrder = name == "alpha" ? 7 : 3,
        MetricProbe = new ProbeOptions
        {
            Enabled = true,
            Url = $"https://{name}.example/metrics",
            Token = "secret-token",
            IntervalSeconds = 90,
            InitialDelaySeconds = 15,
            Target = "metrics"
        },
        Capacity = new CapacityOptions { TrimPercent = 1234 },
        Compaction = new CompactionOptions { RunAtHoursUtc = new[] { 1, 2, 3 } }
    };
}