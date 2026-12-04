namespace Web.Monitoring.Admin;

/// <summary>
/// The admin panel: a login, and the routes the page calls to read and change the configuration
/// while the monitor runs.
/// <para>
/// Everything it serves is behind a session cookie, and every state-changing request additionally
/// has to carry a token derived from that session - so a page on another site cannot drive the
/// panel with the operator's cookie. Failed sign-ins are counted per address and per account, and
/// the account locks itself after a while, so a slow guess costs more than it gains.
/// </para>
/// <para>
/// Secrets are never echoed. A connection string comes back with its password masked and a probe
/// token with its value masked, and sending the mask back means "leave it alone" - which is what
/// stops a save from quietly erasing the only copy of a credential the panel has ever seen.
/// </para>
/// </summary>
public static class AdminEndpoints
{
    /// <summary>
    /// What a masked secret looks like. Returning it in a response and accepting it in a request
    /// is how the panel avoids being the place a password is lost.
    /// </summary>
    public const string Masked = SecretScrubber.Masked;

    public static IEndpointRouteBuilder MapAdminPanel(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var group = endpoints.MapGroup("/admin");

        // One route, not two. A trailing slash is not significant to the router: "/admin/" and
        // "/admin" normalise to the same pattern, so registering both makes every request match
        // twice and ASP.NET Core answers AmbiguousMatchException instead of a page.
        group.MapGet("", ShowPage);

        group.MapPost("/api/login", Login);
        group.MapPost("/api/logout", Logout);
        group.MapGet("/api/state", GetState);

        group.MapPost("/api/projects", SaveProject);
        group.MapDelete("/api/projects/{name}", DeleteProject);
        group.MapPost("/api/projects/{name}/targets", SaveTarget);
        group.MapDelete("/api/projects/{name}/targets/{target}", DeleteTarget);
        group.MapPost("/api/projects/{name}/compact", CompactNow);
        group.MapPost("/api/host", SaveHost);
        group.MapPost("/api/password", ChangePassword);

        return endpoints;
    }

    // ---------------------------------------------------------------- page and sign-in

    private static IResult ShowPage(
        HttpContext context,
        AdminAuthService auth,
        IOptions<AdminOptions> options,
        ConfigStore store,
        ProjectRegistry registry)
    {
        var token = context.Request.Cookies[AdminAuthService.CookieName];

        // Checked before it is combined with anything: an out parameter inside a short-circuit is
        // one the compiler has to treat as possibly never written.
        var sessionValid = auth.TryValidateSession(token, out var username, out _);
        var signedIn = auth.Enabled && options.Value.Enabled && sessionValid && token is not null;

        var html = AdminPage.Render(
            enabled: options.Value.Enabled,
            signedIn: signedIn,
            username: signedIn ? username : string.Empty,
            csrfToken: signedIn && token is not null ? auth.CsrfTokenFor(username, token!) : string.Empty,
            configDatabasePath: store.Path,
            usingConfigDatabase: registry.UsingConfigDatabase);

        return Results.Content(html, "text/html; charset=utf-8");
    }

    private static async Task<IResult> Login(
        HttpContext context,
        LoginRequest request,
        AdminAuthService auth,
        ProjectRegistry registry,
        ConfigStore store,
        CancellationToken cancellationToken)
    {
        if (!auth.Enabled)
        {
            return Results.Json(new { status = "error", message = "the admin panel is switched off" }, statusCode: StatusCodes.Status403Forbidden);
        }

        var address = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var outcome = await auth.LoginAsync(request.Username ?? string.Empty, request.Password ?? string.Empty, address, cancellationToken);

        if (!outcome.Success)
        {
            return Results.Json(new { status = "error", message = outcome.Message }, statusCode: StatusCodes.Status401Unauthorized);
        }

        var cookieOptions = new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Expires = outcome.ExpiresAtUtc.UtcDateTime,
            // Secure only when the request is https: a monitor on a LAN is usually plain http,
            // and marking the cookie secure there would mean it is never sent back.
            Secure = context.Request.IsHttps
        };

        context.Response.Cookies.Append(AdminAuthService.CookieName, outcome.Token!, cookieOptions);

        return Results.Json(new
        {
            status = "ok",
            username = outcome.Username,
            expiresAtUtc = outcome.ExpiresAtUtc,
            csrfToken = auth.CsrfTokenFor(outcome.Username, outcome.Token!)
        });
    }

    private static IResult Logout(HttpContext context)
    {
        context.Response.Cookies.Delete(AdminAuthService.CookieName);
        return Results.Json(new { status = "ok" });
    }

    // ---------------------------------------------------------------- reading

    private static async Task<IResult> GetState(
        HttpContext context,
        AdminAuthService auth,
        ConfigStore store,
        ProjectRegistry registry,
        ProjectSupervisor supervisor,
        MonitoringState state,
        IOptions<AdminOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthenticate(context, auth, out _, out var failure))
        {
            return failure!;
        }

        var projects = new List<object>();

        foreach (var project in registry.Projects)
        {
            var running = supervisor.FindStorage(project.Name);

            projects.Add(new
            {
                name = project.Name,
                enabled = project.Enabled,
                sortOrder = project.SortOrder,
                connectionString = SecretScrubber.Scrub(project.ConnectionString),
                database = ProjectConfig.NameFromConnectionString(project.ConnectionString),
                hasStorageEngine = running is not null,
                metricProbe = MaskProbe(project.MetricProbe),
                healthTargets = project.HealthTargets.Select(MaskProbe).ToArray(),
                retention = project.Retention,
                storage = project.Storage,
                capacity = project.Capacity,
                compaction = project.Compaction,
                storageState = running?.StorageSnapshot()
            });
        }

        return Results.Json(new
        {
            status = "ok",
            host = registry.Host,
            configDatabase = new
            {
                path = store.Path,
                available = store.Available,
                reason = store.UnavailableReason,
                version = registry.Version,
                usingConfigDatabase = registry.UsingConfigDatabase
            },
            adminEnabled = options.Value.Enabled,
            auditEntries = options.Value.EffectiveAuditEntries,
            projects,
            probes = state.Probes,
            runningProbes = supervisor.RunningProbeCount,
            runningProjects = supervisor.RunningProjects,
            audit = await store.ReadAuditAsync(options.Value.EffectiveAuditEntries, cancellationToken)
        });
    }

    // ---------------------------------------------------------------- writing

    private static async Task<IResult> SaveProject(
        HttpContext context,
        ProjectInput input,
        AdminAuthService auth,
        ConfigStore store,
        ProjectRegistry registry,
        CancellationToken cancellationToken)
    {
        // Two checks, not one: a caller cannot read an out parameter after a method that returned
        // false, because the compiler has to assume it was never written.
        if (!TryAuthenticate(context, auth, out var username, out var failure))
        {
            return failure!;
        }

        if (!HasCsrfToken(context, auth, username))
        {
            return Results.Json(new { status = "error", message = "the request was not sent by the panel" }, statusCode: StatusCodes.Status403Forbidden);
        }

        var name = (input.Name ?? string.Empty).Trim();

        if (name.Length == 0 || name.Any(char.IsWhiteSpace) || name.Contains('/'))
        {
            return Results.Json(new { status = "error", message = "a project name is required and may not contain spaces or a slash" }, statusCode: StatusCodes.Status400BadRequest);
        }

        var existing = registry.Find(name);
        var project = existing ?? new ProjectConfig { Name = name };

        project.Name = name;
        project.Enabled = input.Enabled;
        project.SortOrder = input.SortOrder;

        // Null means "not on the form", which is not the same as "empty": a save that cleared the
        // connection string would take the project's database away with one click.
        if (input.ConnectionString is { } connectionString && !string.IsNullOrWhiteSpace(connectionString))
        {
            project.ConnectionString = connectionString.Trim();
        }
        else if (existing is null)
        {
            return Results.Json(new { status = "error", message = "a new project needs a connection string" }, statusCode: StatusCodes.Status400BadRequest);
        }

        if (input.MetricProbe is { } metrics)
        {
            project.MetricProbe = MergeProbe(metrics, project.MetricProbe);
        }

        if (input.Retention is not null)
        {
            project.Retention = input.Retention;
        }

        if (input.Storage is not null)
        {
            project.Storage = input.Storage;
        }

        if (input.Capacity is not null)
        {
            project.Capacity = input.Capacity;
        }

        if (input.Compaction is not null)
        {
            project.Compaction = input.Compaction;
        }

        try
        {
            await store.UpsertProjectAsync(project, cancellationToken);
        }
        catch (Exception exception)
        {
            return Results.Json(new { status = "error", message = exception.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        registry.Invalidate();
        await store.WriteAuditAsync(username, existing is null ? "project-created" : "project-updated", name, cancellationToken);

        return Results.Json(new { status = "ok", name });
    }

    private static async Task<IResult> DeleteProject(
        HttpContext context,
        string name,
        AdminAuthService auth,
        ConfigStore store,
        ProjectRegistry registry,
        CancellationToken cancellationToken)
    {
        // Two checks, not one: a caller cannot read an out parameter after a method that returned
        // false, because the compiler has to assume it was never written.
        if (!TryAuthenticate(context, auth, out var username, out var failure))
        {
            return failure!;
        }

        if (!HasCsrfToken(context, auth, username))
        {
            return Results.Json(new { status = "error", message = "the request was not sent by the panel" }, statusCode: StatusCodes.Status403Forbidden);
        }

        var deleted = await store.DeleteProjectAsync(name, cancellationToken);
        registry.Invalidate();

        if (deleted)
        {
            await store.WriteAuditAsync(username, "project-deleted", name, cancellationToken);
        }

        return Results.Json(new { status = deleted ? "ok" : "error", message = deleted ? null : $"no project named '{name}'" });
    }

    private static async Task<IResult> SaveTarget(
        HttpContext context,
        string name,
        TargetInput input,
        AdminAuthService auth,
        ConfigStore store,
        ProjectRegistry registry,
        CancellationToken cancellationToken)
    {
        // Two checks, not one: a caller cannot read an out parameter after a method that returned
        // false, because the compiler has to assume it was never written.
        if (!TryAuthenticate(context, auth, out var username, out var failure))
        {
            return failure!;
        }

        if (!HasCsrfToken(context, auth, username))
        {
            return Results.Json(new { status = "error", message = "the request was not sent by the panel" }, statusCode: StatusCodes.Status403Forbidden);
        }

        var targetName = (input.Target ?? string.Empty).Trim();

        if (targetName.Length == 0 || targetName.Any(char.IsWhiteSpace))
        {
            return Results.Json(new { status = "error", message = "a target needs a name with no spaces; every row it writes is stored under it" }, statusCode: StatusCodes.Status400BadRequest);
        }

        // The name is the label stored in every HealthChecks row, not an address. Putting a url
        // there is the one mistake this form invites, and it costs an afternoon: the probe then
        // logs "Probe health:Api/http://host:5105/health" and the dashboard groups every row of
        // every target under a different name than the operator thinks they configured.
        if (targetName.IndexOf("://", StringComparison.Ordinal) >= 0)
        {
            return Results.Json(new { status = "error", message = "a target's name is a label, not an address - give it a short name such as "api" and put the url in the Url field below it" }, statusCode: StatusCodes.Status400BadRequest);
        }

        var project = registry.Find(name);
        if (project is null)
        {
            return Results.Json(new { status = "error", message = $"no project named '{name}'" }, statusCode: StatusCodes.Status404NotFound);
        }

        var existingTarget = project.HealthTargets
            .FirstOrDefault(candidate => string.Equals(candidate.Target?.Trim(), targetName, StringComparison.OrdinalIgnoreCase));

        var target = new ProbeOptions
        {
            Target = targetName,
            Enabled = input.Enabled,
            IntervalSeconds = input.IntervalSeconds,
            InitialDelaySeconds = input.InitialDelaySeconds,
            Url = input.Url?.Trim() ?? existingTarget?.Url,
            Token = input.Token is null || input.Token == Masked ? existingTarget?.Token : input.Token.Trim()
        };

        try
        {
            await store.UpsertHealthTargetAsync(name, target, cancellationToken);
        }
        catch (Exception exception)
        {
            return Results.Json(new { status = "error", message = exception.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        registry.Invalidate();
        await store.WriteAuditAsync(username, "target-saved", name + "/" + targetName, cancellationToken);

        return Results.Json(new { status = "ok", name, target = targetName });
    }

    private static async Task<IResult> DeleteTarget(
        HttpContext context,
        string name,
        string target,
        AdminAuthService auth,
        ConfigStore store,
        ProjectRegistry registry,
        CancellationToken cancellationToken)
    {
        // Two checks, not one: a caller cannot read an out parameter after a method that returned
        // false, because the compiler has to assume it was never written.
        if (!TryAuthenticate(context, auth, out var username, out var failure))
        {
            return failure!;
        }

        if (!HasCsrfToken(context, auth, username))
        {
            return Results.Json(new { status = "error", message = "the request was not sent by the panel" }, statusCode: StatusCodes.Status403Forbidden);
        }

        var deleted = await store.DeleteHealthTargetAsync(name, target, cancellationToken);
        registry.Invalidate();

        if (deleted)
        {
            await store.WriteAuditAsync(username, "target-deleted", name + "/" + target, cancellationToken);
        }

        return Results.Json(new { status = deleted ? "ok" : "error", message = deleted ? null : $"no target named '{target}' under '{name}'" });
    }

    private static IResult CompactNow(
        HttpContext context,
        string name,
        AdminAuthService auth,
        ProjectSupervisor supervisor)
    {
        if (!TryAuthenticate(context, auth, out var username, out var failure))
        {
            return failure!;
        }

        var storage = supervisor.FindStorage(name);

        if (storage is null)
        {
            return Results.Json(new { status = "error", message = $"project '{name}' has no storage engine running" }, statusCode: StatusCodes.Status409Conflict);
        }

        storage.Coordinator.RequestManualCompaction();

        return Results.Json(new { status = "ok", message = $"a compaction pass has been requested for '{name}'" });
    }

    private static async Task<IResult> SaveHost(
        HttpContext context,
        HostInput input,
        AdminAuthService auth,
        ConfigStore store,
        ProjectRegistry registry,
        CancellationToken cancellationToken)
    {
        // Two checks, not one: a caller cannot read an out parameter after a method that returned
        // false, because the compiler has to assume it was never written.
        if (!TryAuthenticate(context, auth, out var username, out var failure))
        {
            return failure!;
        }

        if (!HasCsrfToken(context, auth, username))
        {
            return Results.Json(new { status = "error", message = "the request was not sent by the panel" }, statusCode: StatusCodes.Status403Forbidden);
        }

        var host = registry.Host.Clone();

        if (input.SelfHealth is { } selfHealth)
        {
            host.SelfHealth = new ProbeOptions
            {
                Enabled = selfHealth.Enabled,
                Url = selfHealth.Url?.Trim(),
                IntervalSeconds = selfHealth.IntervalSeconds,
                InitialDelaySeconds = selfHealth.InitialDelaySeconds,
                Target = "self"
            };
        }

        if (input.HttpTimeoutSeconds is { } timeout)
        {
            host.HttpTimeoutSeconds = timeout;
        }

        if (input.UnhealthyAfterConsecutiveFailures is { } threshold)
        {
            host.UnhealthyAfterConsecutiveFailures = threshold;
        }

        if (input.ConfigPollSeconds is { } poll)
        {
            host.ConfigPollSeconds = poll;
        }

        if (input.WatchdogPollSeconds is { } watchdogPoll)
        {
            host.WatchdogPollSeconds = watchdogPoll;
        }

        if (input.WatchdogStaleFactor is { } staleFactor)
        {
            host.WatchdogStaleFactor = staleFactor;
        }

        if (input.SessionHours is { } sessionHours)
        {
            host.SessionHours = sessionHours;
        }

        if (input.LoginMaxAttempts is { } attempts)
        {
            host.LoginMaxAttempts = attempts;
        }

        if (input.LoginLockMinutes is { } lockMinutes)
        {
            host.LoginLockMinutes = lockMinutes;
        }

        try
        {
            await store.WriteHostSettingsAsync(host, cancellationToken);
        }
        catch (Exception exception)
        {
            return Results.Json(new { status = "error", message = exception.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        registry.Invalidate();
        await store.WriteAuditAsync(username, "host-settings-updated", null, cancellationToken);

        return Results.Json(new { status = "ok" });
    }

    private static async Task<IResult> ChangePassword(
        HttpContext context,
        PasswordInput input,
        AdminAuthService auth,
        CancellationToken cancellationToken)
    {
        // Two checks, not one: a caller cannot read an out parameter after a method that returned
        // false, because the compiler has to assume it was never written.
        if (!TryAuthenticate(context, auth, out var username, out var failure))
        {
            return failure!;
        }

        if (!HasCsrfToken(context, auth, username))
        {
            return Results.Json(new { status = "error", message = "the request was not sent by the panel" }, statusCode: StatusCodes.Status403Forbidden);
        }

        try
        {
            var changed = await auth.ChangePasswordAsync(username, input.CurrentPassword ?? string.Empty, input.NewPassword ?? string.Empty, cancellationToken);

            return changed
                ? Results.Json(new { status = "ok", message = "the password has been changed" })
                : Results.Json(new { status = "error", message = "the current password is wrong" }, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (ArgumentException exception)
        {
            return Results.Json(new { status = "error", message = exception.Message }, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    // ---------------------------------------------------------------- guards and shaping

    private static bool TryAuthenticate(HttpContext context, AdminAuthService auth, out string username, out IResult? failure)
    {
        var token = context.Request.Cookies[AdminAuthService.CookieName];

        if (auth.TryValidateSession(token, out username, out var reason))
        {
            failure = null;
            return true;
        }

        failure = Results.Json(
            new { status = "error", message = reason },
            statusCode: StatusCodes.Status401Unauthorized);

        return false;
    }

    private static bool HasCsrfToken(HttpContext context, AdminAuthService auth, string username)
    {
        var token = context.Request.Cookies[AdminAuthService.CookieName];
        var provided = context.Request.Headers[AdminAuthService.CsrfHeaderName].ToString();

        return token is not null
            && provided.Length > 0
            && string.Equals(provided, auth.CsrfTokenFor(username, token), StringComparison.Ordinal);
    }

    /// <summary>
    /// Masks the parts of a connection string that carry a credential. The server and the database
    /// name are what an operator needs to recognise a project; the password is not.
    /// </summary>
    private static object MaskProbe(ProbeOptions probe) => new
    {
        enabled = probe.Enabled,
        url = probe.Url,
        target = probe.Target,
        token = string.IsNullOrEmpty(probe.Token) ? null : SecretScrubber.Masked,
        hasToken = !string.IsNullOrEmpty(probe.Token),
        intervalSeconds = probe.IntervalSeconds,
        initialDelaySeconds = probe.InitialDelaySeconds
    };

    /// <summary>
    /// Folds a form's probe into the stored one. A null url or token means the field was not on the
    /// form, which must not be read as "erase it".
    /// </summary>
    private static ProbeOptions MergeProbe(ProbeOptions input, ProbeOptions existing) => new()
    {
        Enabled = input.Enabled,
        Url = input.Url ?? existing.Url,
        Target = input.Target ?? existing.Target,
        Token = input.Token is null || input.Token == Masked ? existing.Token : input.Token.Trim(),
        IntervalSeconds = input.IntervalSeconds,
        InitialDelaySeconds = input.InitialDelaySeconds
    };
}

/// <summary>A sign-in attempt.</summary>
public sealed class LoginRequest
{
    public string? Username { get; set; }
    public string? Password { get; set; }
}

/// <summary>A project as the panel edits it. A null section means the form did not send it.</summary>
public sealed class ProjectInput
{
    public string? Name { get; set; }
    public bool Enabled { get; set; } = true;
    public int SortOrder { get; set; }
    public string? ConnectionString { get; set; }
    public ProbeOptions? MetricProbe { get; set; }
    public RetentionOptions? Retention { get; set; }
    public StorageOptions? Storage { get; set; }
    public CapacityOptions? Capacity { get; set; }
    public CompactionOptions? Compaction { get; set; }
}

/// <summary>One health target as the panel edits it.</summary>
public sealed class TargetInput
{
    public string? Target { get; set; }
    public string? Url { get; set; }
    public string? Token { get; set; }
    public bool Enabled { get; set; } = true;
    public int IntervalSeconds { get; set; } = 60;
    public int InitialDelaySeconds { get; set; }
}

/// <summary>The host's own settings as the panel edits them.</summary>
public sealed class HostInput
{
    public ProbeOptions? SelfHealth { get; set; }
    public int? HttpTimeoutSeconds { get; set; }
    public int? UnhealthyAfterConsecutiveFailures { get; set; }
    public int? ConfigPollSeconds { get; set; }
    public int? WatchdogPollSeconds { get; set; }
    public int? WatchdogStaleFactor { get; set; }
    public int? SessionHours { get; set; }
    public int? LoginMaxAttempts { get; set; }
    public int? LoginLockMinutes { get; set; }
}

/// <summary>A password change.</summary>
public sealed class PasswordInput
{
    public string? CurrentPassword { get; set; }
    public string? NewPassword { get; set; }
}