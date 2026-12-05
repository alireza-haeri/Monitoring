#!/usr/bin/env python3
"""Turns the exported Miqat dashboard into the one this repository can defend.

The export at the repository root was written against the raw tables alone. That is the
single decision everything else in this file follows from, because the monitor deletes raw
rows on a schedule:

    *_process_*  and *_uptime_seconds   raw 1 hour,    rollup 60 min for 2 days
    *_db_*                               raw 6 hours,   rollup 15 min for 7 days, 60 min for 60 days
    *_business_*                         raw 48 hours,  rollup 5 min for 14 days
    everything else                      raw 24 hours,  rollup 60 min for 30 days

A panel asking for two days of a metric kept for one hour is not slow, it is wrong: the
chart draws whatever happened to survive, and the survivor set shrinks every hour.

At the same time, reading dbo.MetricRollups *alone* fails in the opposite direction on a
24-hour window: compaction only moves rows into dbo.MetricRollups once they outlive their
raw retention, so for a metric kept raw for 24 hours (such as HTTP request latency) there
are zero rollup rows inside the last 24 hours, and for a *_db_* metric the most recent six
hours have not been rolled up yet.

The durable queries here therefore combine both layers cleanly without overlap:

    - dbo.MetricRollups for BucketStartUtc < MIN(MetricSamples.CollectedAtUtc)
      (the summarised history that has already aged out of raw), UNION ALL
    - dbo.MetricSamples for everything since (the live tail that has not yet been rolled up).

CompactionEngine deletes each raw span immediately after committing its rollups, so
MIN(CollectedAtUtc) is an index-seek boundary (IX_MetricSamples_MetricName) that picks up
right where the rollup layer ends, whether the viewer selects 1 hour, 24 hours, or 7 days.

Run:  python3 ai/tools/fix-miqat-dashboard.py <input.json> <output.json>
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

ROLLUP_BUCKET = 60

# --------------------------------------------------------------------------- SQL fragments

def percentile_sql(metric: str, quantile: str, why: str) -> str:
    """A percentile over both the rollup history and the live raw tail.

    Reading dbo.MetricRollups alone leaves catch-all (24h raw) percentiles empty on the
    default Last 24 hours window because nothing in the window is old enough to have been
    rolled up yet. Reading dbo.MetricSamples alone loses everything older than raw retention
    on multi-day windows. Splitting at MIN(MetricSamples.CollectedAtUtc) avoids double
    counting while answering accurately over any range.

    growth.observations for a given ``le`` is the growth of that bucket's cumulative counter
    summed over the range, which is the number of requests in the range at or below that
    boundary. total is the ``+Inf`` bucket, which is the whole population. The smallest
    boundary whose count reaches the quantile is therefore the answer, and no second
    cumulative sum is needed - summing already-cumulative values is what the export did, and
    it inflated every result.
    """
    return f"""{why}
-- Combines dbo.MetricRollups (one-hour summaries for everything already compacted) with
-- dbo.MetricSamples (the live tail that has not yet outlived its raw retention). On a 24h
-- view of a 24h-raw metric the rollup half returns nothing and the raw tail answers; on a
-- 7d view or a 6h-raw *_db_* metric both halves meet at MIN(CollectedAtUtc) with no overlap.
--
-- The +Inf bucket is picked by its text rather than by a failed cast. TRY_CAST('+Inf' AS FLOAT)
-- does return NULL on SQL Server, and the export relied on that to find the population, but a
-- panel whose correctness rests on a conversion refusing to succeed is one upgrade away from
-- silently returning nothing.
--
-- When the quantile falls above the largest finite bucket there is no number to report and
-- this returns no data at all. That is the honest answer, not a broken panel: the buckets say
-- the request was slower than the last boundary, and no boundary in between exists to name.
WITH raw_floor AS (
    SELECT ISNULL(MIN(CollectedAtUtc), CAST('9999-12-31' AS DATETIME2)) AS cutoff
    FROM dbo.MetricSamples
    WHERE MetricName = '{metric}'
),
rollup_growth AS (
    SELECT
        JSON_VALUE(Labels, '$.le') AS le_text,
        CASE WHEN ValueLast >= ValueFirst THEN ValueLast - ValueFirst ELSE ValueLast END AS delta
    FROM dbo.MetricRollups, raw_floor
    WHERE MetricName = '{metric}'
      AND BucketMinutes = {ROLLUP_BUCKET}
      AND $__timeFilter(BucketStartUtc)
      AND BucketStartUtc < raw_floor.cutoff
),
raw_samples AS (
    SELECT
        CollectedAtUtc,
        JSON_VALUE(Labels, '$.le') AS le_text,
        [Value],
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = '{metric}'
      AND $__timeFilter(CollectedAtUtc)
),
growth AS (
    SELECT le_text, delta FROM rollup_growth
    UNION ALL
    SELECT
        le_text,
        CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END AS delta
    FROM raw_samples
    WHERE previous_value IS NOT NULL
),
buckets AS (
    SELECT
        le_text,
        TRY_CAST(le_text AS FLOAT) AS upper_bound,
        SUM(delta) AS observations
    FROM growth
    GROUP BY le_text, TRY_CAST(le_text AS FLOAT)
),
total AS (
    SELECT NULLIF(SUM(observations), 0) AS all_observations
    FROM buckets
    WHERE le_text = '+Inf'
)
SELECT CAST((
    SELECT TOP (1) upper_bound
    FROM buckets, total
    WHERE upper_bound IS NOT NULL
      AND observations >= {quantile} * total.all_observations
    ORDER BY upper_bound
) AS FLOAT) AS value"""


def counter_rate_sql(metric: str, series: str, why: str) -> str:
    """A per-minute counter rate over both the rollup history and the live raw tail.

    Rollup rows are 60-minute summaries (one distinct BucketStartUtc per hour per series, so
    every hour has span_minutes = 60). Raw buckets divide by the actual span between the
    earliest previous_at and latest CollectedAtUtc in the group (falling back to
    $__interval_ms / 60000.0 when only one timestamp exists), so both layers combine cleanly
    even at the boundary bucket when $__interval >= 1h.
    """
    return f"""{why}
-- Reads dbo.MetricRollups (everything older than the raw retention cutoff) plus the live
-- tail in dbo.MetricSamples so the most recent six hours of *_db_* metrics are visible
-- immediately alongside multi-day history.
WITH raw_floor AS (
    SELECT ISNULL(MIN(CollectedAtUtc), CAST('9999-12-31' AS DATETIME2)) AS cutoff
    FROM dbo.MetricSamples
    WHERE MetricName = '{metric}'
),
rollup_per_hour AS (
    SELECT
        $__timeGroup(BucketStartUtc, $__interval) AS bucket_at,
        BucketStartUtc,
        {series} AS series_name,
        SUM(CASE WHEN ValueLast >= ValueFirst THEN ValueLast - ValueFirst ELSE ValueLast END) AS delta
    FROM dbo.MetricRollups, raw_floor
    WHERE MetricName = '{metric}'
      AND BucketMinutes = {ROLLUP_BUCKET}
      AND $__timeFilter(BucketStartUtc)
      AND BucketStartUtc < raw_floor.cutoff
    GROUP BY $__timeGroup(BucketStartUtc, $__interval), BucketStartUtc, {series}
),
raw_samples AS (
    SELECT
        CollectedAtUtc,
        {series} AS series_name,
        [Value],
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value,
        LAG(CollectedAtUtc) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_at
    FROM dbo.MetricSamples
    WHERE MetricName = '{metric}'
      AND $__timeFilter(CollectedAtUtc)
),
raw_per_bucket AS (
    SELECT
        $__timeGroup(CollectedAtUtc, $__interval) AS bucket_at,
        series_name,
        SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END) AS delta,
        CAST(DATEDIFF(SECOND, MIN(previous_at), MAX(CollectedAtUtc)) / 60.0 AS FLOAT) AS span_minutes
    FROM raw_samples
    WHERE previous_value IS NOT NULL
    GROUP BY $__timeGroup(CollectedAtUtc, $__interval), series_name
),
combined AS (
    SELECT
        bucket_at,
        series_name,
        SUM(delta) AS delta,
        CAST(COUNT(*) * {ROLLUP_BUCKET}.0 AS FLOAT) AS span_minutes
    FROM rollup_per_hour
    GROUP BY bucket_at, series_name
    UNION ALL
    SELECT
        bucket_at,
        series_name,
        delta,
        CASE WHEN span_minutes > 0 THEN span_minutes ELSE $__interval_ms / 60000.0 END AS span_minutes
    FROM raw_per_bucket
)
SELECT
    bucket_at AS time,
    series_name AS metric,
    CAST(SUM(delta) / NULLIF(SUM(span_minutes), 0) AS FLOAT) AS value
FROM combined
GROUP BY bucket_at, series_name
ORDER BY 1"""


def gauge_sql(names: list[str], case: str, why: str) -> str:
    """A gauge over both the rollup history and the live last hour in MetricSamples."""
    joined = ", ".join(f"'{n}'" for n in names)
    return f"""{why}
-- Reads dbo.MetricRollups for history beyond the one-hour raw window and dbo.MetricSamples
-- for the live last hour so the chart never trails behind by up to an hour.
WITH raw_floor AS (
    SELECT ISNULL(MIN(CollectedAtUtc), CAST('9999-12-31' AS DATETIME2)) AS cutoff
    FROM dbo.MetricSamples
    WHERE MetricName IN ({joined})
),
combined AS (
    SELECT
        BucketStartUtc AS ts,
        {case} AS metric,
        CAST(ValueAvg AS FLOAT) AS reading
    FROM dbo.MetricRollups, raw_floor
    WHERE MetricName IN ({joined})
      AND BucketMinutes = {ROLLUP_BUCKET}
      AND $__timeFilter(BucketStartUtc)
      AND BucketStartUtc < raw_floor.cutoff
    UNION ALL
    SELECT
        CollectedAtUtc AS ts,
        {case} AS metric,
        CAST([Value] AS FLOAT) AS reading
    FROM dbo.MetricSamples
    WHERE MetricName IN ({joined})
      AND $__timeFilter(CollectedAtUtc)
)
SELECT
    $__timeGroupAlias(ts, $__interval),
    metric,
    CAST(AVG(reading) AS FLOAT) AS value
FROM combined
GROUP BY $__timeGroup(ts, $__interval), metric
ORDER BY 1"""


# --------------------------------------------------------------------------- the fixes

def set_sql(element: dict, sql: str) -> None:
    queries = element["spec"]["data"]["spec"]["queries"]
    queries[0]["spec"]["query"]["spec"]["rawSql"] = sql


def append_to_sql(element: dict, needle: str, replacement: str) -> None:
    queries = element["spec"]["data"]["spec"]["queries"]
    query = queries[0]["spec"]["query"]["spec"]
    if needle not in query["rawSql"]:
        raise SystemExit(f"expected {needle!r} in a query and did not find it")
    query["rawSql"] = query["rawSql"].replace(needle, replacement, 1)


def thresholds(element: dict, steps: list[tuple[str, int]]) -> None:
    defaults = element["spec"]["vizConfig"]["spec"]["fieldConfig"]["defaults"]
    defaults["thresholds"] = {
        "mode": "absolute",
        "steps": [{"color": colour, "value": value} for colour, value in steps],
    }


def neutral(element: dict) -> None:
    """One base step and nothing else.

    A counter that has never been zero is not an incident. The export gave eight of them
    green-at-0/orange-at-1, which on a two day range is orange permanently: the colour was
    reporting that the range contained a request rather than anything an operator should do.
    A real threshold needs the volume this site actually sees, which is not knowable from
    here, so these are left uncoloured rather than given a number that would cry wolf.
    """
    thresholds(element, [("green", 0)])


def main() -> int:
    source, target = Path(sys.argv[1]), Path(sys.argv[2])
    dashboard = json.loads(source.read_text(encoding="utf-8"))
    spec = dashboard["spec"]
    elements = spec["elements"]

    def element(name: str) -> dict:
        return elements[name]

    # ---- 1. the percentiles & HTTP average: read both layers without overlap ----------------
    set_sql(element("panel-14"), percentile_sql(
        "miqat_http_request_duration_seconds_bucket", "0.5",
        "-- The middle of the distribution: what a typical request costs. The average is in the\n"
        "-- panel beside it; the two together are what a user actually experiences."))
    set_sql(element("panel-15"), percentile_sql(
        "miqat_http_request_duration_seconds_bucket", "0.95",
        "-- The tail the budget is written against. A p95 far above p50 is a handful of slow\n"
        "-- requests, which is a different bug from everything being slow."))
    set_sql(element("panel-16"), percentile_sql(
        "miqat_http_request_duration_seconds_bucket", "0.99",
        "-- The worst 1%. If this is close to p95 the shape is uniform; a long way apart means a\n"
        "-- few pathological requests, and the bucketed boundaries say how pathological."))
    set_sql(element("panel-17"), f"""-- Mean seconds per request over the range, from histogram growth across both the rollup
-- history and the live raw tail so it always spans the same range as p50, p95, and p99.
WITH raw_floor AS (
    SELECT ISNULL(MIN(CollectedAtUtc), CAST('9999-12-31' AS DATETIME2)) AS cutoff
    FROM dbo.MetricSamples
    WHERE MetricName IN ('miqat_http_request_duration_seconds_sum', 'miqat_http_request_duration_seconds_count')
),
rollup_growth AS (
    SELECT
        MetricName,
        CASE WHEN ValueLast >= ValueFirst THEN ValueLast - ValueFirst ELSE ValueLast END AS delta
    FROM dbo.MetricRollups, raw_floor
    WHERE MetricName IN ('miqat_http_request_duration_seconds_sum', 'miqat_http_request_duration_seconds_count')
      AND BucketMinutes = {ROLLUP_BUCKET}
      AND $__timeFilter(BucketStartUtc)
      AND BucketStartUtc < raw_floor.cutoff
),
raw_samples AS (
    SELECT
        MetricName,
        [Value],
        LAG([Value]) OVER (PARTITION BY MetricName, Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName IN ('miqat_http_request_duration_seconds_sum', 'miqat_http_request_duration_seconds_count')
      AND $__timeFilter(CollectedAtUtc)
),
growth AS (
    SELECT MetricName, delta FROM rollup_growth
    UNION ALL
    SELECT
        MetricName,
        CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END AS delta
    FROM raw_samples
    WHERE previous_value IS NOT NULL
)
SELECT CAST(SUM(CASE WHEN MetricName = 'miqat_http_request_duration_seconds_sum' THEN delta ELSE 0 END)
            / NULLIF(SUM(CASE WHEN MetricName = 'miqat_http_request_duration_seconds_count' THEN delta ELSE 0 END), 0) AS FLOAT) AS value
FROM growth""")
    set_sql(element("panel-24"), percentile_sql(
        "miqat_db_command_duration_seconds_bucket", "0.95",
        "-- The tail of database time. Slow queries sit here long before they move the average.\n"
        "-- This panel used to compute the percentile from a second cumulative sum over values\n"
        "-- that were already cumulative, against a denominator that was the sum of those\n"
        "-- cumulative counts rather than the request count. Every result was too large."))

    # ---- 2. the database row: six hours of raw rows + 60 days of rollups -------------------
    set_sql(element("panel-21"), counter_rate_sql(
        "miqat_db_commands_total",
        "JSON_VALUE(Labels, '$.kind')",
        "-- Round trips to SQL Server per minute, split by verb. The shape of the load: reads\n"
        "-- (SELECT) against writes (INSERT/UPDATE/MERGE) against stored work (EXEC)."))
    set_sql(element("panel-22"), counter_rate_sql(
        "miqat_db_failures_total",
        "CONCAT(JSON_VALUE(Labels, '$.kind'), ' / ', JSON_VALUE(Labels, '$.type'))",
        "-- Failures by verb and exception type. A deadlock is broken out separately below,\n"
        "-- because it is a fact about concurrency rather than about one bad query."))
    set_sql(element("panel-23"), f"""-- Mean seconds SQL Server spends per command, per verb. The API's own
-- response time is mostly this chart plus the network.
-- Reads both dbo.MetricRollups (history) and dbo.MetricSamples (last 6h live tail) because
-- a ratio of sum growth over count growth stays exact across both layers.
WITH raw_floor AS (
    SELECT ISNULL(MIN(CollectedAtUtc), CAST('9999-12-31' AS DATETIME2)) AS cutoff
    FROM dbo.MetricSamples
    WHERE MetricName IN ('miqat_db_command_duration_seconds_sum', 'miqat_db_command_duration_seconds_count')
),
rollup_growth AS (
    SELECT
        BucketStartUtc AS ts,
        MetricName,
        JSON_VALUE(Labels, '$.kind') AS series_name,
        CASE WHEN ValueLast >= ValueFirst THEN ValueLast - ValueFirst ELSE ValueLast END AS delta
    FROM dbo.MetricRollups, raw_floor
    WHERE MetricName IN ('miqat_db_command_duration_seconds_sum', 'miqat_db_command_duration_seconds_count')
      AND BucketMinutes = {ROLLUP_BUCKET}
      AND $__timeFilter(BucketStartUtc)
      AND BucketStartUtc < raw_floor.cutoff
),
raw_samples AS (
    SELECT
        CollectedAtUtc AS ts,
        MetricName,
        JSON_VALUE(Labels, '$.kind') AS series_name,
        [Value],
        LAG([Value]) OVER (PARTITION BY MetricName, Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName IN ('miqat_db_command_duration_seconds_sum', 'miqat_db_command_duration_seconds_count')
      AND $__timeFilter(CollectedAtUtc)
),
growth AS (
    SELECT ts, MetricName, series_name, delta FROM rollup_growth
    UNION ALL
    SELECT
        ts,
        MetricName,
        series_name,
        CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END AS delta
    FROM raw_samples
    WHERE previous_value IS NOT NULL
),
rates AS (
    SELECT
        $__timeGroup(ts, $__interval) AS bucket_at,
        series_name,
        SUM(CASE WHEN MetricName = 'miqat_db_command_duration_seconds_sum' THEN delta ELSE 0 END) AS sum_growth,
        SUM(CASE WHEN MetricName = 'miqat_db_command_duration_seconds_count' THEN delta ELSE 0 END) AS count_growth
    FROM growth
    GROUP BY $__timeGroup(ts, $__interval), series_name
)
SELECT
    bucket_at AS time,
    series_name AS metric,
    CAST(sum_growth / NULLIF(count_growth, 0) AS FLOAT) AS value
FROM rates
ORDER BY 1""")
    append_to_sql(
        element("panel-25"),
        "SELECT CAST(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END) AS FLOAT) AS value",
        "SELECT CAST(ISNULL(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END), 0) AS FLOAT) AS value",
    )
    set_sql(element("panel-26"), f"""-- The whole vocabulary of command kinds in the range, with how each ended. This is
-- the table to read when a line label above is not what you expected.
-- Reads both dbo.MetricRollups and dbo.MetricSamples so the last six hours are included.
WITH raw_floor AS (
    SELECT ISNULL(MIN(CollectedAtUtc), CAST('9999-12-31' AS DATETIME2)) AS cutoff
    FROM dbo.MetricSamples
    WHERE MetricName = 'miqat_db_commands_total'
),
rollup_growth AS (
    SELECT
        JSON_VALUE(Labels, '$.kind') AS kind,
        CASE WHEN ValueLast >= ValueFirst THEN ValueLast - ValueFirst ELSE ValueLast END AS delta
    FROM dbo.MetricRollups, raw_floor
    WHERE MetricName = 'miqat_db_commands_total'
      AND BucketMinutes = {ROLLUP_BUCKET}
      AND $__timeFilter(BucketStartUtc)
      AND BucketStartUtc < raw_floor.cutoff
),
raw_samples AS (
    SELECT
        JSON_VALUE(Labels, '$.kind') AS kind,
        [Value],
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'miqat_db_commands_total'
      AND $__timeFilter(CollectedAtUtc)
),
growth AS (
    SELECT kind, delta FROM rollup_growth
    UNION ALL
    SELECT
        kind,
        CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END AS delta
    FROM raw_samples
    WHERE previous_value IS NOT NULL
)
SELECT
    kind AS [Kind],
    CAST(SUM(delta) AS FLOAT) AS [Commands]
FROM growth
GROUP BY kind
ORDER BY [Commands] DESC""")

    # ---- 3. the capacity row: one hour of raw rows, and a restart mark ----------------------
    set_sql(element("panel-60"), gauge_sql(
        ["miqat_process_working_set_bytes", "miqat_process_managed_bytes"],
        "CASE MetricName WHEN 'miqat_process_working_set_bytes' THEN 'working set' ELSE 'managed heap' END",
        "-- Process memory as a level, sampled once a minute. The two lines together say whether\n"
        "-- growth is the GC heap or native allocations - a difference that decides what to do."))
    set_sql(element("panel-61"), gauge_sql(
        ["miqat_process_threads", "miqat_process_handles"],
        "CASE MetricName WHEN 'miqat_process_threads' THEN 'threads' ELSE 'handles' END",
        "-- Two numbers that only ever matter when they climb. Handles growing without bound\n"
        "-- is a leak of sockets or files; threads growing is work piling up behind a lock."))
    set_sql(element("panel-62"), f"""-- How many restarts happened in the range: rollup hours where uptime fell, plus any
-- drop seen in the live last hour. A restart resets every counter on this dashboard, so the
-- number explains a discontinuity elsewhere rather than being one itself.
WITH raw_floor AS (
    SELECT ISNULL(MIN(CollectedAtUtc), CAST('9999-12-31' AS DATETIME2)) AS cutoff
    FROM dbo.MetricSamples
    WHERE MetricName = 'miqat_uptime_seconds'
),
raw_samples AS (
    SELECT
        [Value],
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'miqat_uptime_seconds'
      AND $__timeFilter(CollectedAtUtc)
),
counts AS (
    SELECT COUNT(*) AS cnt
    FROM dbo.MetricRollups, raw_floor
    WHERE MetricName = 'miqat_uptime_seconds'
      AND BucketMinutes = {ROLLUP_BUCKET}
      AND $__timeFilter(BucketStartUtc)
      AND BucketStartUtc < raw_floor.cutoff
      AND ValueLast < ValueFirst
    UNION ALL
    SELECT COUNT(*) AS cnt
    FROM raw_samples
    WHERE previous_value IS NOT NULL
      AND [Value] < previous_value
)
SELECT CAST(SUM(cnt) AS FLOAT) AS value
FROM counts""")

    for annotation in spec.get("annotations") or []:
        annotation_spec = annotation.get("spec") or {}
        if annotation_spec.get("name") != "API restarts":
            continue
        query_spec = annotation_spec["query"]["spec"]
        query_spec["rawSql"] = f"""-- Marks every restart on every panel: the uptime gauge only falls when a new
-- process starts reporting. Every counter on this dashboard resets with it.
-- Reads both the one-hour rollups and the live raw hour so a recent restart shows at once.
WITH raw_floor AS (
    SELECT ISNULL(MIN(CollectedAtUtc), CAST('9999-12-31' AS DATETIME2)) AS cutoff
    FROM dbo.MetricSamples
    WHERE MetricName = 'miqat_uptime_seconds'
),
raw_samples AS (
    SELECT
        CollectedAtUtc,
        [Value],
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'miqat_uptime_seconds'
      AND $__timeFilter(CollectedAtUtc)
)
SELECT
    BucketStartUtc AS time,
    'Miqat API restarted' AS text
FROM dbo.MetricRollups, raw_floor
WHERE MetricName = 'miqat_uptime_seconds'
  AND BucketMinutes = {ROLLUP_BUCKET}
  AND $__timeFilter(BucketStartUtc)
  AND BucketStartUtc < raw_floor.cutoff
  AND ValueLast < ValueFirst
UNION ALL
SELECT
    CollectedAtUtc AS time,
    'Miqat API restarted' AS text
FROM raw_samples
WHERE previous_value IS NOT NULL
  AND [Value] < previous_value
ORDER BY 1"""

    # ---- 4. the Site variable has to mean something ----------------------------------------
    # It was declared, always visible, refreshed on every time-range change, and read by one
    # panel out of fifty six. Availability mixed every site into a single number while its own
    # comment claimed a per-site figure; the timeline drew every site's dependencies at once.
    append_to_sql(element("panel-2"),
                  "WHERE $__timeFilter(CheckedAtUtc)",
                  "WHERE $__timeFilter(CheckedAtUtc)\n  AND Target = ${target:sqlstring}")
    element("panel-2")["spec"]["description"] = (
        "Share of the selected site's health checks that were Healthy over the range. Degraded "
        "counts as time not served: the API answered, but with a 503 for whoever was watching. "
        "This follows the Site selector above; the table beside it deliberately does not, "
        "because comparing sites is the reason it exists.")
    append_to_sql(element("panel-5"),
                  "WHERE $__timeFilter(h.CheckedAtUtc)",
                  "WHERE $__timeFilter(h.CheckedAtUtc)\n      AND h.Target = ${target:sqlstring}")

    # ---- 5. freshness has to notice a collector that stopped writing ------------------------
    # It read dbo.MetricSamples alone. A host whose metric scrape is off but whose health probes
    # still run reported nothing at all, which is the reassuring answer to the question the
    # panel exists to ask.
    set_sql(element("panel-4"), """-- How long ago the newest sample arrived from either table. This is the panel to look at
-- before believing any other panel: a collector that stopped writing leaves every chart above
-- it looking calm. It therefore reads its own 24 hours rather than the selected range - a
-- range of "last 15 minutes" with no samples would report the reassuring nothing instead of
-- the problem.
-- Both tables, because they are written by different collectors. A host with the metric scrape
-- switched off and the health probes still running has a fresh HealthChecks row and an old
-- MetricSamples row, and reading only the second one answers "never" about a monitor that is
-- in fact working. Each inner MAX returns exactly one row, so the outer MAX picks the newer of
-- the two without any grouping.
SELECT CAST(DATEDIFF(SECOND,
    (SELECT MAX(most_recent) FROM (
        SELECT MAX(CollectedAtUtc) AS most_recent
        FROM dbo.MetricSamples
        WHERE CollectedAtUtc > DATEADD(hour, -24, SYSUTCDATETIME())
        UNION ALL
        SELECT MAX(CheckedAtUtc) AS most_recent
        FROM dbo.HealthChecks
        WHERE CheckedAtUtc > DATEADD(hour, -24, SYSUTCDATETIME())
     ) AS per_table),
    SYSUTCDATETIME()) / 60.0 AS FLOAT) AS value""")

    # ---- 6. colour that reports something --------------------------------------------------
    for name in ("panel-33", "panel-34", "panel-35", "panel-36",
                 "panel-41", "panel-42", "panel-43", "panel-44"):
        neutral(element(name))
    thresholds(element("panel-17"), [("green", 0), ("orange", 1), ("red", 5)])
    element("panel-17")["spec"]["description"] = (
        "Mean seconds per request over the range, from histogram growth. Kept beside the "
        "quantiles on purpose: a mean that disagrees with its own p50 is a heavy tail. "
        "Coloured on the same seconds scale as the p95 and p99 above it, which the export left "
        "with a single step and therefore no colour at all.")

    # ---- 7. the range has to be one the raw layer can actually answer ----------------------
    spec["timeSettings"]["from"] = "now-24h"

    # ---- 8. the selector's label, live targets, and current default ------------------------
    target_query = (
        "SELECT DISTINCT Target FROM dbo.HealthChecks "
        "WHERE CheckedAtUtc > DATEADD(day, -7, SYSUTCDATETIME()) ORDER BY Target"
    )
    for variable in spec.get("variables") or []:
        variable_spec = variable.get("spec") or {}
        if variable_spec.get("name") == "target":
            variable_spec["label"] = "Site (health panels)"
            variable_spec["current"] = {"text": "api", "value": "api"}
            variable_spec["definition"] = target_query
            ((variable_spec.get("query") or {}).get("spec") or {})["__legacyStringValue"] = target_query

    # ---- 9. four rows left a gutter down their right edge ----------------------------------
    rows = spec["layout"]["spec"]["rows"]

    def item_of(row: dict, name: str) -> dict:
        for item in row["spec"]["layout"]["spec"]["items"]:
            if ((item["spec"].get("element") or {}).get("name")) == name:
                return item["spec"]
        raise SystemExit(f"{name} is not in the row")

    # Database: panel-23 ran eight rows deep beside two six-row panels, so the last two lines
    # of the row were half empty.
    item_of(rows[3], "panel-24")["height"] = 8
    item_of(rows[3], "panel-25")["height"] = 8

    # Teaching and finance: the same shape one row lower.
    item_of(rows[6], "panel-46")["height"] = 6

    # SMS: the provider column stopped three rows above the two under it.
    item_of(rows[7], "panel-54")["height"] = 9

    # Quality gates: panel-63 ran eight rows beside a six-row panel.
    item_of(rows[8], "panel-62")["height"] = 8

    # ---- 10. the reading order the dashboard argues for, in the order it is drawn ----------
    # "Start here" explains how to read every row above it and was the last thing on the page,
    # fifteen units tall.
    notes_row = next(
        (index for index, row in enumerate(rows)
         if any(((item["spec"].get("element") or {}).get("name")) == "panel-65"
                for item in row["spec"]["layout"]["spec"]["items"])),
        None)
    if notes_row is not None:
        row = rows.pop(notes_row)
        for item in row["spec"]["layout"]["spec"]["items"]:
            if ((item["spec"].get("element") or {}).get("name")) == "panel-65":
                item["spec"]["height"] = 10
        row["spec"]["title"] = "Start here"
        rows.insert(0, row)

    target.write_text(json.dumps(dashboard, ensure_ascii=False, indent=2) + "\n",
                      encoding="utf-8")
    print(f"wrote {target} ({target.stat().st_size} bytes)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
