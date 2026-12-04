namespace Web.Monitoring.Services;

/// <summary>
/// How long a probe waits before its next attempt, given how many it has failed in a row.
/// <para>
/// A target that is down is answered at the configured interval forever, which is both wasteful
/// and, at scale, rude: three monitors probing one host that has just gone over its limit keep
/// it there. Backing off turns "every 60 seconds, indefinitely" into "every 60 seconds, then
/// every 2 minutes, then every 8, then every 15 and no faster" - the outage is still noticed
/// within one interval, and a long one stops costing the target anything.
/// </para>
/// <para>
/// Deterministic, with no jitter, on purpose. There is one monitor per host, so there is no
/// herd of clients to desynchronise, and a delay that can be worked out by hand is a delay an
/// operator can predict when reading a log at three in the morning.
/// </para>
/// </summary>
public static class ProbeBackoff
{
    /// <summary>The longest a probe ever waits, whatever the failure count.</summary>
    public static readonly TimeSpan MaximumDelay = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How far the multiplier is allowed to grow before the ceiling takes over. Eight means a
    /// one-minute probe reaches its fifteen-minute ceiling after five failures rather than after
    /// fifty, and a one-hour probe still gets to double six times before it is capped.
    /// </summary>
    private const int MaximumExponent = 8;

    /// <summary>
    /// The delay after <paramref name="consecutiveFailures"/> failures. Never shorter than the
    /// configured interval: back-off slows a failing probe down, it never speeds a healthy one up.
    /// </summary>
    public static TimeSpan NextDelay(int consecutiveFailures, TimeSpan interval) =>
        NextDelay(consecutiveFailures, interval, MaximumDelay);

    public static TimeSpan NextDelay(int consecutiveFailures, TimeSpan interval, TimeSpan maximum)
    {
        var configured = interval <= TimeSpan.Zero ? TimeSpan.FromSeconds(60) : interval;

        if (consecutiveFailures <= 0)
        {
            return configured;
        }

        var ceiling = maximum <= TimeSpan.Zero ? MaximumDelay : maximum;
        if (ceiling < configured)
        {
            // A configured interval longer than the ceiling is the operator's choice, not a bug.
            return configured;
        }

        var exponent = Math.Min(consecutiveFailures, MaximumExponent);
        var seconds = Math.Min(ceiling.TotalSeconds, configured.TotalSeconds * Math.Pow(2, exponent - 1));

        return TimeSpan.FromSeconds(Math.Max(configured.TotalSeconds, seconds));
    }

    /// <summary>
    /// How many failures it takes to reach the ceiling. Reported so the admin panel can say
    /// "backing off" instead of leaving an operator to wonder why the probe looks idle.
    /// </summary>
    public static bool IsBackedOff(int consecutiveFailures, TimeSpan interval) =>
        consecutiveFailures > 0 && NextDelay(consecutiveFailures, interval) > interval;
}