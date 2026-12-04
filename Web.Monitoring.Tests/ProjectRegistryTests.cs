using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Web.Monitoring.Tests;

/// <summary>
/// The read model the running loops use, and the seam that makes "an edit takes effect without a
/// restart" true: a write to the configuration database has to reach a registry that is already
/// being read, and a configuration database that cannot be opened has to leave the host working.
/// </summary>
public sealed class ProjectRegistryTests : IDisposable
{
    private readonly string _path;
    private readonly ConfigStore _store;

    public ProjectRegistryTests()
    {
        _path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "monitoring-registry-" + Guid.NewGuid().ToString("N") + ".db");

        _store = new ConfigStore(_path, NullLogger<ConfigStore>.Instance);
    }

    public void Dispose()
    {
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

    private ProjectRegistry Registry() => new(
        _store,
        Options.Create(Bootstrap()),
        Options.Create(new StorageOptions()),
        Options.Create(new CapacityOptions()),
        Options.Create(new CompactionOptions()),
        Options.Create(new RetentionOptions()),
        NullLogger<ProjectRegistry>.Instance);

    [Fact]
    public async Task TheFirstRunSeedsTheDatabaseFromAppsettings()
    {
        var registry = Registry();
        await registry.InitialiseAsync();

        Assert.True(registry.UsingConfigDatabase);

        // One project, named after the database in the connection string rather than after the
        // word "default": a name an operator recognises is worth more than a generated one.
        var project = Assert.Single(registry.Projects);
        Assert.Equal("monitoring", project.Name);
        Assert.Equal("https://alpha.example/metrics", project.MetricProbe.Url);
        Assert.Equal(new[] { "api", "panel" }, project.HealthTargets.Select(target => target.Target).ToArray());
    }

    [Fact]
    public async Task AProbeWithNoUrlSeedsOffRatherThanUnhealthy()
    {
        // appsettings.json carries no probe configuration any more, so on a first run the
        // metrics scrape arrives here as a connection string and nothing else. Seeding it
        // switched on would put an enabled probe with nowhere to call on /health, and /health
        // reports that as a misconfiguration - the right verdict for an operator's mistake and
        // the wrong one for a file that has not been filled in yet. A monitor that starts up
        // Unhealthy over an empty section is one nobody believes any more.
        var registry = new ProjectRegistry(
            _store,
            Options.Create(new MonitoringOptions
            {
                ConnectionString = "Server=localhost,1433;Database=monitoring;Trusted_Connection=True;TrustServerCertificate=True",
                SelfHealth = new ProbeOptions { Url = "http://localhost:5214/health" }
            }),
            Options.Create(new StorageOptions()),
            Options.Create(new CapacityOptions()),
            Options.Create(new CompactionOptions()),
            Options.Create(new RetentionOptions()),
            NullLogger<ProjectRegistry>.Instance);

        await registry.InitialiseAsync();

        var project = Assert.Single(registry.Projects);

        Assert.False(project.MetricProbe.Enabled);
        Assert.False(project.MetricProbe.IsRunnable);
        Assert.Empty(project.HealthTargets);

        // Everything else about it is kept, so typing a url into the panel is the only edit
        // needed to bring the scrape up.
        Assert.Equal(60, project.MetricProbe.IntervalSeconds);

        // And the probe that does have a url is untouched by any of this.
        Assert.True(registry.Host.SelfHealth.Enabled);
        Assert.Equal("http://localhost:5214/health", registry.Host.SelfHealth.Url);
    }

    [Fact]
    public async Task AnEditMadeInTheStoreReachesTheRegistryWithoutARestart()
    {
        var registry = Registry();
        await registry.InitialiseAsync();

        var before = registry.Version;
        await registry.RefreshAsync();
        Assert.Equal(before, registry.Version);

        await _store.UpsertProjectAsync(new ProjectConfig
        {
            Name = "beta",
            ConnectionString = "Server=localhost;Database=beta;",
            MetricProbe = new ProbeOptions { Url = "https://beta.example/metrics", IntervalSeconds = 30 }
        });

        await registry.RefreshAsync();

        Assert.NotEqual(before, registry.Version);
        Assert.NotNull(registry.Find("beta"));
        Assert.Equal(2, registry.Projects.Count);
    }

    [Fact]
    public async Task AProbeIntervalChangedInTheStoreIsReadOnTheNextRefresh()
    {
        var registry = Registry();
        await registry.InitialiseAsync();

        Assert.Equal(60, registry.Projects[0].MetricProbe.IntervalSeconds);

        var project = registry.Projects[0];
        project.MetricProbe.IntervalSeconds = 15;
        await _store.UpsertProjectAsync(project);
        await registry.RefreshAsync();

        // The probe reads its options on every run, so this is the number the next scrape waits.
        Assert.Equal(15, registry.Projects[0].MetricProbe.IntervalSeconds);
    }

    [Fact]
    public async Task AnUnavailableStoreLeavesTheHostRunningFromAppsettings()
    {
        var blocker = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "monitoring-blocker-" + Guid.NewGuid().ToString("N"));
        System.IO.File.WriteAllText(blocker, "not a directory");

        try
        {
            var store = new ConfigStore(
                System.IO.Path.Combine(blocker, "nested", "config.db"),
                NullLogger<ConfigStore>.Instance);

            var registry = new ProjectRegistry(
                store,
                Options.Create(Bootstrap()),
                Options.Create(new StorageOptions()),
                Options.Create(new CapacityOptions()),
                Options.Create(new CompactionOptions()),
                Options.Create(new RetentionOptions()),
                NullLogger<ProjectRegistry>.Instance);

            await registry.InitialiseAsync();

            // Degraded but alive: the probes still know what to watch, and nothing throws.
            Assert.False(registry.UsingConfigDatabase);
            Assert.Equal("monitoring", Assert.Single(registry.Projects).Name);
            Assert.Single(registry.DesiredProbes(), probe => probe.Key == "metric:monitoring");
        }
        finally
        {
            System.IO.File.Delete(blocker);
        }
    }

    [Fact]
    public async Task DesiredProbesAreNamedSoTwoProjectsCanHaveTheSameTarget()
    {
        var registry = Registry();
        await registry.InitialiseAsync();

        await _store.UpsertProjectAsync(new ProjectConfig
        {
            Name = "beta",
            ConnectionString = "Server=localhost;Database=beta;",
            MetricProbe = new ProbeOptions { Url = "https://beta.example/metrics" },
            HealthTargets = { new ProbeOptions { Target = "api", Url = "https://beta.example/health" } }
        });

        await registry.RefreshAsync();

        var keys = registry.DesiredProbes().Select(probe => probe.Key).ToArray();

        // Both projects have a target called "api", and their loops must be different instances:
        // the key carries the project, so neither stops the other.
        Assert.Equivalent(
            new[]
            {
                "metric:monitoring", "health:monitoring/api", "health:monitoring/panel",
                "metric:beta", "health:beta/api"
            },
            keys);
    }

    [Fact]
    public async Task ATargetThatCannotRunIsStillListedSoHealthCanExplainIt()
    {
        var registry = Registry();
        await registry.InitialiseAsync();

        // A target with no url is a misconfiguration, not an absence: /health has to be able to
        // say "this is enabled and has nowhere to call", which only works if it is still listed.
        await _store.UpsertHealthTargetAsync("monitoring", new ProbeOptions { Target = "broken", Enabled = true });
        await registry.RefreshAsync();

        var probe = Assert.Single(registry.DesiredProbes(), candidate => candidate.Key == "health:monitoring/broken");

        Assert.False(probe.IsRunnable);
        Assert.True(probe.WritesHealthRow);
    }

    [Fact]
    public async Task OnlyProjectsWithADatabaseAreGivenAStorageEngine()
    {
        var registry = Registry();
        await registry.InitialiseAsync();

        await _store.UpsertProjectAsync(new ProjectConfig
        {
            Name = "not-ready",
            ConnectionString = "   ",
            MetricProbe = new ProbeOptions { Url = "https://x.example/metrics" }
        });

        await registry.RefreshAsync();

        Assert.DoesNotContain("not-ready", registry.ActiveProjects.Select(project => project.Name).ToArray());
        Assert.Contains("monitoring", registry.ActiveProjects.Select(project => project.Name).ToArray());
    }

    [Fact]
    public async Task ADisabledProjectStopsBeingAskedForProbes()
    {
        var registry = Registry();
        await registry.InitialiseAsync();

        var project = registry.Projects[0];
        project.Enabled = false;
        await _store.UpsertProjectAsync(project);
        await registry.RefreshAsync();

        // Still listed, so /health can say it is switched off rather than pretending it does not
        // exist - but no probe is started for it.
        Assert.NotNull(registry.Find("monitoring"));
        Assert.Empty(registry.ActiveProjects);
    }

    [Fact]
    public async Task AWriteIsVisibleToTheReadThatFollowsItWithoutWaitingForAPoll()
    {
        var registry = Registry();
        await registry.InitialiseAsync();

        // This is what the panel does: write, then read the state again in the same breath. Before
        // the write path asked for a reload, that second read answered with the snapshot the page
        // had already been drawn from, and the new project was invisible until something else
        // happened to trigger a poll - which, on a page that never polls again, was never.
        await _store.UpsertProjectAsync(new ProjectConfig
        {
            Name = "beta",
            ConnectionString = "Server=localhost;Database=beta;",
            MetricProbe = new ProbeOptions { Url = "https://beta.example/metrics" }
        });

        await registry.RefreshNowAsync();

        Assert.NotNull(registry.Find("beta"));
        Assert.Equal(2, registry.Projects.Count);

        // And the revision it settled on is the one in the database, so the supervisor's own poll
        // does not reload the same configuration a second time.
        Assert.Equal(await _store.ReadVersionAsync(), registry.Version);
    }

    [Fact]
    public async Task DeletingTheLastProjectIsNotUndoneByAppsettings()
    {
        var registry = Registry();
        await registry.InitialiseAsync();

        var only = Assert.Single(registry.Projects);
        await _store.DeleteProjectAsync(only.Name);
        await registry.RefreshNowAsync();

        // The database is the source of truth. An operator who emptied it emptied it: nothing is
        // watched, /health says why, and the deletion stands. Restoring appsettings here reads
        // exactly like a delete that did nothing - which is what made it look like the panel was
        // lying about every change.
        Assert.Empty(registry.Projects);
        Assert.Empty(registry.DesiredProbes());
        Assert.True(registry.UsingConfigDatabase);

        // Adding one back is all it takes to be watching again.
        await _store.UpsertProjectAsync(new ProjectConfig
        {
            Name = "gamma",
            ConnectionString = "Server=localhost;Database=gamma;",
            MetricProbe = new ProbeOptions { Url = "https://gamma.example/metrics" }
        });
        await registry.RefreshNowAsync();

        Assert.Equal(new[] { "gamma" }, registry.Projects.Select(project => project.Name).ToArray());
    }

    [Fact]
    public async Task RestartingAfterTheLastProjectWasDeletedDoesNotBringItBack()
    {
        var registry = Registry();
        await registry.InitialiseAsync();

        var only = Assert.Single(registry.Projects);
        await _store.DeleteProjectAsync(only.Name);

        // A start-up reads the same database again. If "has never been seeded" were answered by an
        // empty project list, the seed would run here and the deleted project would be back - a
        // deletion that cannot be made to stick, however many times it is tried.
        var restarted = Registry();
        await restarted.InitialiseAsync();

        Assert.Empty(restarted.Projects);
        Assert.True(restarted.UsingConfigDatabase);
    }

    private static MonitoringOptions Bootstrap() => new()
    {
        ConnectionString = "Server=localhost,1433;Database=monitoring;Trusted_Connection=True;TrustServerCertificate=True",
        ApiMetrics = new ProbeOptions { Url = "https://alpha.example/metrics", IntervalSeconds = 60 },
        HealthTargets =
        {
            new ProbeOptions { Target = "api", Url = "https://alpha.example/health", IntervalSeconds = 60 },
            new ProbeOptions { Target = "panel", Url = "https://alpha.example/panel/health", IntervalSeconds = 60, InitialDelaySeconds = 20 }
        }
    };
}