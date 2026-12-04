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
    /// budget - which folds the start delay into that budget rather than modelling it separately.
    /// The factor is at least two, so a probe whose first run is due exactly at the end of its
    /// initial delay is not killed for being on time.
    /// </para>
    /// </summary>
    public static bool IsStale(ProbeSnapshot probe, TimeSpan interval, int staleFactor, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(probe);

        // Switched off, or nothing to call: not stale, just not running. The probe says so on
        // /health already, and restarting it every poll would be noise.
        if (!probe.Enabled || probe.State == ProbeState.Disabled || probe.State == ProbeState.NotConfigured)
        {
            return false;
        }

        var budget = Budget(interval, staleFactor);

        if (probe.LastRunUtc is { } lastRun)
        {
            return nowUtc - lastRun > budget;
        }

        return nowUtc - probe.RegisteredAtUtc > budget;
    }

    /// <summary>How long a probe may stay silent before it counts as dead.</summary>
    public static TimeSpan Budget(TimeSpan interval, int staleFactor)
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