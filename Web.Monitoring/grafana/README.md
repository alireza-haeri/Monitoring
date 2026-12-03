# Grafana for Web.Monitoring

Everything needed to see the health of every WageCore site - `Web.Api`, `Web.Ui`, the
landing page - and the metrics of `Web.Api` in Grafana: a dashboard, a provisioned SQL Server
data source, a compose file that starts both, and an alert recipe book.

```
grafana/
├── dashboards/wagecore-api-monitoring.json   # the dashboard (82 panels in 12 rows)
├── provisioning/datasources/mssql.yml        # data source, fixed uid `wagecore-mssql`
├── provisioning/dashboards/dashboards.yml    # loads ./dashboards into the WageCore folder
├── docker-compose.yml                        # Grafana, provisioned, ready to start
├── .env.example                              # copy to .env and fill in the password
├── deploy-dashboard.sh                       # import into a Grafana you already run
└── README.md
```

## 1. Before you start

| You need | Note |
|---|---|
| The monitor running | `Web.Monitoring` must have scraped at least twice; check `SELECT TOP (10) * FROM dbo.MetricSamples ORDER BY Id DESC`. |
| SQL Server 2016 or newer | The dashboard reads labels with `JSON_VALUE` and the report with `OPENJSON`. The monitor itself has no version requirement. |
| Grafana 10 or newer | No exotic features are used; 10 is the tested floor. |
| Network access to SQL Server | From the machine (or container) running Grafana, to the database `Monitoring:ConnectionString` points at. |

Pick one of the two paths below.

## 2. Path A - start Grafana with the compose file (nothing to click)

```bash
cd src/Web.Monitoring/grafana
cp .env.example .env          # then set MSSQL_PASSWORD and GRAFANA_ADMIN_PASSWORD
docker compose up -d
```

Open <http://localhost:3000>, sign in with the admin credentials from `.env`, and the
dashboard is already there: **Dashboards → WageCore → WageCore - API Health & Metrics**.
The data source and the dashboard are both loaded from this folder, so there is no import
step and no panel wiring.

The one thing that usually needs a thought is `MSSQL_HOST`, because it is how the Grafana
*container* reaches your SQL Server:

| Where SQL Server runs | `MSSQL_HOST` |
|---|---|
| The compose file in `Solution Items/` (publishes 1433 on the host) | `host.docker.internal` (the default; works on Docker Desktop, and on Linux through the `extra_hosts` entry) |
| Another machine | its host name or IP address |
| A container on the same docker network | that container's name, e.g. `wagecore-sql` |

## 3. Path B - import into a Grafana you already run

1. Create the data source: **Connections → Data sources → Add data source → Microsoft SQL
   Server**. Host `your-sql-host:1433`, database `WageCoreMonitoring` (whatever
   `Monitoring:ConnectionString` points at), SQL authentication with the same login, and
   **Encrypt** set to what your server supports.
2. Import the dashboard with the script, which looks the data source up and rewrites the
   dashboard's fixed uid to it:

```bash
cd src/Web.Monitoring/grafana

GRAFANA_URL=https://grafana.example.ir \
GRAFANA_TOKEN=glsa_xxxxxxxx \
./deploy-dashboard.sh
```

A token comes from **Administration → Users and access → Service accounts** (role
*Editor* is enough); `GRAFANA_USER` / `GRAFANA_PASSWORD` also work. Useful extras:
`DATASOURCE_UID=...` to skip the lookup, `GRAFANA_FOLDER_UID=...` to import into a folder.

Manual import also works - **Dashboards → New → Import → Upload JSON file** - but the
dashboard then still points at the uid `wagecore-mssql`. Either create the data source with
that uid through provisioning, or run the script once (it does the rewrite for you).

## 4. What the dashboard shows

Panel titles below are the exact titles in Grafana, row by row.

**Sites** — the one row that ignores the `Target` dropdown, so the whole deployment is on
screen before anything is clicked:

| Panel | Answers |
|---|---|
| Sites (now) | The newest `/health` answer of **every** site — status, HTTP code, how long the probe took and when it was last checked — whatever the dropdown and the time range say |
| /health response time (every site) | How long each site took to answer its own `/health`, one line per site |

**Overview** — eight tiles for the site picked in the dropdown:

| Panel | Answers |
|---|---|
| Site health (latest) | What the selected site said on its last `/health`, coloured green/orange/red |
| Uptime (range) | Share of checks in the range that were `Healthy` |
| Monitor freshness | Seconds since the newest row — the collector's own heartbeat |
| Requests / min (last 5m) | Current traffic |
| Error rate 5xx (range) | Share of failed responses |
| Avg latency (last 5m) | Current response time |
| 429 responses (range) | How often the API throttled a client |
| API restarts (range) | New API processes seen in the range |

**Traffic and errors**

| Panel | Answers |
|---|---|
| Responses per minute by status class | Traffic split by 1xx…5xx, stacked |
| 5xx share | Failed share per minute, with the 1% marker an alert usually sits on |
| Rate limited (429) per minute | Throttled requests over time |
| Total responses per minute | How much work the API is doing |
| Requests in flight | Concurrency; a line that never returns to zero means a stuck API |
| API uptime (current) | How long the current process has been up |
| Samples per scrape (collector heartbeat) | Whether the collector itself is healthy — flat is good, gaps are not |
| Metrics collector freshness | Seconds since the newest `MetricSamples` row — the metrics half of the collector's heartbeat |
| Responses by status class (range) | Where the responses went over the whole range, as a donut |

**Latency and database**

| Panel | Answers |
|---|---|
| Average response time | Mean latency per minute |
| Slowest response since API start | Worst single response; it climbs in steps and drops on a restart |
| Average database command time | How long the API's own SQL takes |
| Database commands per minute | Query volume sent to SQL Server |
| Failed database commands per minute | A flat zero line, so "no errors" and "no data" look different |

**Errors**

| Panel | Answers |
|---|---|
| Errors per minute by exception type | Unhandled errors, one series per exception class |
| Top exception types | The worst exception types in the range, as a table |

**Health checks**

| Panel | Answers |
|---|---|
| Failing checks (now) | How many checks the newest report of this site lists as not `Healthy` |
| Checks in report | How many checks that report contains at all — a dropping number means the site stopped reporting something |
| /health response time (every site) | How long each site takes to answer the probe (for `Web.Api` its database check is inside) — see the **Sites** row |
| Service status timeline (per check) | **Which part of which site was down, and when** — one band per check inside a report (`api`, `database` for the API; `landing`; `ui` for the panel) |
| Downtime intervals (per check) | The same outages as rows: target, check, first and last moment it was failing |
| Sites (now) | The newest report of each site, regardless of the time range — see the **Sites** row |
| Checks in the latest report | Every check in that report by name, read from the stored JSON body |
| Downtime per check (range) | Percentage of the range each site's checks spent failing — a report with no body counts as every known check failing |
| Availability over time | The *Uptime* tile per interval, so a short dip stays visible instead of being averaged away |

**Business — sign-up and sign-in**

| Panel | Answers |
|---|---|
| Registrations (range) | New accounts created, from `wagecore_business_events_total{event="user.registered"}` |
| Logins (range) | Successful sign-ins: `user.logged_in` |
| Profiles completed (range) | Registrations that finished the profile — the step between "has an account" and "can use the product" |
| OTP verify success rate (range) | Share of code submissions that signed somebody in; the drop that shows up before anyone complains |
| SMS failures (range) | Login codes and notifications the provider could not deliver |
| Blocked requests (range) | Requests refused by a business gate (incomplete profile, inactive subscription) |
| Sign-in per minute by outcome | Every code submission split by `expired`, `wrong_code`, `attempts_exceeded`, `success` |
| Codes requested per minute by outcome | `issued`, `reused`, `throttled`, `failed` for a login-code request |
| Accounts and sessions per minute | Registrations, sign-ins and completed profiles per minute |

**Business — payments, subscriptions and revenue**

| Panel | Answers |
|---|---|
| Payment approval rate (range) | Approved share of every receipt a reviewer decided on |
| Subscriptions issued (range) | Paid subscriptions and free grants that came into existence |
| Revenue counted (range) | Rials of approved receipts, counted by the API |
| Subscription days granted (range) | Days of service handed out — the size of what was sold |
| Pay-as-you-go volume (range) | Payslips marked as paid: how much the product is actually used to pay people |
| Payment pipeline per minute | Receipts submitted against receipts decided — the two lines diverging is the review backlog growing |
| Revenue per minute (rial) | Money accepted per minute; spiky by nature |
| Subscriptions issued per minute | Paid against free grants |
| Review time per minute | How long a receipt waited between upload and decision |
| Money by kind (range) | Every counted money stream, received and paid out |
| Payment decisions per minute | Approvals and rejections: the throughput of the review |

**Business — payroll work**

| Panel | Answers |
|---|---|
| Payslips issued (range) | Payslips calculated and stored |
| Payslips recalculated (range) | Payslips whose numbers changed — a decree edited late, or work input corrected |
| Payroll net recorded (range) | Net pay on the payslips issued in the range |
| Import rows rejected (range) | Excel rows the importer refused; the import is all-or-nothing |
| Payslip lifecycle per minute | Issued, approved, paid, reverted: the month's work moving |
| Payroll import per minute | Files committed or rejected, and the rows inside them |
| Average payroll calculation time | The product's own slowest operation, per minute |
| Slowest operation since API start | The worst single run per operation (gauge: it resets with the process) |

**Where the work goes**

| Panel | Answers |
|---|---|
| Top routes (range) | Which endpoint is used and which one answers errors, one row per route template |
| Top routes by client errors (range) | The endpoints clients are refused on most (status class only — see the note under the panel) |
| Slowest routes since API start | The worst single response per endpoint |
| Blocked requests per minute by gate | Which gate turns users away: profile or subscription |
| Database commands by source (range) | Hand-written Dapper statements against the EF Core contexts |
| Slow database commands (range) | Commands over `Metrics:SlowDbCommandMilliseconds` (500ms by default) |

**Business debugging** — two tables for reading the counters themselves:

| Panel | Answers |
|---|---|
| Operations and outcomes (range) | Every business operation with every result it returned: the label vocabulary, and the first place to look when a counter somewhere else surprises you |
| Slowest operations (range) | Runs, average and worst time per operation |

**Notes** — a text panel, "How to read this dashboard", that repeats the reading rules below
inside Grafana for whoever opens the dashboard next.

## 4a. Which service was down, and when

Every site answers `/health` for itself, and the monitor stores one row per site under its
`Target`: `Web.Api` reports `api` (the API itself) and `database`, `Web.Ui.Landing` reports
`landing`, and `Web.Ui` is a Blazor WebAssembly app whose `health.json` the monitor reads as
the check `ui`. The overall status tells you *that* something broke; the dashboard unpacks the
stored report so it also tells you *what*, and — because the probes are independent — the
`Target` dropdown switches between sites instead of hiding one behind another.

The **Sites** row at the very top is not target-scoped: *Sites (now)* lists every site by
`Target` with its status, HTTP code, probe duration and the moment it was last checked,
and the response-time line next to it carries the same sites over the selected range. That
row answers "is anything down right now?" — for the API, the panel and the landing page
together — before the dropdown is touched. The rows below it are the drill-down for one site,
and there the dashboard unpacks the report body:

1. **Service status timeline (per check)** — one coloured band per check, labelled
   `Target: check`. A red stretch next to green bands is the answer "`Web.Api: database` was
   down from 14:20 to 14:26 while everything else stayed green".
2. **Downtime intervals (per check)** — the same information as a sortable table: one row per
   outage with `Target`, `Check`, `Failing from`, `Failing to`, and how many checks fell inside
   it. Sort by *Failing from* to line outages up with a deploy or a traffic spike.
3. **Downtime per check (range)** — which site is *unreliable* rather than temporarily broken,
   as a percentage of the selected range, per target and check.

All of them are built from the stored report body with `OPENJSON`, so they also work on rows
written before you imported this dashboard: nothing has to be collected again.

Alongside them, red vertical lines mark **Web.Api restarted** and **a check stopped being
Healthy** (the text names the target it belongs to), drawn on every panel by two annotation
queries. If you do not see them, check
**Dashboard settings → Annotations**.

## 4b. If you already imported the previous version

Run the import again — it overwrites in place, because the dashboard keeps the same uid and the
request uses `overwrite: true`:

```bash
cd src/Web.Monitoring/grafana
GRAFANA_URL=http://localhost:3000 GRAFANA_TOKEN=glsa_xxxxxxxx ./deploy-dashboard.sh
```

What changed, and why:

| Symptom in the previous version | Cause | Fix in this version |
|---|---|---|
| `Errors per minute by exception type` failed with `Invalid column name 'Labels'` | The query grouped by a column its CTE never selected | Grouped by `error_type`; a column-resolution check now runs over every query before the file ships |
| `API health (latest)` showed *No data* | A stat panel reduces **numeric** fields by default, so a `Status` text column has nothing to show | The tile selects its field explicitly (`fields: "/value/"`) and reads a numeric status (`1`=Healthy … `4`=Unreachable) shown through value mappings |
| A table cell reading *Unhealthy* was green | A coloured-text cell falls back to the field's base threshold colour — green — when no value mapping matches | Every status column carries mappings (Healthy green, Degraded orange, Unhealthy red, Unreachable dark red) and a neutral base colour |
| No way to see which service was down at a given time | Only the overall status was stored per target | Four new panels unpack the stored report body per check |
| `$target` was optional, so `('$target' = '' OR …)` had to make an empty variable match everything | An expression that matches nothing looks like a broken panel, not like a missing filter | The variable always has a value; the queries read `h.Target = ${target:sqlstring}`, which Grafana turns into a quoted literal |
| Every time series drew a fixed one-minute bucket | A one-minute line over a week is noise, and a six-hour line over a month is a smear | `$__timeGroupAlias(CollectedAtUtc, $__interval)`, so the range picker decides the resolution |
| Panels that read `MetricSamples` (the generated business and route rows) failed with a query error although their SQL was valid | The MSSQL target had no `rawQuery`, so Grafana built its own query from the empty builder fields instead of running `rawSql` | Every generated target sends `rawQuery: true`, and the verifier now rejects a target without it |
| A panel with a `gauge` cell and thresholds failed to render | The threshold block was handed to the cell as its `steps`, nesting a threshold object inside `steps`, where Grafana needs a list | The shared step lists are now plain lists and the verifier rejects a `steps` that is not one |
| The important site status was only visible through the dropdown, and the first row was crowded | Every health panel is target-scoped, and the default `Web.Api` hid the other sites | A **Sites** row above the overview lists all sites; the crowded timeline it replaces is gone |
| The site's own health was only visible through the API's report | The API checked the panel and the landing page too, so a marketing site being down answered 503 for the API | Each site answers for itself; the *Target* dropdown picks one and `Web.Monitoring` probes them independently |
| Nothing said how fresh the metrics scrape was | The health table had a freshness tile, the metrics table did not | *Metrics collector freshness*, one tile next to the other |

## 5. How to read the numbers

- **Counters reset when the API restarts.** `wagecore_*_total` counters count from process
  start, so they fall back to zero on every deploy. Every rate panel compares each scrape
  with the previous one and treats a decrease as a restart instead of drawing a negative
  spike.
- **Rate panels need two scrapes.** With one scrape in the range there is nothing to
  subtract, so the first point of a rate series appears one scrape interval into the window.
  Set the time range to at least a few intervals (the default is 6 hours).
- **Everything is UTC in the database** and rendered in your browser's time zone. The two
  tables are indexed on the UTC timestamp.
- **The uids are stable.** The dashboard is `wagecore-api-monitoring`, the data source is
  `wagecore-mssql`; anything you link to keeps working. Panel ids are stable too: the business
  panels are generated by `tools/build-dashboard-panels.py` from a fixed base, so a link to
  one keeps working after the dashboard is regenerated.
- **A tile titled *(range)* pins its own 30 days.** Sign-ups and revenue are read as totals
  over weeks, not over the six hours the technical panels default to, so those tiles carry a
  `timeFrom: 30d` of their own and say so in their description.
- **A business refusal is a counter, not a red line.** The API answers a refused operation
  with HTTP 200 and a failure body, so `2xx` in the technical rows includes every validation
  error, expired subscription and missing record. The business rows are where those show up:
  `wagecore_business_operations_total{operation,result}` counts them per operation and
  outcome, and *Operations and outcomes (range)* lists the whole label vocabulary.
- **Money is counted in rials** when the API accepts a receipt or records a net payable
  amount. It is a flow measure, not an accounting figure, and the counters reset when the API
  restarts like every other counter.

### Changing the resolution

The time series bucket by the dashboard's own interval, so the range picker decides the
resolution:

```sql
$__timeGroupAlias(CollectedAtUtc, $__interval)
```

`$__timeGroupAlias` expands to `$__timeGroup(...) AS time`, which is why the expression shows
up twice: aliased in the `SELECT`, bare in the `GROUP BY`. To pin a width instead — a fixed
five-minute series, say — put this in both places:

```sql
DATEADD(MINUTE, DATEDIFF(MINUTE, 0, CollectedAtUtc) / 5 * 5, 0) AS time
```

Either way a rate panel stays correct at any width, because the rate is derived from the
counter's actual movement, not from the bucket size.

### The `$target` variable

The dropdown at the top picks which site the health panels show: the API, the panel or the
landing page. Its choices come from `SELECT DISTINCT Target FROM dbo.HealthChecks`, so the
first time `Web.Monitoring` writes a row for a site, that site is in the dropdown — nothing
here names the three of them.

The queries read `h.Target = ${target:sqlstring}`. Grafana interpolates that before sending
the query, turning it into a quoted literal (`'Web.Api'`), so the filter is a plain value and
no expression has to guess what an empty variable means. Switching the variable to
multi-value keeps working: `${target:sqlstring}` then renders as a list
(`'Web.Api','Web.Ui'`), which the same expression accepts. An added benefit of the quoted form
is that a target name containing a quote cannot break out of the literal.

**Monitor freshness** and **Metrics collector freshness** are the two tiles that ignore the
variable on purpose: whether the collector is still writing is a fact about the monitor, not
about one site. The **Sites** row does the same for a different reason — *Sites (now)* and
*/health response time (every site)* deliberately show all sites at once, so a site that is
down is never a dropdown change away from being noticed.

### The annotations

Two queries draw vertical lines on every panel:

| Annotation | Marks |
|---|---|
| API restarts (red) | The moment `wagecore_process_start_time_seconds` changed, i.e. a new API process began reporting |
| Check failures (orange) | The moment a check inside a `/health` report stopped being `Healthy`, named as `Target: check` |

They are the fastest way to answer "did the deploy cause this?": line the annotation up with
the panels and the spike is either there or it is not. Both respect the time range and the
`$target` variable. To turn one off: **Dashboard settings → Annotations**.

## 6. Alert rules

Grafana-managed rules (Alerting → Alert rules → New alert rule) work well with this data.
The queries below deliberately use their own time window (`SYSUTCDATETIME()`) instead of
`$__timeFilter`, so the rule behaves the same however Grafana picks the evaluation range.
For every rule: query format **Time series**, then a *Reduce* expression (**Last**) and a
*Threshold* expression. Set **Configure no data and error handling → No Data: OK** on the
traffic rules, otherwise a quiet hour looks like a broken monitor.

| Rule | Query | Threshold | Evaluate |
|---|---|---|---|
| **Site not healthy** | A below | >= 1 | every 1m, for 2m |
| **Monitor stopped writing** | B below | > 600 | every 5m, for 0m |
| **Error rate over 5%** | C below | > 5 | every 5m, for 5m |
| **Average latency over 1s** | D below | > 1000 | every 5m, for 5m |
| **Clients throttled (429)** | E below | > 10 | every 10m, for 0m |
| **API restarted** | F below | > 0 | every 5m, for 0m |

**A - site not healthy.** Fires when any of the last three checks of one site was not
`Healthy`. Make one rule per site - each has its own address and its own failures, so one
shared rule would let a dead landing page hide an alert about the API:

```sql
SELECT SYSUTCDATETIME() AS time,
       CAST(CASE WHEN SUM(CASE WHEN Status = 'Healthy' THEN 1 ELSE 0 END) = COUNT(*) THEN 0 ELSE 1 END AS FLOAT) AS value
FROM (SELECT TOP (3) Status FROM dbo.HealthChecks WHERE Target = 'Web.Api' ORDER BY CheckedAtUtc DESC) AS recent
```

**B - monitor stopped writing.** Every other rule on this page is blind while this one is
firing, so route it to a different contact point if you can:

```sql
SELECT SYSUTCDATETIME() AS time,
       CAST(DATEDIFF(SECOND, MAX(CheckedAtUtc), SYSUTCDATETIME()) AS FLOAT) AS value
FROM dbo.HealthChecks
```

**C - error rate over 5%** (last ten minutes):

```sql
WITH samples AS (
    SELECT CollectedAtUtc, JSON_VALUE(Labels, '$.status') AS status_class, [Value],
           LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'wagecore_http_requests_total'
      AND CollectedAtUtc >= DATEADD(MINUTE, -20, SYSUTCDATETIME())
)
SELECT SYSUTCDATETIME() AS time,
       CAST(100.0 * SUM(CASE WHEN status_class = '5xx' AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END)
            / NULLIF(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END), 0) AS FLOAT) AS value
FROM samples
WHERE previous_value IS NOT NULL AND CollectedAtUtc >= DATEADD(MINUTE, -10, SYSUTCDATETIME())
```

**D - average latency over 1s** (last ten minutes, milliseconds):

```sql
WITH samples AS (
    SELECT CollectedAtUtc, MetricName, [Value],
           LAG([Value]) OVER (PARTITION BY MetricName ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName IN ('wagecore_http_request_duration_seconds_sum', 'wagecore_http_request_duration_seconds_count')
      AND CollectedAtUtc >= DATEADD(MINUTE, -20, SYSUTCDATETIME())
)
SELECT SYSUTCDATETIME() AS time,
       CAST(1000.0 * SUM(CASE WHEN MetricName = 'wagecore_http_request_duration_seconds_sum' AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END)
            / NULLIF(SUM(CASE WHEN MetricName = 'wagecore_http_request_duration_seconds_count' AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END), 0) AS FLOAT) AS value
FROM samples
WHERE previous_value IS NOT NULL AND CollectedAtUtc >= DATEADD(MINUTE, -10, SYSUTCDATETIME())
```

**E - clients throttled** (429s in the last ten minutes):

```sql
WITH samples AS (
    SELECT CollectedAtUtc, [Value],
           LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'wagecore_rate_limited_requests_total'
      AND CollectedAtUtc >= DATEADD(MINUTE, -20, SYSUTCDATETIME())
)
SELECT SYSUTCDATETIME() AS time,
       CAST(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END) AS FLOAT) AS value
FROM samples
WHERE previous_value IS NOT NULL AND CollectedAtUtc >= DATEADD(MINUTE, -10, SYSUTCDATETIME())
```

**F - API restarted** (new processes in the last ten minutes):

```sql
SELECT SYSUTCDATETIME() AS time,
       CAST(COUNT(DISTINCT [Value]) - 1 AS FLOAT) AS value
FROM dbo.MetricSamples
WHERE MetricName = 'wagecore_process_start_time_seconds'
  AND CollectedAtUtc >= DATEADD(MINUTE, -10, SYSUTCDATETIME())
```

### Business rules

Same shape as the rules above — their own window, format **Time series**, *Reduce* (**Last**),
then *Threshold*. These read the business counters, so set **No Data: OK** on the ones that
fire on an activity that may legitimately be zero.

| Rule | Query | Threshold | Evaluate |
|---|---|---|---|
| **Login codes failing** | G below | > 0 | every 5m, for 5m |
| **Sign-in failures over 30%** | H below | > 30 | every 15m, for 15m |
| **No new sign-ups for a day** | I below | < 1 | every 1h, for 0m |
| **Excel imports rejected** | J below | > 3 | every 30m, for 0m |
| **Receipts waiting with no decisions** | K below | == 0 | every 1h, for 0m |
| **Subscription gate refusals climbing** | L below | > 50 | every 1h, for 0m |
| **Payroll calculation slower than 5s** | M below | > 5000 | every 15m, for 15m |

**G - login codes failing** (bounced messages in the last ten minutes). The login code is the
only way into the product: one bounce is already a user who cannot get in.

```sql
WITH samples AS (
    SELECT CollectedAtUtc, [Value],
           LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'wagecore_business_operations_total'
      AND CollectedAtUtc >= DATEADD(MINUTE, -20, SYSUTCDATETIME())
)
SELECT SYSUTCDATETIME() AS time,
       CAST(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END) AS FLOAT) AS value
FROM samples
WHERE previous_value IS NOT NULL
  AND CollectedAtUtc >= DATEADD(MINUTE, -10, SYSUTCDATETIME())
  AND Labels LIKE '%"operation":"sms.verification_code"%'
  AND Labels LIKE '%"result":"failed"%'
```

**H - sign-in failures over 30%** (last thirty minutes). Expired, mistyped and exceeded-attempt
codes against every verification:

```sql
WITH samples AS (
    SELECT CollectedAtUtc, JSON_VALUE(Labels, '$.result') AS result, [Value],
           LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'wagecore_business_operations_total'
      AND JSON_VALUE(Labels, '$.operation') = 'otp.verify'
      AND CollectedAtUtc >= DATEADD(MINUTE, -40, SYSUTCDATETIME())
)
SELECT SYSUTCDATETIME() AS time,
       CAST(100.0 * SUM(CASE WHEN result <> 'success' AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END)
            / NULLIF(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END), 0) AS FLOAT) AS value
FROM samples
WHERE previous_value IS NOT NULL
  AND CollectedAtUtc >= DATEADD(MINUTE, -30, SYSUTCDATETIME())
```

**I - no new sign-ups for a day.** Fires on zero, while the traffic rules above still look
healthy: the funnel is broken, not quiet.

```sql
WITH samples AS (
    SELECT CollectedAtUtc, [Value],
           LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'wagecore_business_events_total'
      AND CollectedAtUtc >= DATEADD(HOUR, -25, SYSUTCDATETIME())
)
SELECT SYSUTCDATETIME() AS time,
       CAST(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END) AS FLOAT) AS value
FROM samples
WHERE previous_value IS NOT NULL
  AND CollectedAtUtc >= DATEADD(HOUR, -24, SYSUTCDATETIME())
  AND Labels LIKE '%"event":"user.registered"%'
```

**J - Excel imports rejected** (last thirty minutes). One rejected row refuses the whole file,
so a handful is a template that changed:

```sql
WITH samples AS (
    SELECT CollectedAtUtc, [Value],
           LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'wagecore_business_events_total'
      AND CollectedAtUtc >= DATEADD(MINUTE, -60, SYSUTCDATETIME())
)
SELECT SYSUTCDATETIME() AS time,
       CAST(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END) AS FLOAT) AS value
FROM samples
WHERE previous_value IS NOT NULL
  AND CollectedAtUtc >= DATEADD(MINUTE, -30, SYSUTCDATETIME())
  AND Labels LIKE '%"event":"payroll.import_rows_failed"%'
```

**K - receipts waiting with no decisions** (last three hours). Receipts arrived and nobody
approved or rejected one: the review is stuck, and the buyer is waiting.

```sql
WITH samples AS (
    SELECT CollectedAtUtc, JSON_VALUE(Labels, '$.result') AS result, [Value],
           LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'wagecore_business_operations_total'
      AND JSON_VALUE(Labels, '$.operation') = 'subscription.payment_decided'
      AND CollectedAtUtc >= DATEADD(HOUR, -4, SYSUTCDATETIME())
), movements AS (
    SELECT
        SUM(CASE WHEN result = 'approved' AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END) AS approved,
        SUM(CASE WHEN result = 'rejected' AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END) AS rejected
    FROM samples
    WHERE previous_value IS NOT NULL
      AND CollectedAtUtc >= DATEADD(HOUR, -3, SYSUTCDATETIME())
)
SELECT SYSUTCDATETIME() AS time,
       CAST(
           CASE WHEN (SELECT COUNT(*) FROM dbo.MetricSamples
                      WHERE MetricName = 'wagecore_business_operations_total'
                        AND JSON_VALUE(Labels, '$.operation') = 'subscription.payment_submitted'
                        AND CollectedAtUtc >= DATEADD(HOUR, -3, SYSUTCDATETIME())) > 1
                 AND approved + rejected = 0
                THEN 0 ELSE 1 END AS FLOAT) AS value
FROM movements
```

**L - subscription gate refusals climbing** (last hour). Users hitting "your subscription is
not active" is what churn looks like from inside: a wave of expiries or a renewal that broke.

```sql
WITH samples AS (
    SELECT CollectedAtUtc, [Value],
           LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'wagecore_requests_blocked_total'
      AND CollectedAtUtc >= DATEADD(HOUR, -2, SYSUTCDATETIME())
)
SELECT SYSUTCDATETIME() AS time,
       CAST(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END) AS FLOAT) AS value
FROM samples
WHERE previous_value IS NOT NULL
  AND CollectedAtUtc >= DATEADD(HOUR, -1, SYSUTCDATETIME())
  AND Labels LIKE '%"gate":"subscription_inactive"%'
```

**M - payroll calculation slower than 5s** (last fifteen minutes, milliseconds). Payroll runs
on the same small container as everything else, and a calculation that suddenly takes seconds
is the first sign of the box being too small:

```sql
WITH samples AS (
    SELECT CollectedAtUtc, MetricName, [Value],
           LAG([Value]) OVER (PARTITION BY MetricName ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName IN ('wagecore_business_operation_duration_seconds_sum',
                         'wagecore_business_operation_duration_seconds_count')
      AND JSON_VALUE(Labels, '$.operation') = 'payroll.calculate'
      AND CollectedAtUtc >= DATEADD(MINUTE, -30, SYSUTCDATETIME())
)
SELECT SYSUTCDATETIME() AS time,
       CAST(1000.0 * SUM(CASE WHEN MetricName = 'wagecore_business_operation_duration_seconds_sum'
                              AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END)
            / NULLIF(SUM(CASE WHEN MetricName = 'wagecore_business_operation_duration_seconds_count'
                              AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END), 0) AS FLOAT) AS value
FROM samples
WHERE previous_value IS NOT NULL
  AND CollectedAtUtc >= DATEADD(MINUTE, -15, SYSUTCDATETIME())
```

Rules need somewhere to go: **Alerting → Contact points** (email, Telegram, Slack, a webhook)
and a **notification policy** that routes them. Nothing is provisioned for alerting here,
because the destination is a decision, not a default.

## 7. When a panel says "No data"

| Symptom | Likely cause |
|---|---|
| Every panel is empty | The monitor is not running, or it writes to another database. Check `Monitor freshness` and `Monitoring:ConnectionString`. |
| Time series panels empty, tiles filled | The range is shorter than two scrapes. Widen it, or shorten `IntervalSeconds`. |
| One stat tile shows *No data* after you edited it | A stat panel reduces numeric fields only. Either return a number, or set **Value options → Fields** to `All fields` / a regex (this dashboard uses `fields: "/value/"`). |
| A table cell has the wrong colour | A coloured-text cell uses the field's value mappings; with no mapping it falls back to the base threshold colour. Add a mapping for each value under **Value mappings**, and set the base colour to `Text`. |
| Connection test fails | `encrypt` in the data source: `disable` for a local/development server without a certificate, `true` for a host with a real one. |
| Panels show text values instead of numbers | A decimal column came back as text. The dashboard casts every computed value to `FLOAT`; a query you add yourself should do the same. |
| A rate panel is empty at the left edge of the range | The first scrape in the range has no previous sample to subtract. Widen the range by one interval. |
| The dashboard imports but every panel says "Datasource wagecore-mssql was not found" | Imported by hand without the provisioned data source. Run `deploy-dashboard.sh`, which rewrites the uid to the data source you actually have. |

## 8. Keeping this folder working

- The dashboard JSON is the source of truth. Edit it in the UI and export it back
  (**Share → Export → Save to file → overwrite**), or set `allowUiUpdates: false` in
  `provisioning/dashboards/dashboards.yml` and treat the file as read-only.
- These files ship with the repository and are **not** part of any build or deploy: the
  monitor is standalone, and neither `ci.yml` nor `publish-release.yml` touches it.
- The data source uid `wagecore-mssql` is referenced by every panel. Change it in
  `provisioning/datasources/mssql.yml` and in the dashboard together, or keep it.
- The business, routing and debugging panels are **generated**: run
  `python3 src/Web.Monitoring/grafana/tools/build-dashboard-panels.py` after changing one, and
  `python3 src/Web.Monitoring/grafana/tools/verify-dashboard.py` to check the result. The
  build script owns every panel whose id is 100 or higher and leaves the rest of the dashboard
  alone, so editing those panels in the Grafana UI is pointless — the next run overwrites
  them. Everything below id 100 is still yours to edit and export as usual.
- The verify script checks the things a JSON edit breaks silently: overlapping panels, ids
  that collide, a query that no longer parses as T-SQL, a panel that reads a metric family
  `/metrics` does not render, a stat panel that lost its value column, a row that is not 24
  columns wide. Run it in the same commit as any dashboard change. It uses sqlglot when it is
  installed and skips that one check when it is not.
