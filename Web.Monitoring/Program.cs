var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------- configuration
//
// appsettings.json is the *starting point*, not the source of truth. On the first run whatever it
// says is written into the configuration database; from then on that database is what the host
// reads, and an edit made in the admin panel reaches the running probes without a restart.
//
// The bindings below stay because the registry needs them twice: to seed an empty database, and to
// run at all when the database cannot be opened.

builder.Services.Configure<MonitoringOptions>(builder.Configuration.GetSection(MonitoringOptions.SectionName));
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.SectionName));
builder.Services.Configure<CapacityOptions>(builder.Configuration.GetSection(CapacityOptions.SectionName));
builder.Services.Configure<CompactionOptions>(builder.Configuration.GetSection(CompactionOptions.SectionName));
builder.Services.Configure<RetentionOptions>(builder.Configuration.GetSection(RetentionOptions.SectionName));
builder.Services.Configure<AdminOptions>(builder.Configuration.GetSection(AdminOptions.SectionName));

// The console is a Razor Page like any other page of an ASP.NET Core application: a .cshtml file
// the compiler checks, beside the endpoints that serve its data. It used to be a string literal in
// C#, which meant no editor could highlight it and every change needed a rebuild of the monitor to
// see it. One project still holds both - the page and the API - because splitting them across two
// projects would mean two deployments of one thing.
builder.Services.AddRazorPages();

// The Razor Pages pipeline puts an authorization middleware in front of every page. AddRazorPages
// registers the services that middleware is built from, so this line is a statement rather than a
// requirement - and a deliberate one: the panel is the only thing in this application that decides
// who may change a setting, and that dependency should not be an accident of a call two lines
// above it.
builder.Services.AddAuthorization();

// The request timeout comes from configuration, so the client itself must not impose a second,
// invisible one. It is read per call rather than at construction, for the same reason.
//
// The handler is configured explicitly because the default is not neutral. SocketsHttpHandler
// uses the machine's proxy settings unless told otherwise, so with a VPN or a corporate client
// running, the monitor's own /health is asked of the proxy - which has no way to answer for a
// localhost that exists only on this machine - and the request hangs until it times out. That
// reads as "the monitor is unhealthy" and is nothing of the kind.
builder.Services
    .AddHttpClient(ProbeHttpClient.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
    {
        // Read from the registry rather than from IOptions: these settings live in the
        // configuration database, so there is no IOptions<HostSettings> to bind, and the registry
        // is what already serves every other reader of them. Resolved when the handler is first
        // built - the first probe - which is long after the registry has been initialised, and a
        // registry that has not been would hand back the defaults, which is "no proxy" anyway.
        UseProxy = sp.GetRequiredService<ProjectRegistry>().Host.ProbeUseSystemProxy
    });

// ---------------------------------------------------------------- state and configuration

builder.Services.AddSingleton<MonitoringState>();
builder.Services.AddSingleton<ProbeHttpClient>();

builder.Services.AddSingleton(sp => new ConfigStore(
    sp.GetRequiredService<IOptions<MonitoringOptions>>().Value.ConfigDatabasePath,
    sp.GetRequiredService<ILogger<ConfigStore>>()));

builder.Services.AddSingleton(sp => new ProjectRegistry(
    sp.GetRequiredService<ConfigStore>(),
    sp.GetRequiredService<IOptions<MonitoringOptions>>(),
    sp.GetRequiredService<IOptions<StorageOptions>>(),
    sp.GetRequiredService<IOptions<CapacityOptions>>(),
    sp.GetRequiredService<IOptions<CompactionOptions>>(),
    sp.GetRequiredService<IOptions<RetentionOptions>>(),
    sp.GetRequiredService<ILogger<ProjectRegistry>>()));

builder.Services.AddSingleton<AdminAuthService>();

// ---------------------------------------------------------------- the loops
//
// One supervisor owns every probe and every project's storage engine, and reconciles them against
// the configuration on an interval. That is what makes "add a project" a configuration change
// rather than a deployment: nothing here is registered per target any more, because the number of
// targets is not known until the database has been read.

builder.Services.AddSingleton<ProjectSupervisor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ProjectSupervisor>());
builder.Services.AddHostedService<WatchdogService>();

// Probe 1 asks whether this host is listening at all. It writes nothing to the database - the
// endpoint it calls already reports every other probe to anyone who asks - so it is the one
// probe that keeps working when the database is full, and the one that says so.
builder.Services.AddHostedService<SelfHealthProbeService>();

// Every probe already catches its own errors and keeps looping; ignoring a faulted service is the
// second net, so a broken probe can never take the host down with it.
builder.Services.Configure<HostOptions>(options =>
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);

var app = builder.Build();

// The safety net goes in first, so it wraps every request the panel and /health serve.
app.UseRequestSafety();

HostResilience.RegisterCrashHandlers(app.Logger);

// The console's stylesheet and script. They carry no secrets - everything they could show is
// behind the session check on the page itself - so serving them from disk is right, and dotnet
// publish copies wwwroot alongside the binaries, so a deployment still carries them.
app.UseStaticFiles();

// The page. /admin is rendered by Pages/Admin/Index.cshtml; the JSON that page calls is mapped
// separately by MapAdminPanel, so the appearance and the data stay in different files and neither
// has to know how the other is built.
app.MapRazorPages();

var registry = app.Services.GetRequiredService<ProjectRegistry>();
var adminAuth = app.Services.GetRequiredService<AdminAuthService>();

await registry.InitialiseAsync();
await adminAuth.InitialiseAsync();

// 200 while Healthy or Degraded, 503 once a probe has failed repeatedly: the body is the report,
// the status code is what a cheap monitor out front can act on.
app.MapGet("/health", (MonitoringState state, ProjectRegistry projects, ProjectSupervisor supervisor) =>
{
    var snapshot = state.Snapshot(projects.Host.FailureThreshold);
    var statusCode = snapshot.Status == MonitoringStatus.Unhealthy
        ? StatusCodes.Status503ServiceUnavailable
        : StatusCodes.Status200OK;

    // The storage section rides along with the verdict: a monitor that reports 503 without saying
    // whether its own database is full is one more thing to guess about at three in the morning.
    // With more than one project it reports each of them, because "the database is full" only
    // means something once it says which one.
    return Results.Json(snapshot with { Storage = StorageReport.Of(projects, supervisor) }, statusCode: statusCode);
});

var adminOptions = app.Services.GetRequiredService<IOptions<AdminOptions>>().Value;

if (adminOptions.Enabled)
{
    app.MapAdminPanel();
    app.Logger.LogInformation("The admin panel is served at /admin.");
}
else
{
    app.Logger.LogInformation("The admin panel is switched off (Monitoring:Admin:Enabled).");
}

// ---------------------------------------------------------------- what is running

foreach (var project in registry.Projects)
{
    app.Logger.LogInformation(
        "Project {Name}: database {Database}, {Targets} health target(s), metrics scrape {MetricsUrl} every {MetricsInterval}s, retention {Retention}.",
        project.Name,
        ProjectConfig.NameFromConnectionString(project.ConnectionString),
        project.HealthTargets.Count,
        project.MetricProbe.Url ?? "(none)",
        project.MetricProbe.Interval.TotalSeconds,
        project.Retention.Enabled
            ? project.Retention.EffectiveRules.Count + " rule(s)"
            : "disabled");
}

if (registry.Projects.Count == 0)
{
    app.Logger.LogWarning(
        "No projects are configured, so nothing is being watched and nothing will be written. "
        + "Add one under /admin: projects, their connection strings and their probes live in the "
        + "configuration database, not in appsettings.json.");
}

if (!registry.UsingConfigDatabase)
{
    app.Logger.LogWarning(
        "The configuration database at {Path} is unavailable, so the host is running from appsettings.json alone. "
        + "Nothing edited anywhere will be remembered until this is fixed.",
        app.Services.GetRequiredService<ConfigStore>().Path);
}

app.Logger.LogInformation(
    "Self health: {SelfUrl} every {SelfInterval}s (first run after {SelfDelay}s). Configuration is re-read every {Poll}s.",
    registry.Host.SelfHealth.Url,
    registry.Host.SelfHealth.Interval.TotalSeconds,
    registry.Host.SelfHealth.InitialDelay.TotalSeconds,
    registry.Host.ConfigPollInterval.TotalSeconds);

await app.RunAsync();