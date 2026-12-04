namespace Web.Monitoring.Configuration;

/// <summary>
/// The settings that belong to the monitor itself rather than to any one monitored project:
/// how it probes itself, how often it re-reads its configuration, how it locks out a failed
/// login, and how long an admin session lasts.
/// <para>
/// It lives in the configuration database like everything else an operator changes, so none of
/// it needs a restart. That includes the interval of the probe that watches this host, which is
/// the one setting you most want to be able to turn while something is already on fire.
/// </para>
/// </summary>
public sealed class HostSettings
{
    /// <summary>The key these settings are stored under in the configuration database.</summary>
    public const string StorageKey = "host";

    /// <summary>
    /// Probe 1: this host's own <c>/health</c>. Nothing is written to any database, so it is
    /// the one probe that still answers when every monitored database is full.
    /// </summary>
    public ProbeOptions SelfHealth { get; set; } = new()
    {
        Enabled = true,
        Url = "http://localhost:5214/health",
        IntervalSeconds = 60,
        InitialDelaySeconds = 10,
        Target = "self"
    };

    /// <summary>How long a single request may take before it counts as a failed run.</summary>
    public int HttpTimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// Whether a probe's request is allowed to go through the machine's proxy settings.
    /// <para>
    /// Off, and that default matters more than it looks. A VPN or a corporate client sets a
    /// system proxy, .NET's HTTP stack honours it by default, and then the monitor's own
    /// <c>/health</c> is asked of the proxy instead of of this process - which cannot answer for
    /// a <c>localhost</c> that only exists on the machine running the monitor. The request hangs
    /// until it times out, and a perfectly healthy monitor reports itself unhealthy.
    /// </para>
    /// <para>
    /// The same applies to a monitored target: routing a health check through software that has
    /// nothing to do with the target means the verdict depends on the desktop. Turn this on only
    /// where a probe genuinely cannot reach its target except through a proxy.
    /// </para>
    /// </summary>
    public bool ProbeUseSystemProxy { get; set; }

    /// <summary>Failed runs in a row before <c>/health</c> answers 503 instead of 200.</summary>
    public int UnhealthyAfterConsecutiveFailures { get; set; } = 3;

    /// <summary>
    /// How often the configuration database is re-read for a new revision number. Cheap - one
    /// <c>SELECT</c> of one integer - and it is what makes an edit made in the admin panel
    /// reach the running probes without a restart.
    /// </summary>
    public int ConfigPollSeconds { get; set; } = 20;

    /// <summary>
    /// How often the watchdog checks that every probe is still running. A probe that has not
    /// reported for several of its own intervals has stopped, and a monitor with a silently
    /// stopped probe is worse than no monitor at all.
    /// </summary>
    public int WatchdogPollSeconds { get; set; } = 60;

    /// <summary>
    /// How many of a probe's own intervals may pass without a run before the watchdog calls it
    /// stale. Four, because one missed run is a slow target and four is a loop that has died.
    /// </summary>
    public int WatchdogStaleFactor { get; set; } = 4;

    /// <summary>Whether the admin panel is served at all. Off means no route, not a locked door.</summary>
    public bool AdminEnabled { get; set; } = true;

    /// <summary>How long an admin session stays valid, in hours.</summary>
    public int SessionHours { get; set; } = 12;

    /// <summary>Failed logins for one username before it is locked for <see cref="LoginLockMinutes"/>.</summary>
    public int LoginMaxAttempts { get; set; } = 5;

    /// <summary>How long a username stays locked after <see cref="LoginMaxAttempts"/> failures.</summary>
    public int LoginLockMinutes { get; set; } = 15;

    /// <summary>Failed logins from one address before it is refused outright, whatever the username.</summary>
    public int LoginMaxAttemptsPerAddress { get; set; } = 25;

    public TimeSpan HttpTimeout => TimeSpan.FromSeconds(Math.Clamp(HttpTimeoutSeconds, 1, 300));

    public int FailureThreshold => Math.Max(1, UnhealthyAfterConsecutiveFailures);

    public TimeSpan ConfigPollInterval => TimeSpan.FromSeconds(Math.Clamp(ConfigPollSeconds, 2, 3600));

    public TimeSpan WatchdogPollInterval => TimeSpan.FromSeconds(Math.Clamp(WatchdogPollSeconds, 10, 86_400));

    public int EffectiveStaleFactor => Math.Clamp(WatchdogStaleFactor, 2, 100);

    public TimeSpan SessionLifetime => TimeSpan.FromHours(Math.Clamp(SessionHours, 1, 720));

    public int EffectiveLoginMaxAttempts => Math.Clamp(LoginMaxAttempts, 1, 100);

    public int EffectiveLoginLockMinutes => Math.Clamp(LoginLockMinutes, 1, 1440);

    public int EffectiveLoginMaxAttemptsPerAddress => Math.Clamp(LoginMaxAttemptsPerAddress, 1, 10_000);

    /// <summary>A copy, so a caller cannot hand the registry an object it then mutates.</summary>
    public HostSettings Clone() => (HostSettings)MemberwiseClone();
}