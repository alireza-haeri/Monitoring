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
public sealed class ConfigStoreTests : IDisposable
{
    private readonly string _path;
    private readonly ConfigStore _store;

    public ConfigStoreTests()
    {
        _path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "monitoring-config-" + Guid.NewGuid().ToString("N") + ".db");

        _store = new ConfigStore(_path, NullLogger<ConfigStore>.Instance);
        _store.InitialiseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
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
    }

    [Fact]
    public void InitialiseMakesTheStoreAvailable()
    {
        Assert.True(_store.Available);
        Assert.Null(_store.UnavailableReason);
        Assert.True(System.IO.File.Exists(_path));
    }

    [Fact]
    public void AStoreThatCannotBeOpenedSaysSoInsteadOfThrowing()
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

            store.InitialiseAsync().GetAwaiter().GetResult();

            Assert.False(store.Available);
            Assert.False(string.IsNullOrWhiteSpace(store.UnavailableReason));

            // And every read is safe: an empty configuration, never an exception at three in the
            // morning while a probe is trying to find out what to do.
            var projects = store.ReadProjectsAsync().GetAwaiter().GetResult();
            Assert.Empty(projects);
            Assert.Equal(0, store.ReadVersionAsync().GetAwaiter().GetResult());
        }
        finally
        {
            System.IO.File.Delete(blocker);
        }
    }

    [Fact]
    public void AProjectSurvivesTheRoundTripWithEverythingItCarried()
    {
        var project = SampleProject("alpha");
        project.Retention.Rules.Add(new RetentionRule
        {
            Name = "business",
            Pattern = "*_business_*",
            RawRetentionMinutes = 2880,
            Levels = { new RollupLevel(5, 14), new RollupLevel(60, 90) }
        });

        _store.UpsertProjectAsync(project).GetAwaiter().GetResult();

        var loaded = Assert.Single(_store.ReadProjectsAsync().GetAwaiter().GetResult());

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
    public void EveryWriteMovesTheRevisionAndEveryReadOfItIsOneInteger()
    {
        Assert.Equal(0, _store.ReadVersionAsync().GetAwaiter().GetResult());

        _store.UpsertProjectAsync(SampleProject("alpha")).GetAwaiter().GetResult();
        var afterFirst = _store.ReadVersionAsync().GetAwaiter().GetResult();
        Assert.Equal(1, afterFirst);

        _store.UpsertProjectAsync(SampleProject("beta")).GetAwaiter().GetResult();
        Assert.Equal(2, _store.ReadVersionAsync().GetAwaiter().GetResult());

        // Writing the same project twice is still a change: the revision counts edits, not rows.
        _store.UpsertProjectAsync(SampleProject("beta")).GetAwaiter().GetResult();
        Assert.Equal(3, _store.ReadVersionAsync().GetAwaiter().GetResult());
    }

    [Fact]
    public void HealthTargetsBelongToTheirProjectAndComeBackWithIt()
    {
        _store.UpsertProjectAsync(SampleProject("alpha")).GetAwaiter().GetResult();
        _store.UpsertProjectAsync(SampleProject("beta")).GetAwaiter().GetResult();

        _store.UpsertHealthTargetAsync("alpha", new ProbeOptions { Target = "api", Url = "https://alpha/health" }).GetAwaiter().GetResult();
        _store.UpsertHealthTargetAsync("beta", new ProbeOptions { Target = "panel", Url = "https://beta/health" }).GetAwaiter().GetResult();

        var projects = _store.ReadProjectsAsync().GetAwaiter().GetResult();

        Assert.Equal(new[] { "api" }, projects.Single(p => p.Name == "alpha").HealthTargets.Select(t => t.Target).ToArray());
        Assert.Equal(new[] { "panel" }, projects.Single(p => p.Name == "beta").HealthTargets.Select(t => t.Target).ToArray());
    }

    [Fact]
    public void DeletingAProjectTakesItsTargetsWithIt()
    {
        _store.UpsertProjectAsync(SampleProject("alpha")).GetAwaiter().GetResult();
        _store.UpsertHealthTargetAsync("alpha", new ProbeOptions { Target = "api", Url = "https://alpha/health" }).GetAwaiter().GetResult();

        Assert.True(_store.DeleteProjectAsync("alpha").GetAwaiter().GetResult());
        Assert.False(_store.DeleteProjectAsync("alpha").GetAwaiter().GetResult());

        Assert.Empty(_store.ReadProjectsAsync().GetAwaiter().GetResult());
    }

    [Fact]
    public void ATargetWithoutANameIsRefusedRatherThanStored()
    {
        _store.UpsertProjectAsync(SampleProject("alpha")).GetAwaiter().GetResult();

        // Rows are stored under the target name; one without it could not be told apart from any
        // other, so the store refuses instead of writing something unreadable.
        Assert.Throws<ArgumentException>(() =>
            _store.UpsertHealthTargetAsync("alpha", new ProbeOptions { Target = "  ", Url = "https://alpha/health" })
                .GetAwaiter().GetResult());
    }

    [Fact]
    public void HostSettingsRoundTripAndDefaultWhenNothingWasWritten()
    {
        Assert.Equal(20, _store.ReadHostSettingsAsync().GetAwaiter().GetResult().ConfigPollSeconds);

        var settings = new HostSettings { ConfigPollSeconds = 5, WatchdogStaleFactor = 9 };
        _store.WriteHostSettingsAsync(settings).GetAwaiter().GetResult();

        var loaded = _store.ReadHostSettingsAsync().GetAwaiter().GetResult();
        Assert.Equal(5, loaded.ConfigPollSeconds);
        Assert.Equal(9, loaded.WatchdogStaleFactor);

        // Everything the document did not mention comes back at its default, which is what makes
        // a settings object written by an older build readable by a newer one.
        Assert.Equal(15, loaded.HttpTimeoutSeconds);
    }

    [Fact]
    public void SeedWritesWhatTheHostWasConfiguredWithAndOnlyOnce()
    {
        Assert.True(_store.IsEmptyAsync().GetAwaiter().GetResult());

        _store.SeedAsync(new[] { SampleProject("alpha"), SampleProject("beta") }, new HostSettings()).GetAwaiter().GetResult();

        Assert.False(_store.IsEmptyAsync().GetAwaiter().GetResult());
        Assert.Equal(new[] { "alpha", "beta" }, _store.ReadProjectsAsync().GetAwaiter().GetResult().Select(p => p.Name).OrderBy(n => n).ToArray());

        // Seeding twice would be a restart overwriting an operator's edits, so the guard matters.
        _store.SeedAsync(new[] { SampleProject("gamma") }, new HostSettings()).GetAwaiter().GetResult();
        Assert.DoesNotContain("gamma", _store.ReadProjectsAsync().GetAwaiter().GetResult().Select(p => p.Name));
    }

    [Fact]
    public void AnAdminAccountIsCreatedHashedAndVerifiesOnlyTheRightPassword()
    {
        Assert.True(_store.CreateUserAsync("admin", "correct horse battery").GetAwaiter().GetResult());

        // Creating the same account twice is refused rather than silently replacing the password.
        Assert.False(_store.CreateUserAsync("admin", "something else").GetAwaiter().GetResult());

        var user = _store.FindUserAsync("admin").GetAwaiter().GetResult();
        Assert.NotNull(user);
        Assert.False(user.IsLocked);

        // What is stored is not the password: the hash and the salt are what an attacker reading
        // the file on the server would get.
        Assert.NotEqual("correct horse battery", user.PasswordHash);
        Assert.False(string.IsNullOrWhiteSpace(user.Salt));

        Assert.True(_store.VerifyPasswordAsync("admin", "correct horse battery").GetAwaiter().GetResult());
        Assert.False(_store.VerifyPasswordAsync("admin", "wrong").GetAwaiter().GetResult());
        Assert.Null(_store.FindUserAsync("nobody").GetAwaiter().GetResult());
    }

    [Fact]
    public void RepeatedFailuresLockTheAccountAndASuccessfulLoginClearsThem()
    {
        _store.CreateUserAsync("admin", "correct horse battery").GetAwaiter().GetResult();

        for (var attempt = 0; attempt < 3; attempt++)
        {
            _store.RecordFailedLoginAsync("admin", maxAttempts: 3, lockMinutes: 15).GetAwaiter().GetResult();
        }

        var locked = _store.FindUserAsync("admin").GetAwaiter().GetResult();
        Assert.NotNull(locked);
        Assert.Equal(3, locked.FailedAttempts);
        Assert.True(locked.IsLocked);
        Assert.NotNull(locked.LockedUntilUtc);

        _store.RecordSuccessfulLoginAsync("admin").GetAwaiter().GetResult();

        var cleared = _store.FindUserAsync("admin").GetAwaiter().GetResult();
        Assert.NotNull(cleared);
        Assert.Equal(0, cleared.FailedAttempts);
        Assert.False(cleared.IsLocked);
    }

    [Fact]
    public void ChangingThePasswordInvalidatesTheOldOne()
    {
        _store.CreateUserAsync("admin", "correct horse battery").GetAwaiter().GetResult();
        Assert.True(_store.VerifyPasswordAsync("admin", "correct horse battery").GetAwaiter().GetResult());

        var hash = PasswordHasher.Hash("a new password", out var salt);
        Assert.True(_store.ReplacePasswordAsync("admin", hash, salt, PasswordHasher.DefaultIterations).GetAwaiter().GetResult());

        Assert.False(_store.VerifyPasswordAsync("admin", "correct horse battery").GetAwaiter().GetResult());
        Assert.True(_store.VerifyPasswordAsync("admin", "a new password").GetAwaiter().GetResult());
    }

    [Fact]
    public void TheAuditTrailRecordsWhatAnOperatorDid()
    {
        _store.WriteAuditAsync("admin", "project-updated", "alpha").GetAwaiter().GetResult();
        _store.WriteAuditAsync("admin", "target-deleted", "alpha/api").GetAwaiter().GetResult();

        var entries = _store.ReadAuditAsync(10).GetAwaiter().GetResult();

        Assert.Equal(2, entries.Count);

        // Newest first, so the panel shows what just happened at the top.
        Assert.Equal("target-deleted", entries[0].Action);
        Assert.Equal("alpha/api", entries[0].Detail);
    }

    [Fact]
    public void ASecretIsStoredOnceAndReadBack()
    {
        Assert.Null(_store.ReadSecretAsync("admin-session-key").GetAwaiter().GetResult());

        _store.WriteSecretAsync("admin-session-key", "first").GetAwaiter().GetResult();
        _store.WriteSecretAsync("admin-session-key", "second").GetAwaiter().GetResult();

        // Written once on purpose: a restart must not invent a new signing key, or every open
        // browser is logged out and every session token in flight stops working.
        Assert.Equal("first", _store.ReadSecretAsync("admin-session-key").GetAwaiter().GetResult());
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