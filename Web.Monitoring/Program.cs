var builder = WebApplication.CreateBuilder(args);

// One options section for the whole host: the SQL target plus one block per probe.
builder.Services.Configure<MonitoringOptions>(builder.Configuration.GetSection(MonitoringOptions.SectionName));

// The request timeout comes from Monitoring:HttpTimeoutSeconds, so the client itself must
// not impose a second, invisible one.
builder.Services.AddHttpClient(ProbeHttpClient.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan);

builder.Services.AddSingleton<MonitoringState>();
builder.Services.AddSingleton<MonitoringRepository>();
builder.Services.AddSingleton<ProbeHttpClient>();

builder.Services.AddHostedService<SelfHealthProbeService>();
builder.Services.AddHostedService<ApiMetricsCollectorService>();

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

var app = builder.Build();

// 200 while Healthy or Degraded, 503 once a probe has failed repeatedly: the body is the
// report, the status code is what a cheap monitor out front can act on.
app.MapGet("/health", (MonitoringState state, IOptions<MonitoringOptions> options) =>
{
    var snapshot = state.Snapshot(options.Value.FailureThreshold);
    var statusCode = snapshot.Status == MonitoringStatus.Unhealthy
        ? StatusCodes.Status503ServiceUnavailable
        : StatusCodes.Status200OK;

    return Results.Json(snapshot, statusCode: statusCode);
});

var monitoringOptions = app.Services.GetRequiredService<IOptions<MonitoringOptions>>().Value;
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
