# Grafana

Dashboards for the data the monitor writes. This folder reads **only the monitor's own databases** —
never a monitored application's database. The monitor never connects to an application's database
either; it asks the application's HTTP endpoints and stores the answers. The same rule applies here.

## What the dashboard reads

The monitor keeps three layers, and the point of the second one is that the first can be thrown away:

| Layer | Table | Lifetime |
| --- | --- | --- |
| Raw samples | `dbo.MetricSamples`, `dbo.HealthChecks` | Hours to days, per retention rule |
| Summaries | `dbo.MetricRollups`, `dbo.HealthRollups` | Weeks to a year |
| The monitor's journal | `dbo.MaintenanceRuns` | Same as the summaries |

`grafana/dashboards/monitoring-rollup.json` reads the **summaries and the journal**, not the raw
tables. That is deliberate. A dashboard over raw rows looks perfect for a week and then silently
starts losing data as the retention rules delete it — the worst kind of blank chart, because it
looks like nothing is happening rather than like something has been cleaned up. The raw tables are
still there for anyone who wants them; the shipped dashboard is not pinned to them.

Every panel carries a `description` saying what it is for and what would make it lie. Open the JSON
before editing it: the queries are the same bucket arithmetic the storage engine uses
(`DATEADD`/`DATEDIFF` against `2000-01-01`), so a hand-edited query and the engine's own buckets can
drift apart, and a chart that disagrees with the database is worse than no chart.

## One database per project

Each monitored project has its own SQL Server database, so filling up one project takes that
project's charts down and no other. Grafana follows the same shape: one datasource per database, and
the dashboard's first variable (`DS`) picks which one it is showing.

To add a second project, add a second block to `.env` and a matching entry in
`provisioning/datasources/mssql.yml`. Nothing else changes.

## Running it

```bash
cd grafana
cp .env.example .env    # then fill in the values
docker compose up -d
```

Grafana comes up on `http://localhost:3000`. The dashboards folder is mounted read-only from this
repository, so editing a JSON file here and reloading is how a dashboard changes — and a container
restart cannot lose a dashboard that was drawn by hand in the browser.

`.env` is git-ignored and `grafana/.gitignore` says so. **Never put a password in `docker-compose.yml`
or in a provisioning yml file** — those are committed, and this repository is public. The compose
file passes credentials through from the environment.

## Before committing

```bash
python3 grafana/tools/verify-dashboards.py
```

It fails a build for: a panel with no query, a query against a table the monitor never creates, a
`$variable` that was never declared, two panels sharing an id, a provisioning file with a literal
password, or a `.gitignore` that stopped ignoring `.env`. Each of those produces an empty panel
rather than an error, which is why they are checked here instead of in a browser.

The dashboard is also checked in CI on every push.