namespace Web.Monitoring.Services;

/// <summary>
/// The one question the watchdog asks, as pure arithmetic: has this probe stopped reporting?
/// <para>
/// Split out from the loop that asks it because the answer is the part that can be wrong in a
/// way that matters. A watchdog that is too keen restarts healthy probes and turns one slow
/// target into a host that never settles; one that is too slack lets a dead probe sit there
/// reporting nothing, which is the failure this whole component exists to prevent. Both are
/// arithmetic, so both are testable without a host, a database or a clock.
/// </para>
/// </summary>
public static class ProbeWatchdog
{
    /// <summary>
    /// True when the probe should be considered dead and restarted.
    /// <para>
    /// A probe that has never run is judged from the moment it was registered, with its own
    /// budget - which folds the start delay into that budget rather than modelling it separately,
    /// so a probe whose first run is due at the end of a ten-minute delay is not killed for being
    /// on time.
    /// </para>
    /// <para>
    /// <paramref name="initialDelay"/> is optional and usually worth passing: the watchdog reads
    /// the configuration, and a probe told to start in ten minutes is not stale in the first ten.
    /// </para>
    /// </summary>
    public static bool IsStale(
        ProbeSnapshot probe,
        TimeSpan interval,
        int staleFactor,
        DateTimeOffset nowUtc,
        TimeSpan initialDelay = default)
    {
        ArgumentNullException.ThrowIfNull(probe);

        // Switched off, or nothing to call: not stale, just not running. The probe says so on
        // /health already, and restarting it every poll would be noise.
        if (!probe.Enabled || probe.State == ProbeState.Disabled || probe.State == ProbeState.NotConfigured)
        {
            return false;
        }

        var budget = Budget(probe, interval, staleFactor, initialDelay);

        if (probe.LastRunUtc is { } lastRun)
        {
            return nowUtc - lastRun > budget;
        }

        return nowUtc - probe.RegisteredAtUtc > budget;
    }

    /// <summary>
    /// The budget that applies to this particular probe: the configured one, unless the probe has
    /// already said it will be quiet for longer.
    /// <para>
    /// A probe that is failing is not silent. Every attempt is recorded, and then it waits longer
    /// than its interval before trying again (<see cref="ProbeBackoff"/>). Judging that wait
    /// against the configured budget restarts a probe that is doing exactly what it was told -
    /// and a restart forgets the failure count along with everything else about the run, so the
    /// ladder starts again at the top and the target is asked at the configured interval forever.
    /// That is the behaviour back-off exists to prevent, arriving through the component meant to
    /// protect the host from it.
    /// </para>
    /// <para>
    /// A probe that has truly died is still found: it stops recording attempts, so its silence
    /// keeps growing past whatever it last promised, and the budget it is held to is at most the
    /// back-off ceiling plus a quarter of it.
    /// </para>
    /// </summary>
    /// <param name="probe">What the probe last reported, including how many runs it has failed.</param>
    /// <param name="interval">The configured interval between runs.</param>
    /// <param name="staleFactor">How many intervals of silence are allowed.</param>
    /// <param name="initialDelay">How long the probe waits before its first run, if it was told to.</param>
    public static TimeSpan Budget(
        ProbeSnapshot probe,
        TimeSpan interval,
        int staleFactor,
        TimeSpan initialDelay = default)
    {
        ArgumentNullException.ThrowIfNull(probe);

        var budget = ConfiguredBudget(interval, staleFactor);

        budget = LongerWithGrace(budget, ProbeBackoff.NextDelay(probe.ConsecutiveFailures, interval));

        // The same reasoning for a probe told to start late: its first run is due after that
        // delay, and a watchdog that restarts it before then keeps it from ever running at all.
        return LongerWithGrace(budget, initialDelay);
    }

    /// <summary>
    /// The longer of the two, plus a quarter of it when the longer one grew the budget. The grace
    /// is what stops a poll that lands a moment after the probe's promised next attempt from being
    /// read as a verdict that the probe has died.
    /// </summary>
    private static TimeSpan LongerWithGrace(TimeSpan budget, TimeSpan candidate) =>
        candidate <= budget ? budget : candidate + TimeSpan.FromTicks(candidate.Ticks / 4);

    /// <summary>
    /// How long a probe may stay silent before it counts as dead, before its own schedule is
    /// taken into account.
    /// <para>
    /// Not public on purpose: a budget that knows only the interval is the one that restarts a
    /// probe for backing off, and a caller that can ask for it can ask for the wrong one.
    /// </para>
    /// </summary>
    private static TimeSpan ConfiguredBudget(TimeSpan interval, int staleFactor)
    {
        var safeInterval = interval <= TimeSpan.Zero ? TimeSpan.FromSeconds(60) : interval;
        var factor = Math.Max(2, staleFactor);

        // Clamped so a huge interval with a huge factor cannot ask for an overdue TimeSpan, and
        // so a five-second probe with a factor of four is not judged against four seconds.
        var budget = TimeSpan.FromTicks(Math.Min(safeInterval.Ticks * factor, TimeSpan.MaxValue.Ticks / 4));

        return budget < TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : budget;
    }

    /// <summary>How many probes are stale right now, for the log line and for the tests.</summary>
    public static IReadOnlyList<string> StaleProbes(
        IReadOnlyList<ProbeSnapshot> probes,
        Func<string, TimeSpan> intervalOf,
        int staleFactor,
        DateTimeOffset nowUtc)
    {
        var stale = new List<string>();

        foreach (var probe in probes)
        {
            if (IsStale(probe, intervalOf(probe.Name), staleFactor, nowUtc))
            {
                stale.Add(probe.Name);
            }
        }

        return stale;
    }
}