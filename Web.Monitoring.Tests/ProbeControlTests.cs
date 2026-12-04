namespace Web.Monitoring.Tests;

/// <summary>
/// The control logic that decides when a probe waits longer, when one is considered dead, and how
/// a project is named and compared.
/// <para>
/// All of it is arithmetic on purpose. A back-off that never reaches its ceiling, or a watchdog
/// that restarts a healthy probe every minute, is a bug that only shows up in production - and
/// both are cheap to test here instead.
/// </para>
/// </summary>
public class ProbeControlTests
{
    private static readonly DateTimeOffset Now = new(2024, 6, 17, 10, 0, 0, TimeSpan.Zero);

    // ---------------------------------------------------------------- back-off

    [Fact]
    public void AProbeThatIsWorkingWaitsExactlyItsInterval()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), ProbeBackoff.NextDelay(0, TimeSpan.FromSeconds(60)));
        Assert.Equal(TimeSpan.FromSeconds(60), ProbeBackoff.NextDelay(-3, TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public void AFailingProbeWaitsLongerEachTimeAndThenStopsAtTheCeiling()
    {
        var interval = TimeSpan.FromSeconds(60);

        Assert.Equal(TimeSpan.FromSeconds(60), ProbeBackoff.NextDelay(1, interval));
        Assert.Equal(TimeSpan.FromSeconds(120), ProbeBackoff.NextDelay(2, interval));
        Assert.Equal(TimeSpan.FromSeconds(240), ProbeBackoff.NextDelay(3, interval));
        Assert.Equal(TimeSpan.FromSeconds(480), ProbeBackoff.NextDelay(4, interval));

        // Five failures is where a one-minute probe reaches the ceiling, and it stays there: a
        // target that has been down for a week is probed every fifteen minutes, not every year.
        Assert.Equal(ProbeBackoff.MaximumDelay, ProbeBackoff.NextDelay(5, interval));
        Assert.Equal(ProbeBackoff.MaximumDelay, ProbeBackoff.NextDelay(20, interval));
        Assert.Equal(ProbeBackoff.MaximumDelay, ProbeBackoff.NextDelay(1_000, interval));
    }

    [Fact]
    public void BackOffNeverMakesAProbeFasterThanItsConfiguration()
    {
        // A ceiling below the interval is the operator's choice, not a reason to poll faster.
        Assert.Equal(TimeSpan.FromMinutes(30), ProbeBackoff.NextDelay(9, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(1)));

        // Nor does a missing interval: a zero is read as a minute and still backs off, so a
        // misconfiguration cannot turn into a probe hammering its target a thousand times a second.
        Assert.Equal(ProbeBackoff.MaximumDelay, ProbeBackoff.NextDelay(5, TimeSpan.Zero));
        Assert.True(ProbeBackoff.IsBackedOff(3, TimeSpan.FromSeconds(60)));
        Assert.False(ProbeBackoff.IsBackedOff(0, TimeSpan.FromSeconds(60)));
    }

    // ---------------------------------------------------------------- watchdog

    [Fact]
    public void AProbeThatHasGoneQuietIsStaleAndOneThatJustRanIsNot()
    {
        var ran = ProbeSnapshot.NotStarted("health:alpha/api") with
        {
            State = ProbeState.Healthy,
            LastRunUtc = Now.AddMinutes(-10),
            RegisteredAtUtc = Now.AddMinutes(-60)
        };

        var interval = TimeSpan.FromSeconds(60);

        // Four minutes of silence against a sixty-second interval: the loop has stopped.
        Assert.True(ProbeWatchdog.IsStale(ran, interval, staleFactor: 4, Now));

        var fresh = ran with { LastRunUtc = Now.AddSeconds(-90) };
        Assert.False(ProbeWatchdog.IsStale(fresh, interval, staleFactor: 4, Now));
    }

    [Fact]
    public void AProbeThatHasNeverRunIsJudgedFromTheMomentItWasRegistered()
    {
        var neverRan = ProbeSnapshot.NotStarted("metric:alpha") with { RegisteredAtUtc = Now.AddMinutes(-30) };

        // A probe registered half an hour ago that has still not run has missed far more than its
        // budget, whatever the budget is: its first run is due almost immediately.
        Assert.True(ProbeWatchdog.IsStale(neverRan, TimeSpan.FromSeconds(60), staleFactor: 4, Now));

        var justRegistered = neverRan with { RegisteredAtUtc = Now };
        Assert.False(ProbeWatchdog.IsStale(justRegistered, TimeSpan.FromSeconds(60), staleFactor: 4, Now));
    }

    [Fact]
    public void AProbeThatIsSwitchedOffOrHasNothingToCallIsNeverRestarted()
    {
        var interval = TimeSpan.FromSeconds(60);

        var disabled = ProbeSnapshot.NotStarted("health:alpha/api") with
        {
            Enabled = false,
            State = ProbeState.Disabled,
            RegisteredAtUtc = Now.AddHours(-5)
        };

        var notConfigured = ProbeSnapshot.NotStarted("metric:alpha") with
        {
            State = ProbeState.NotConfigured,
            RegisteredAtUtc = Now.AddHours(-5)
        };

        // Restarting either one every poll would be noise: the probe is not dead, it is off, and
        // /health already says so.
        Assert.False(ProbeWatchdog.IsStale(disabled, interval, 4, Now));
        Assert.False(ProbeWatchdog.IsStale(notConfigured, interval, 4, Now));
    }

    [Fact]
    public void TheStalenessBudgetHasAFloorAndACeiling()
    {
        // A five-second probe with a factor of four would otherwise be judged against twenty
        // seconds, which is less than one slow response.
        var quick = ProbeSnapshot.NotStarted("health:alpha/api") with { State = ProbeState.Healthy };
        Assert.Equal(TimeSpan.FromSeconds(30), ProbeWatchdog.Budget(quick, TimeSpan.FromSeconds(5), 4));

        // And a huge interval cannot ask for an overdue TimeSpan.
        var huge = ProbeSnapshot.NotStarted("metric:alpha") with { State = ProbeState.Healthy };
        var ceiling = ProbeWatchdog.Budget(huge, TimeSpan.FromDays(365), 100);
        Assert.True(ceiling > TimeSpan.Zero);
        Assert.True(ceiling < TimeSpan.MaxValue);
    }

    [Fact]
    public void TheWatchdogFindsEveryStaleProbeAndLeavesTheRestAlone()
    {
        var healthy = ProbeSnapshot.NotStarted("a") with { State = ProbeState.Healthy, LastRunUtc = Now.AddSeconds(-10) };
        var dead = ProbeSnapshot.NotStarted("b") with { State = ProbeState.Healthy, LastRunUtc = Now.AddHours(-2) };

        var stale = ProbeWatchdog.StaleProbes(
            new[] { healthy, dead },
            _ => TimeSpan.FromSeconds(60),
            staleFactor: 4,
            Now);

        Assert.Equal(new[] { "b" }, stale.ToArray());
    }

    [Fact]
    public void AProbeThatIsBackingOffIsNotRestartedForWaiting()
    {
        var interval = TimeSpan.FromSeconds(60);

        // Three failed runs: the probe is waiting four minutes before its next attempt, which is
        // what back-off is for. Four minutes of silence against a sixty-second interval and a
        // factor of four is exactly the configured budget, so the watchdog used to restart it
        // there - and a restart forgets the failure count, so the ladder started again at the top
        // and the target was asked every sixty seconds forever.
        var backingOff = ProbeSnapshot.NotStarted("health:alpha/api") with
        {
            State = ProbeState.Failing,
            ConsecutiveFailures = 3,
            LastRunUtc = Now.AddSeconds(-200),
            RegisteredAtUtc = Now.AddMinutes(-30)
        };

        Assert.False(ProbeWatchdog.IsStale(backingOff, interval, staleFactor: 4, Now));

        // What is being judged is the promise, not the interval. Three hundred seconds of silence
        // is past the four minutes it promised, so the loop has stopped and is restarted as before.
        var gone = backingOff with { LastRunUtc = Now.AddSeconds(-400) };
        Assert.True(ProbeWatchdog.IsStale(gone, interval, staleFactor: 4, Now));
    }

    [Fact]
    public void AProbeToldToStartLateIsNotRestartedBeforeItsFirstRun()
    {
        var interval = TimeSpan.FromSeconds(60);
        var startDelay = TimeSpan.FromMinutes(10);

        // Registered nine minutes ago with a ten-minute start delay: its first run is due in a
        // minute. Restarting it now cancels the wait and starts the minute again, so the probe
        // would never run at all - a watchdog that guarantees its own probe stays dead.
        var waiting = ProbeSnapshot.NotStarted("metric:alpha") with { RegisteredAtUtc = Now.AddMinutes(-9) };
        Assert.False(ProbeWatchdog.IsStale(waiting, interval, staleFactor: 4, Now, startDelay));

        // Due, and not yet overdue.
        Assert.False(ProbeWatchdog.IsStale(
            waiting with { RegisteredAtUtc = Now.AddMinutes(-10) }, interval, staleFactor: 4, Now, startDelay));

        // Five minutes past due: the delay explains the silence no longer.
        Assert.True(ProbeWatchdog.IsStale(
            waiting with { RegisteredAtUtc = Now.AddMinutes(-15) }, interval, staleFactor: 4, Now, startDelay));
    }

    [Fact]
    public void AProbeThatHasNeverFailedIsJudgedByTheConfiguredBudgetAlone()
    {
        // The other half of the change: a probe with nothing wrong with it must not get a longer
        // leash, or the watchdog stops being a watchdog for exactly the probes it exists for.
        var healthy = ProbeSnapshot.NotStarted("health:alpha/api") with
        {
            State = ProbeState.Healthy,
            LastRunUtc = Now.AddMinutes(-10),
            RegisteredAtUtc = Now.AddHours(-1)
        };

        Assert.Equal(TimeSpan.FromSeconds(240), ProbeWatchdog.Budget(healthy, TimeSpan.FromSeconds(60), 4));
        Assert.True(ProbeWatchdog.IsStale(healthy, TimeSpan.FromSeconds(60), staleFactor: 4, Now));
    }

    // ---------------------------------------------------------------- project identity

    [Theory]
    [InlineData("Server=localhost;Database=acme_api;Trusted_Connection=True", "acme_api")]
    [InlineData("Data Source=db.example;Initial Catalog=landing;", "landing")]
    [InlineData("Server=localhost", "default")]
    [InlineData("", "default")]
    [InlineData(null, "default")]
    public void AProjectIsNamedAfterTheDatabaseItWritesTo(string? connectionString, string expected)
    {
        // A name an operator recognises is worth more than a generated one, and the database name
        // is already in the connection string.
        Assert.Equal(expected, ProjectConfig.NameFromConnectionString(connectionString));
    }

    [Fact]
    public void ChangingAProbeDoesNotRebuildTheStorageEngineButChangingRetentionDoes()
    {
        var project = new ProjectConfig
        {
            Name = "alpha",
            ConnectionString = "Server=localhost;Database=alpha;",
            MetricProbe = new ProbeOptions { Url = "https://alpha/metrics", IntervalSeconds = 60 }
        };

        var before = project.StorageFingerprint;

        // An interval is read by the probe on every run, so it must not tear down the maintenance
        // loops that are mid-pass.
        project.MetricProbe.IntervalSeconds = 15;
        project.MetricProbe.Url = "https://other/metrics";
        Assert.Equal(before, project.StorageFingerprint);

        // A threshold or a retention window does change what the loops do, so those rebuild them.
        project.Capacity.TrimPercent = 80;
        Assert.NotEqual(before, project.StorageFingerprint);

        var withRetention = project.StorageFingerprint;
        project.Retention.MinimumRawMinutes = 60;
        Assert.NotEqual(withRetention, project.StorageFingerprint);
    }

    [Fact]
    public void TwoProjectsCanHaveAHealthTargetWithTheSameName()
    {
        // Their rows live in different databases, so the name only has to be unique within a
        // project - but the probe keys have to be unique across all of them, or one project's
        // loop would be started under the other's name.
        Assert.Equal("health:alpha/api", ProjectConfig.HealthProbeKey("alpha", "api"));
        Assert.Equal("health:beta/api", ProjectConfig.HealthProbeKey("beta", "api"));
        Assert.Equal("metric:alpha", ProjectConfig.MetricProbeKey("alpha"));

        Assert.NotEqual(
            ProjectConfig.HealthProbeKey("alpha", "api"),
            ProjectConfig.HealthProbeKey("beta", "api"));
    }

    // ---------------------------------------------------------------- stored settings

    [Fact]
    public void ASettingsDocumentWrittenByAnOlderBuildStillLoads()
    {
        // The configuration database outlives the code that wrote to it. A document that knows
        // about three of ten settings has to load with the other seven at their defaults, or an
        // upgrade would silently reset everything the operator had tuned.
        const string partial = "{\"trimPercent\": 80, \"pollMinutes\": 2}";

        var capacity = ConfigJson.ReadOrNew<CapacityOptions>(partial);

        Assert.Equal(80, capacity.TrimPercent);
        Assert.Equal(2, capacity.PollMinutes);
        Assert.Equal(75, capacity.CompactEarlyPercent);
        Assert.True(capacity.Enabled);
        Assert.Null(capacity.MaxDatabaseSizeMb);
    }

    [Fact]
    public void ARuleChainSurvivesTheRoundTripInOrder()
    {
        var options = new RetentionOptions();
        options.Rules.Add(new RetentionRule
        {
            Name = "business",
            Pattern = "*_business_*",
            RawRetentionMinutes = 2880,
            Levels = { new RollupLevel(5, 14), new RollupLevel(60, 90), new RollupLevel(1440, 365) }
        });

        var loaded = ConfigJson.ReadOrNew<RetentionOptions>(ConfigJson.Write(options));

        // Order is precedence: the first rule that matches a metric owns it, so a chain that came
        // back reordered would change which rule deletes what.
        var rule = Assert.Single(loaded.Rules);
        Assert.Equal(new[] { 5, 60, 1440 }, rule.Levels.Select(level => level.BucketMinutes).ToArray());
        Assert.Equal(new[] { 14, 90, 365 }, rule.Levels.Select(level => level.RetentionDays).ToArray());

        // One configured rule replaces the built-in defaults rather than sitting on top of them:
        // a rule appended to a list of nine stale ones would silently never fire for the names it
        // was written for.
        Assert.Same(loaded.Rules, loaded.EffectiveRules);
    }

    [Fact]
    public void AnEmptyRulesListMeansTheBuiltInDefaultsAreStillInForce()
    {
        // Stored as an empty list rather than as a copy of the defaults, so that changing the
        // defaults in code reaches an installation that never configured any.
        var options = ConfigJson.ReadOrNew<RetentionOptions>("{\"rules\":[]}");

        Assert.Empty(options.Rules);
        Assert.NotEmpty(options.EffectiveRules);
        Assert.Contains(options.EffectiveRules, rule => rule.IsCatchAll);
    }

    [Fact]
    public void CorruptSettingsAreReportedRatherThanSilentlyReplaced()
    {
        // Falling back to defaults without saying so looks exactly like an operator's edit having
        // been ignored, which is the worst possible response to an edit.
        Assert.True(ConfigJson.IsUnreadable<CapacityOptions>("{not json"));
        Assert.False(ConfigJson.IsUnreadable<CapacityOptions>("{\"trimPercent\":80}"));
        Assert.False(ConfigJson.IsUnreadable<CapacityOptions>(null));
    }

    /// <summary>
    /// A probe is not sent through the machine's proxy unless someone asks for that.
    /// </summary>
    /// <remarks>
    /// .NET's HTTP stack uses the system proxy by default, so with a VPN running the monitor's own
    /// <c>/health</c> is asked of the proxy - which cannot answer for a <c>localhost</c> that only
    /// exists on the machine running the monitor. The request hangs until it times out, and a
    /// healthy monitor reports itself unhealthy. That happened, and turning the VPN off made the
    /// symptom disappear, which is how it was traced.
    /// <para>
    /// The default is the whole fix, so it is what is asserted here. What this does not cover is the
    /// wiring in <c>Program.cs</c> that reads the setting into the handler: that needs a running
    /// host, and a test that rebuilt the registration would be testing its own copy of it.
    /// </para>
    /// </remarks>
    [Fact]
    public void AProbeDoesNotGoThroughTheMachinesProxyUnlessAskedTo()
    {
        Assert.False(new HostSettings().ProbeUseSystemProxy);

        // And it is a setting, not a constant: an operator behind a proxy that a target genuinely
        // needs has a way to say so without editing code.
        Assert.True(new HostSettings { ProbeUseSystemProxy = true }.ProbeUseSystemProxy);
    }
}