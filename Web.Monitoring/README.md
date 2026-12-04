# Web.Monitoring

A small, self-contained uptime and metrics collector. It probes every site you point it at
on its own address, stores what it sees in SQL Server, and answers `/health` with the state of
those probes - including what its own storage engine is doing about the size of its database.

It is standalone: it references no other project, has exactly one dependency
(`Microsoft.Data.SqlClient`), and builds, tests and publishes on its own.

## The probes

| Probe | What it calls | Where the result goes |
|---|---|---|
| `self-health` | this host's own `/health` | logs only - it proves the monitor is still listening |
| `health:<Target>` | one health target per site, added in the panel | one row per attempt in `dbo.HealthChecks`, labelled with `Target` |
| `api-metrics` | the API's `/metrics` (Prometheus text) | one row per sample in `dbo.MetricSamples` |

The health targets are a list, not a fixed set of probes: the same `HealthProbeService` runs
once per entry, each with its own url, interval and start delay. They are added in the panel,
one per site, and each one answers for itself:

| Target | Example url | Who answers |
|---|---|---|
| `api` | `https://api.example.com/health` | the API: itself and its database |
| `landing` | `https://example.com/health` | the marketing site, from its own host |
| `ui` | `https://app.example.com/health.json` | a static file in the panel's `wwwroot` |

Those three are also the shapes that cover almost everything a target answers with: a JSON
health report, a static file, and anything else that answers 200 with a body a status can be
read out of.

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
      "name": "health:api",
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
  health target the project has. A target without a `Target`, or one repeating a name another
  already uses, is skipped with a warning instead of being stored ambiguously.
* `self-health` counts any HTTP answer - including a 503 - as a successful run: it asks
  whether the host is listening, and the body's verdict already reports the failed probe.
  Counting the 503 as a failure too would report the same problem twice.

## Configuration

Two places hold configuration, and the split is deliberate.

**`appsettings.json` holds the four things that cannot live anywhere else.** It is read on the
first run to give the configuration database something to start from; from then on the database
is the source of truth and nothing in this file is consulted again.

| Key | Meaning |
|---|---|
| `ConnectionString` | SQL Server database the probes write to. Keep the real value in `Monitoring__ConnectionString` (environment) or user secrets. |
| `HttpTimeoutSeconds` | A slower answer than this is a failed run. |
| `UnhealthyAfterConsecutiveFailures` | Failed runs in a row before `/health` answers 503. |
| `SelfHealth` | This host's own `/health`. It sits here rather than in the panel because it has to be reachable before anyone can sign in to configure it. |

**Everything else lives in the configuration database and is edited from the panel** at
`/admin`: the projects, their connection strings, their health targets and metrics scrape, and
the whole of the storage, capacity, compaction and retention configuration. The defaults for
all of it are in the option classes under `Configuration/` (`StorageOptions`, `CapacityOptions`,
`CompactionOptions`, `RetentionOptions`), and every property carries the reasoning that used to
be a comment beside its value in `appsettings.json`.

A section left out of `appsettings.json` seeds **off**, not enabled-with-nothing-to-call: a
monitor that starts up reporting itself unhealthy over an empty section trains whoever is on
call to ignore it. The panel is where a probe gets a url, and that is where it gets switched on.

A probe block - in the panel, or for `SelfHealth` in `appsettings.json`:

| Key | Meaning |
|---|---|
| `Enabled` | `false` disables the probe without deleting the rest of its settings. |
| `Url` | Absolute url to call. |
| `Target` | Label stored on the health rows, and the name the probe reports under. Required by a health target; one without it is ignored at startup with a warning, and a repeated name is refused, because rows that share a name cannot be told apart. |
| `Token` | Sent as the `X-Metrics-Token` header on every call this probe makes. Set it when the API protects `/metrics` (`Metrics__Token`); empty for a probe that calls an open endpoint. `/health` never asks for a token. |
| `IntervalSeconds` | How often the probe runs. Never below 5 seconds - the API rate limits 120 requests per minute per IP. |
| `InitialDelaySeconds` | **The stagger.** How long this probe waits before its first run. |

### Adding a site

Add the target in the panel: the project, then its health targets. No restart and no edit to a
tracked file - the registry re-reads the configuration database every `ConfigPollSeconds`,
starts the new probe, and the probes already running are untouched.

The probe appears as `health:reports` on the monitor's own `/health`, as a new value in
Grafana's `$target` dropdown, and in the "service status timeline" panels without any change
to the dashboard - those read the stored report body, whatever it contains.

A `Target` is required and may not repeat inside one project: rows that share a name could not
be told apart afterwards, so an entry without one is refused rather than stored nameless.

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

the API answers `/metrics` with **401** unless the `X-Metrics-Token` header matches its
`Metrics__Token` setting. The endpoint carries business numbers - sign-ups, receipts,
subscriptions, payroll volume - so a deployment that exposes the API to the internet sets
that value in the environment; a `Token` of `""` on both sides is the local default and means
the endpoint is open.

The same secret goes in the project's metrics probe in the panel, in its `Token` field. It is
stored in the configuration database, not in a tracked file.

A probe that sends no token to a protected endpoint reports a failed run every interval, and
the panel that shows it is the *Monitor freshness* tile: it stops moving.

### Keeping the probes apart

In a deployment the sites the monitor watches usually sit on one IIS server, and both API
probes call the API, so every probe gets a different `InitialDelaySeconds`. A 20-second step
is the usual shape:

| Probe | `IntervalSeconds` | `InitialDelaySeconds` |
|---|---|---|
| the API health target | 60 | 0 |
| the landing site | 60 | 20 |
| the panel | 60 | 40 |
| the metrics scrape | 60 | 60 |

With equal intervals they stay in that order forever. If you change one interval, keep the
differences from being multiples of the shorter one, otherwise they drift back into step -
three targets at 0/60s, 20/45s and 40/60s also work.

## The database, ready for Grafana

```sql
CREATE TABLE dbo.MetricSamples
(
    Id             BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_MetricSamples PRIMARY KEY,
    CollectedAtUtc DATETIME2(3)   NOT NULL,   -- the time column
    MetricName     NVARCHAR(200)  NOT NULL,   -- app_http_requests_total, ...
    MetricType     NVARCHAR(32)   NULL,       -- counter / gauge / summary / histogram
    Labels         NVARCHAR(1000) NULL,       -- {"status":"2xx"} - JSON, so JSON_VALUE works
    Value          FLOAT          NOT NULL    -- NaN and ±Infinity are dropped, SQL cannot hold them
);

CREATE TABLE dbo.HealthChecks
(
    Id             BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_HealthChecks PRIMARY KEY,
    CheckedAtUtc   DATETIME2(3)   NOT NULL,   -- the time column
    Target         NVARCHAR(100)  NOT NULL,   -- one label per site: api, landing, ui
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
  AND MetricName = 'app_http_requests_total'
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
WHERE Target = 'api'   -- one rule per site, or group by Target in a single panel
ORDER BY CheckedAtUtc DESC;
```

## Hosting

The monitor is meant to run as an ordinary long-lived process: `dotnet Web.Monitoring.dll`
under a service manager, a container, or IIS. `dotnet publish` produces the `web.config` IIS
expects as part of the publish output; this project deliberately does not ship one into the
release pipeline, so nothing rewrites the copy already on whichever host runs it.

## Seeing the data

The tables are ordinary SQL Server tables with ordinary indexes, so any SQL client reads them.
Two queries below are enough to start: one per-metric time series and one uptime percentage.

Dashboards are deliberately **not** shipped with this repository. The shape of a dashboard
depends on which metrics an application exports, so they belong next to the application they
describe rather than in a generic collector. The `grafana/` folder that used to live here is
excluded from the repository; add your own under `docs/` or beside your dashboard code.

