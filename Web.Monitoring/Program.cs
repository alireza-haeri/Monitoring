var builder = WebApplication.CreateBuilder(args);

// One options section for the whole host: the SQL target plus one block per probe.
builder.Services.Configure<MonitoringOptions>(builder.Configuration.GetSection(MonitoringOptions.SectionName));

// The storage engine reads its own sections, because "how much room is there" and "when do we
// clean up" are decisions an operator changes far more often than "which url do we probe".
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.SectionName));
builder.Services.Configure<CapacityOptions>(builder.Configuration.GetSection(CapacityOptions.SectionName));
builder.Services.Configure<CompactionOptions>(builder.Configuration.GetSection(CompactionOptions.SectionName));
builder.Services.Configure<RetentionOptions>(builder.Configuration.GetSection(RetentionOptions.SectionName));

// The request timeout comes from Monitoring:HttpTimeoutSeconds, so the client itself must
// not impose a second, invisible one.
builder.Services.AddHttpClient(ProbeHttpClient.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan);

builder.Services.AddSingleton<MonitoringState>();
builder.Services.AddSingleton<ProbeHttpClient>();
builder.Services.AddSingleton<MonitoringRepository>();

// The storage engine: one state object both loops report into, one bell they ring each other on,
// and the repository that owns every statement that rewrites what is already stored.
builder.Services.AddSingleton<StorageState>();
builder.Services.AddSingleton<MaintenanceCoordinator>();
builder.Services.AddSingleton<MaintenanceRepository>();

// The retention policy is read through an accessor rather than captured once, so a later phase can
// move the source of truth into a configuration database without rebuilding anything.
builder.Services.AddSingleton(sp => new RetentionPolicyEngine(
    () => sp.GetRequiredService<IOptions<RetentionOptions>>().Value));

builder.Services.AddSingleton(sp => new CompactionPlanner(
    sp.GetRequiredService<RetentionPolicyEngine>(),
    sp.GetRequiredService<IOptions<StorageOptions>>().Value));

builder.Services.AddHostedService<ApiMetricsCollectorService>();
builder.Services.AddHostedService<CapacityEngine>();
builder.Services.AddHostedService<CompactionEngine>();

// One hosted service per configured health target, because each site needs its own url,
// interval and start delay: a site that answers slowly must not hold up the others, and two
// probes must not call the same host in the same second. The list is read here rather than
// inside one loop because "how many probes run" is a startup decision - every entry becomes
// its own instance of HealthProbeService, all of them the same code.
var healthTargets = ReadHealthTargets(builder.Configuration, out var refusedHealthTargets);

foreach (var target in healthTargets)
{
    var probeOptions = target;
    builder.Services.AddSingleton<IHostedService>(serviceProvider => new HealthProbeService(
        serviceProvider.GetRequiredService<MonitoringState>(),
        serviceProvider.GetRequiredService<ProbeHttpClient>(),
        serviceProvider.GetRequiredService<MonitoringRepository>(),
        serviceProvider.GetRequiredService<ILogger<HealthProbeService>>(),
        probeOptions));
}

// Every probe already catches its own errors and keeps looping; ignoring a faulted service
// is the second net, so a broken probe can never take the host down with it.
builder.Services.Configure<HostOptions>(options =>
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);

var storageOptions = builder.Configuration.GetSection(StorageOptions.SectionName).Get<StorageOptions>() ?? new StorageOptions();
var selfHealthOptions = builder.Configuration.GetSection(MonitoringOptions.SectionName).Get<MonitoringOptions>()?.SelfHealth ?? new ProbeOptions();

// The self-health probe writes rows into dbo.HealthChecks like any other target, so the space
// rules that protect the database have to apply to it too: on a full database it stops writing
// instead of being the thing that finishes it off.
builder.Services.AddSingleton(sp => new SelfHealthProbeService(
    sp.GetRequiredService<MonitoringState>(),
    sp.GetRequiredService<ProbeHttpClient>(),
    sp.GetRequiredService<MonitoringRepository>(),
    sp.GetRequiredService<ILogger<SelfHealthProbeService>>(),
    selfHealthOptions));

var app = builder.Build();

var app = builder.Build();

// 200 while Healthy or Degraded, 503 once a probe has failed repeatedly: the body is the
// report, the status code is what a cheap monitor out front can act on.
app.MapGet("/health", (MonitoringState state, StorageState storage, IOptions<MonitoringOptions> options) =>
{
    var snapshot = state.Snapshot(options.Value.FailureThreshold);
    var statusCode = snapshot.Status == MonitoringStatus.Unhealthy
        ? StatusCodes.Status503ServiceUnavailable
        : StatusCodes.Status200OK;

    // The storage section rides along with the verdict: a monitor that reports 503 without saying
    // whether its own database is full is one more thing to guess about at three in the morning.
    return Results.Json(snapshot with { Storage = storage.Snapshot() }, statusCode: statusCode);
});

var monitoringOptions = app.Services.GetRequiredService<IOptions<MonitoringOptions>>().Value;
var capacityOptions = app.Services.GetRequiredService<IOptions<CapacityOptions>>().Value;
var compactionOptions = app.Services.GetRequiredService<IOptions<CompactionOptions>>().Value;

app.Logger.LogInformation(
    "Web.Monitoring is starting. self-health: {SelfUrl} every {SelfInterval}s (first run after {SelfDelay}s). "
    + "api-metrics: {MetricsUrl} every {MetricsInterval}s (first run after {MetricsDelay}s). "
    + "health targets: {HealthTargets}. SQL target configured: {HasConnectionString}.",
    monitoringOptions.SelfHealth.Url, monitoringOptions.SelfHealth.Interval.TotalSeconds, monitoringOptions.SelfHealth.InitialDelay.TotalSeconds,
    monitoringOptions.ApiMetrics.Url, monitoringOptions.ApiMetrics.Interval.TotalSeconds, monitoringOptions.ApiMetrics.InitialDelay.TotalSeconds,
    healthTargets.Count == 0
        ? "(none configured)"
        : string.Join(", ", healthTargets.Select(target =>
            $"{target.Target} {target.Url} every {target.Interval.TotalSeconds}s (first run after {target.InitialDelay.TotalSeconds}s)")),
    !string.IsNullOrWhiteSpace(monitoringOptions.ConnectionString));

app.Logger.LogInformation(
    "Storage engine: capacity measured every {CapacityPoll}min against thresholds {CompactEarly}/{Trim}/{HealthOnly}/{Emergency}% "
    + "of the ceiling with a {Budget}% budget; compaction {CompactionHours} UTC, polled every {CompactionPoll}min.",
    capacityOptions.PollInterval.TotalMinutes,
    capacityOptions.OrderedThresholds.CompactEarly,
    capacityOptions.OrderedThresholds.Trim,
    capacityOptions.OrderedThresholds.HealthOnly,
    capacityOptions.OrderedThresholds.Emergency,
    capacityOptions.BudgetTargetPercent,
    compactionOptions.RunAtHoursUtc is { Length: > 0 }
        ? string.Join(", ", compactionOptions.RunAtHoursUtc) + "h"
        : compactionOptions.RunAtHourUtc is { } legacyHour
            ? legacyHour + "h (legacy single hour)"
            : "(no scheduled hour)",
    compactionOptions.PollInterval.TotalMinutes);

foreach (var refused in refusedHealthTargets)
{
    app.Logger.LogWarning(
        "Health target {Target} was ignored: {Reason}.", refused.Target, refused.Reason);
}

// An empty list is how a deployment that still carries the old ApiHealth block looks after
// this version: nothing would be written to dbo.HealthChecks, and the dashboard would go
// quiet without anything failing. Say it out loud instead.
if (healthTargets.Count == 0)
{
    app.Logger.LogWarning(
        "No Monitoring:HealthTargets are configured, so no site health is written to dbo.HealthChecks. "
        + "Add one entry per site (Target, Url, IntervalSeconds, InitialDelaySeconds).");
}

if (string.IsNullOrWhiteSpace(monitoringOptions.ConnectionString))
{
    app.Logger.LogError(
        "Monitoring:ConnectionString is empty, so nothing can be stored: the probes will run, every write will fail, and "
        + "/health will report it. Set it in the environment (Monitoring__ConnectionString) or in appsettings.");
}

await app.RunAsync();

// Reads Monitoring:HealthTargets and refuses the entries that could not be stored
// coherently, reporting each refusal with its reason instead of dropping it silently.
static List<ProbeOptions> ReadHealthTargets(
    IConfiguration configuration,
    out List<(string Target, string Reason)> refused)
{
    refused = new List<(string Target, string Reason)>();

    var configured = configuration
        .GetSection(MonitoringOptions.SectionName)
        .Get<MonitoringOptions>()?.HealthTargets ?? new List<ProbeOptions>();

    var targets = new List<ProbeOptions>();
    // Case-insensitive on purpose: SQL Server compares these labels that way by default, so
    // Web.Api and web.api would be two probes writing rows one dashboard line treats as one.
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    foreach (var entry in configured)
    {
        var name = HealthProbeService.TargetNameOf(entry);
        if (name is null)
        {
            refused.Add(("(no Target)", "the entry does not name the Target its rows are stored under"));
            continue;
        }

        if (!names.Add(name))
        {
            refused.Add((name, "another health target already uses this Target name"));
            continue;
        }

        targets.Add(entry);
    }

    return targets;
}