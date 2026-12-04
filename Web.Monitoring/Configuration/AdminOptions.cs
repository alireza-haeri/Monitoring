namespace Web.Monitoring.Configuration;

/// <summary>
/// The admin panel's own configuration: whether it is served at all, and where the first account
/// comes from.
/// <para>
/// The password is read here only to create the account on first run, and it is meant to arrive
/// from the environment (<c>Monitoring__Admin__Password</c>) or user secrets rather than from a
/// file in the repository. When it does not arrive, a random one is generated and written to the
/// log once - a monitor that ships with a default password is a monitor that is already broken,
/// and this repository is public.
/// </para>
/// </summary>
public sealed class AdminOptions
{
    public const string SectionName = "Monitoring:Admin";

    /// <summary>Off means the routes are not registered at all, not merely locked.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The account created on first run.</summary>
    public string Username { get; set; } = "admin";

    /// <summary>
    /// The first password, if one is configured. Never committed: set it with the environment
    /// variable <c>Monitoring__Admin__Password</c>, or leave it empty and read the generated one
    /// out of the log at start-up.
    /// </summary>
    public string? Password { get; set; }

    /// <summary>How many recent audit entries the panel shows.</summary>
    public int AuditEntries { get; set; } = 50;

    public string EffectiveUsername =>
        string.IsNullOrWhiteSpace(Username) ? "admin" : Username.Trim();

    public int EffectiveAuditEntries => Math.Clamp(AuditEntries, 1, 500);
}