# Web.Monitoring

A small, self-contained uptime and metrics collector for the WageCore deployment. It probes
every site on its own address, stores what it sees in SQL Server, and answers `/health` with
the state of those probes.

It references **no other project in this repository**, is **not part of `WageCore.slnx`**,
and is **not built, published or deployed by `.github/workflows/ci.yml` or
`.github/workflows/publish-release.yml`**. Build it and run it on its own.

## The probes

| Probe | What it calls | Where the result goes |
|---|---|---|
| `self-health` | this host's own `/health` | logs only - it proves the monitor is still listening |
| `health:<Target>` | one `Monitoring:HealthTargets` entry per site | one row per attempt in `dbo.HealthChecks`, labelled with `Target` |
| `api-metrics` | `Web.Api` `/metrics` (Prometheus text) | one row per sample in `dbo.MetricSamples` |

The health targets are a list, not a fixed set of probes: the same `HealthProbeService` runs
once per entry, each with its own url, interval and start delay. Today it points at every part
of the deployment, and each one answers for itself:

| Target | Url in the tracked file | Url in a deployment | Who answers |
|---|---|---|---|
| `Web.Api` | `http://localhost:5105/health` | `https://api.ojratyar.ir/health` | the API: `api` (itself) and `database` |
| `Web.Ui.Landing` | `http://localhost:5213/health` | `https://ojratyar.ir/health` | the landing site, from its own host |
| `Web.Ui` | `http://localhost:5212/health.json` | `https://app.ojratyar.ir/health.json` | a static file in the panel's `wwwroot`, served by its host |

A deployment sets those addresses in the environment, one field at a time - a list cannot be
replaced as a whole, so the tracked file stays the entry list:

```jsonc
Monitoring__HealthTargets__0__Url = https://api.ojratyar.ir/health
Monitoring__HealthTargets__1__Url = https://ojratyar.ir/health
Monitoring__HealthTargets__2__Url = https://app.ojratyar.ir/health.json
```

**Why each site answers for itself.** The API used to call the panel and the landing page from
inside its own `/health`, which cost twice: a marketing site that was down turned the API's
report `Unhealthy` - a 503 for anything watching it, load balancers included - and while the
API was down the monitor saw nothing at all about the other two sites, exactly when the
picture mattered most. Now every site is asked directly, so the dashboard has an independent
timeline per site (the `$target` dropdown in Grafana), and one site's outage stays one site's
outage.

**The panel is a Blazor WebAssembly app**, so its "health" cannot be a server endpoint: in
production it is a folder of static files served by IIS and there is no process to ask. Its
`health.json` is a checked-in file, and what the probe therefore proves is that the host
answers and is serving the published files. Everything else about the panel happens in the
browser, which no server-side probe can see.

Every probe appends a random query string (`?_=1234567890`) to the url it calls, so no cache
between this process and the target - IIS output caching, a CDN, a reverse proxy - can answer
a probe with a stored copy from a moment when the service was healthy.

## Running it

```bash
dotnet run --project src/Web.Monitoring/Web.Monitoring.csproj   # http://localhost:5214
dotnet publish src/Web.Monitoring/Web.Monitoring.csproj -c Release -o ./publish/monitoring
```

The tables are created by the first successful probe, not at startup, so a database that is
down when the monitor starts delays the schema instead of stopping the host. Every probe
catches its own errors, records the failure and tries again at its interval; a failing probe
is never able to stop the monitor. `/health` reports the current state:

```json
{
  "status": "Healthy",
  "message": null,
  "checkedAtUtc": "2026-10-12T09:15:00.0000000+00:00",
  "uptimeSeconds": 4211.5,
  "probes": [
    {
      "name": "health:Web.Api",
      "enabled": true,
      "state": "healthy",
      "lastRunUtc": "2026-10-12T09:14:58.0000000+00:00",
      "lastSuccessUtc": "2026-10-12T09:14:58.0000000+00:00",
      "consecutiveFailures": 0,
      "runCount": 70,
      "lastDurationMs": 42.0,
      "lastHttpStatusCode": 200,
      "lastMessage": "HTTP 200 (Healthy)",
      "lastError": null
    }
  ]
}
```

* `probes[].state` is one of `disabled`, `not-configured`, `never-ran`, `healthy`, `failing`.
* overall `status` is `Healthy`, `Degraded` (a probe failed, but fewer times than
  `UnhealthyAfterConsecutiveFailures`) or `Unhealthy` (a probe keeps failing, or is enabled
  with no url). The endpoint answers **200** while Healthy/Degraded and **503** when
  Unhealthy.
* a disabled probe is left out of the verdict entirely.
* at startup the log lists every probe it is about to run, one `health:<Target>` line per
  entry of `Monitoring:HealthTargets`. An entry without a `Target`, or one repeating a name
  another entry already uses, is skipped with a warning instead of being stored ambiguously;
  an empty `HealthTargets` list - what an old configuration section looks like after this
  version - is called out as a warning, because it would leave `dbo.HealthChecks` silent.
* `self-health` counts any HTTP answer - including a 503 - as a successful run: it asks
  whether the host is listening, and the body's verdict already reports the failed probe.
  Counting the 503 as a failure too would report the same problem twice.

## Configuration

Everything lives under the single `Monitoring` section of `appsettings.json`.

| Key | Meaning |
|---|---|
| `ConnectionString` | SQL Server database the probes write to. Keep the real value in `Monitoring__ConnectionString` (environment) or user secrets. |
| `HttpTimeoutSeconds` | A slower answer than this is a failed run. |
| `UnhealthyAfterConsecutiveFailures` | Failed runs in a row before `/health` answers 503. |
| `SelfHealth` / `HealthTargets` / `ApiMetrics` | One block per probe; `HealthTargets` is a list with one entry per site, see below. |

Each probe block:

| Key | Meaning |
|---|---|
| `Enabled` | `false` disables the probe without deleting the rest of its settings. |
| `Url` | Absolute url to call. |
| `Target` | Label stored on the health rows, and the name the probe reports under. Required by a `HealthTargets` entry; an entry without one is ignored at startup with a warning, and a repeated name is refused, because rows that share a name cannot be told apart. |
| `Token` | Sent as the `X-Metrics-Token` header on every call this probe makes. Set it when `Web.Api` protects `/metrics` (`Metrics__Token`); empty for a probe that calls an open endpoint. `/health` never asks for a token. |
| `IntervalSeconds` | How often the probe runs. Never below 5 seconds - `Web.Api` rate limits 120 requests per minute per IP. |
| `InitialDelaySeconds` | **The stagger.** How long this probe waits before its first run. |

### Adding a site

Append an entry to `Monitoring:HealthTargets` and restart the monitor:

```jsonc
{
  "Enabled": true,
  "Target": "Web.Something",          // the label stored in dbo.HealthChecks
  "Url": "https://something.ojratyar.ir/health",
  "IntervalSeconds": 60,
  "InitialDelaySeconds": 60           // keep it out of step with the others
}
```

The probe appears as `health:Web.Something` on the monitor's own `/health`, as a new value in
Grafana's `$target` dropdown, and in the "service status timeline" panels without any change
to the dashboard - those read the stored report body, whatever it contains. A deployment sets
the entry through the environment one field at a time, e.g.
`Monitoring__HealthTargets__0__Url`; a whole-list override is not possible that way, so the
tracked file stays the shape a new site is added to.

What one attempt stores is the same for every target:

| Column | Meaning |
|---|---|
| `Target` | the entry's `Target`, so the rows of one site are one series |
| `Status` | the target's own verdict: `Healthy`, `Degraded`, `Unhealthy` |
| `HttpStatusCode`, `ResponseTimeMs` | what it answered and how long it took |
| `Body` | the report as it arrived, which is what the per-dependency panels unpack with `OPENJSON` |
| `Error` | the reason, when there is no verdict to store |

A target that never answered still gets a row: `Status` is `Unreachable` and `HttpStatusCode`
is null, so the line in Grafana shows a drop rather than a gap. A target that answered with
something that is not a report - an HTML error page, a proxy's 502 body, a file that was never
deployed - is stored as `Unknown` with the body and `Error`, and the run counts as failed: a
health endpoint the monitor cannot read is a deployment mistake, not a status.

### The token, when `/metrics` is protected

`Web.Api` answers `/metrics` with **401** unless the `X-Metrics-Token` header matches its
`Metrics__Token` setting. The endpoint carries business numbers - sign-ups, receipts,
subscriptions, payroll volume - so a deployment that exposes the API to the internet sets
that value in the environment; a `Token` of `""` on both sides is the local default and means
the endpoint is open.

```jsonc
// Web.Api  -> Metrics__Token
// Monitor  -> Monitoring__ApiMetrics__Token, the same secret
"ApiMetrics": { "Url": "https://api.example.com/metrics", "Token": "the-shared-secret" }
```

The secret belongs in the environment or in user secrets, never in the committed
`appsettings.json`. A probe that sends no token to a protected endpoint reports a failed run
every interval, and the panel that shows it is the *Monitor freshness* tile: it stops moving.

### Keeping the probes apart

In a deployment the sites the monitor watches usually sit on one IIS server, and both API
probes call the API, so every probe gets a different `InitialDelaySeconds`. The tracked file
uses a 20-second step:

```jsonc
"HealthTargets": [
  { "Target": "Web.Api",        "IntervalSeconds": 60, "InitialDelaySeconds": 0  },
  { "Target": "Web.Ui.Landing", "IntervalSeconds": 60, "InitialDelaySeconds": 20 },
  { "Target": "Web.Ui",         "IntervalSeconds": 60, "InitialDelaySeconds": 40 }
],
"ApiMetrics": { "IntervalSeconds": 60, "InitialDelaySeconds": 60 }
```

With equal intervals they stay in that order forever. If you change one interval, keep the
differences from being multiples of the shorter one, otherwise they drift back into step -
three targets at 0/60s, 20/45s and 40/60s also work.

## The database, ready for Grafana

```sql
CREATE TABLE dbo.MetricSamples
(
    Id             BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_MetricSamples PRIMARY KEY,
    CollectedAtUtc DATETIME2(3)   NOT NULL,   -- the time column
    MetricName     NVARCHAR(200)  NOT NULL,   -- wagecore_http_requests_total, ...
    MetricType     NVARCHAR(32)   NULL,       -- counter / gauge / summary / histogram
    Labels         NVARCHAR(1000) NULL,       -- {"status":"2xx"} - JSON, so JSON_VALUE works
    Value          FLOAT          NOT NULL    -- NaN and ±Infinity are dropped, SQL cannot hold them
);

CREATE TABLE dbo.HealthChecks
(
    Id             BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_HealthChecks PRIMARY KEY,
    CheckedAtUtc   DATETIME2(3)   NOT NULL,   -- the time column
    Target         NVARCHAR(100)  NOT NULL,   -- Web.Api / Web.Ui / Web.Ui.Landing
    Status         NVARCHAR(32)   NOT NULL,   -- Healthy / Degraded / Unhealthy / Unreachable / Unknown
    HttpStatusCode INT            NULL,       -- NULL when the target never answered
    DurationMs     INT            NOT NULL,
    Payload        NVARCHAR(MAX)  NULL,       -- the whole /health report, per-check detail included
    [Error]        NVARCHAR(1000) NULL
);
```

Both tables are plain time series: one timestamp column, one name, one numeric value and
indexes on `(name, time)`. Every row is written with a UTC timestamp. `HealthChecks` keeps its
schema: every site writes the same six columns and is told apart by `Target`.

**In Grafana:** add a *Microsoft SQL Server* data source pointing at this database, then
build panels from queries like these.

```sql
-- Request counters over the selected time range, one series per status class
SELECT
    $__timeGroup(CollectedAtUtc, '5m') AS time,
    Labels AS metric,
    MAX(Value) AS value
FROM dbo.MetricSamples
WHERE $__timeFilter(CollectedAtUtc)
  AND MetricName = 'wagecore_http_requests_total'
GROUP BY $__timeGroup(CollectedAtUtc, '5m'), Labels
ORDER BY time;

-- Uptime percentage per minute, one series per site (handy as a stat or a time series)
SELECT
    $__timeGroup(CheckedAtUtc, '1m') AS time,
    Target,
    AVG(CASE WHEN Status = 'Healthy' THEN 100.0 ELSE 0.0 END) AS uptime
FROM dbo.HealthChecks
WHERE $__timeFilter(CheckedAtUtc)
GROUP BY $__timeGroup(CheckedAtUtc, '1m'), Target
ORDER BY time;

-- Which dependency of which site is currently down, from the stored report
SELECT TOP (20) CheckedAtUtc, Target, Status, DurationMs,
       JSON_VALUE(Payload, '$.checks[0].name') AS first_check
FROM dbo.HealthChecks
ORDER BY CheckedAtUtc DESC;
```

For an alert rule, the simplest condition is "the newest row of that site is not `Healthy`":

```sql
SELECT TOP (1) CheckedAtUtc AS time, CASE WHEN Status = 'Healthy' THEN 0 ELSE 1 END AS failing
FROM dbo.HealthChecks
WHERE Target = 'Web.Api'   -- one rule per site, or group by Target in a single panel
ORDER BY CheckedAtUtc DESC;
```

## Hosting

The monitor is meant to run as an ordinary long-lived process: `dotnet Web.Monitoring.dll`
under a service manager, a container, or IIS. `dotnet publish` produces the `web.config` IIS
expects as part of the publish output; this project deliberately does not ship one into the
release pipeline, so nothing rewrites the copy already on whichever host runs it.

## Seeing the data

`grafana/` in this folder holds a ready dashboard (`dashboards/wagecore-api-monitoring.json`),
a provisioned SQL Server data source, a `docker-compose.yml` that starts Grafana with both
already wired, a `deploy-dashboard.sh` for an existing Grafana installation, and a recipe book
for alert rules. See [`grafana/README.md`](grafana/README.md). Those files are repository
assets only: they are excluded from this project's publish output and no workflow builds,
publishes or deploys them.
