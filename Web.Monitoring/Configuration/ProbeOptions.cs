namespace Web.Monitoring.Configuration;

/// <summary>One probe: what to call, how often, and when to make the first call.</summary>
public sealed class ProbeOptions
{
    /// <summary>Switches the probe off without deleting the rest of its configuration.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Absolute url the probe calls. A random query string is appended at call time,
    /// so no cache between here and the target can answer with a stored copy.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>
    /// Label stored on the health rows this probe writes, so several targets can share one
    /// database. Required by a health target and ignored by the probes that do not write
    /// health rows; a target without it is skipped at startup, because rows that carry no
    /// name could not be told apart afterwards.
    /// </summary>
    public string? Target { get; set; }

    /// <summary>
    /// Sent as the <c>X-Metrics-Token</c> header on every call this probe makes. The API's
    /// <c>/metrics</c> answers 401 without it when a token is configured there
    /// (<c>Metrics__Token</c>); a <c>/health</c> endpoint never asks for one.
    /// </summary>
    public string? Token { get; set; }

    public int IntervalSeconds { get; set; } = 60;

    /// <summary>
    /// How long this probe waits before its first run. Giving the probes different values is
    /// what keeps two of them from calling the same host at the same moment: health targets
    /// in a deployment usually live on one IIS server, so their delays (and the metrics
    /// probe's) must not line up.
    /// <para>
    /// Any values work as long as <b>none is a multiple of a shorter interval</b> - two delays of
    /// 20 and 60 seconds drift back into step every minute, which is exactly the alignment
    /// this setting exists to avoid.
    /// </para>
    /// </summary>
    public int InitialDelaySeconds { get; set; }

    /// <summary>
    /// Never below five seconds. Many APIs rate limit around 120 requests per minute per IP, and a
    /// probe that ignores that budget gets answered with 429 instead of data.
    /// </summary>
    public TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(5, IntervalSeconds));

    public TimeSpan InitialDelay => TimeSpan.FromSeconds(Math.Max(0, InitialDelaySeconds));

    public bool HasUrl => !string.IsNullOrWhiteSpace(Url);

    /// <summary>True when the probe can do anything: switched on, with somewhere to call.</summary>
    public bool IsRunnable => Enabled && HasUrl;

    /// <summary>
    /// A probe that has no configuration. A loop whose project or target was deleted keeps
    /// running for one interval, finds this, parks, and says so on <c>/health</c> - rather than
    /// throwing at the url of something that no longer exists.
    /// </summary>
    public static ProbeOptions CreateDisabled() => new() { Enabled = false, Url = null, Target = null };
}
