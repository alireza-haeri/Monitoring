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
chart draws whatever happened to survive, and the survivor set shrinks every hour. So the
panels that need more history than their metric keeps raw are moved to dbo.MetricRollups,
which is indexed for exactly this (MetricName, BucketStartUtc) and (BucketStartUtc,
BucketMinutes), and the default range comes down to the window the raw layer actually
covers.

dbo.MetricRollups stores, per (bucket, metric, labels), the first and last sample of the
bucket. For a counter that pair is the growth the raw panels compute with LAG, so the rollup
layer has already done the differencing - which is why the migrated queries are shorter than
the ones they replace and carry no window function at all.

Run:  python3 ai/tools/fix-miqat-dashboard.py <input.json> <output.json>
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

ROLLUP_BUCKET = 60

# --------------------------------------------------------------------------- SQL fragments

def percentile_sql(metric: str, quantile: str, why: str) -> str:
    """A percentile read from one hour of rollups.

    growth.observations for a given ``le`` is the growth of that bucket's cumulative counter
    summed over the range, which is the number of requests in the range at or below that
    boundary. total is the ``+Inf`` bucket, which is the whole population. The smallest
    boundary whose count reaches the quantile is therefore the answer, and no second
    cumulative sum is needed - summing already-cumulative values is what the export did, and
    it inflated every result.
    """
    return f"""{why}
-- Read from dbo.MetricRollups at one hour. The raw bucket rows are kept for 24 hours by the
-- catch-all rule and for six hours by the *_db_* rule, so a percentile over a wider range was
-- computed from whatever had survived rather than from the range. The rollup layer keeps the
-- same series for 30 days here and 60 for the database, and it has already differenced each
-- counter, so there is no window function below.
--
-- The +Inf bucket is picked by its text rather than by a failed cast. TRY_CAST('+Inf' AS FLOAT)
-- does return NULL on SQL Server, and the export relied on that to find the population, but a
-- panel whose correctness rests on a conversion refusing to succeed is one upgrade away from
-- silently returning nothing.
--
-- When the quantile falls above the largest finite bucket there is no number to report and
-- this returns no data at all. That is the honest answer, not a broken panel: the buckets say
-- the request was slower than the last boundary, and no boundary in between exists to name.
WITH growth AS (
    SELECT
        JSON_VALUE(Labels, '$.le') AS le_text,
        CASE WHEN ValueLast >= ValueFirst THEN ValueLast - ValueFirst ELSE ValueLast END AS delta
    FROM dbo.MetricRollups
    WHERE MetricName = '{metric}'
      AND BucketMinutes = {ROLLUP_BUCKET}
      AND $__timeFilter(BucketStartUtc)
), buckets AS (
    SELECT
        le_text,
        TRY_CAST(le_text AS FLOAT) AS upper_bound,
        SUM(delta) AS observations
    FROM growth
    GROUP BY le_text, TRY_CAST(le_text AS FLOAT)
), total AS (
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
    """A per-minute counter rate read from rollups, split by a label-derived series.

    The divisor is the rollup bucket width times the number of buckets in the point, not
    $__interval_ms. A 60-minute rollup row landing in a narrower Grafana bucket would have its
    whole hour divided by a few minutes and the line would jump by an order of magnitude.
    """
    return f"""{why}
-- Read from dbo.MetricRollups at one hour: the raw rows for this metric are kept for six hours
-- by the *_db_* rule, so over a day this panel used to show six hours and be quiet about it.
-- Each rollup row is one hour, so the per-minute rate is its growth divided by 60, averaged
-- over however many rows land in one point of the chart.
WITH growth AS (
    SELECT
        BucketStartUtc,
        {series} AS series_name,
        CASE WHEN ValueLast >= ValueFirst THEN ValueLast - ValueFirst ELSE ValueLast END AS delta
    FROM dbo.MetricRollups
    WHERE MetricName = '{metric}'
      AND BucketMinutes = {ROLLUP_BUCKET}
      AND $__timeFilter(BucketStartUtc)
)
SELECT
    $__timeGroupAlias(BucketStartUtc, $__interval),
    series_name AS metric,
    CAST(SUM(delta) / (COUNT(*) * {ROLLUP_BUCKET}.0) AS FLOAT) AS value
FROM growth
GROUP BY $__timeGroup(BucketStartUtc, $__interval), series_name
ORDER BY 1"""


def gauge_sql(names: list[str], case: str, why: str) -> str:
    """A gauge read from rollups. ValueAvg is already the mean of the samples in the bucket."""
    joined = ", ".join(f"'{n}'" for n in names)
    return f"""{why}
-- Read from dbo.MetricRollups at one hour. These gauges are kept raw for one hour only, so
-- over any wider range the export showed a stub at the right edge and nothing else. The rollup
-- layer keeps them for two days, and ValueAvg is the mean of the samples in each bucket, so
-- averaging the buckets weights every hour equally rather than every sample equally.
SELECT
    $__timeGroupAlias(BucketStartUtc, $__interval),
    {case} AS metric,
    CAST(AVG(ValueAvg) AS FLOAT) AS value
FROM dbo.MetricRollups
WHERE MetricName IN ({joined})
  AND BucketMinutes = {ROLLUP_BUCKET}
  AND $__timeFilter(BucketStartUtc)
GROUP BY $__timeGroup(BucketStartUtc, $__interval), {case}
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

    # ---- 1. the percentiles: one formula, read from the layer that still has the data -------
    set_sql(element("panel-14"), percentile_sql(
        "miqat_http_request_duration_seconds_bucket", "0.5",
        "-- The middle of the distribution: what a typical request costs. The average is in the\n"
        "-- table below it; the two together are what a user actually experiences."))
    set_sql(element("panel-15"), percentile_sql(
        "miqat_http_request_duration_seconds_bucket", "0.95",
        "-- The tail the budget is written against. A p95 far above p50 is a handful of slow\n"
        "-- requests, which is a different bug from everything being slow."))
    set_sql(element("panel-16"), percentile_sql(
        "miqat_http_request_duration_seconds_bucket", "0.99",
        "-- The worst 1%. If this is close to p95 the shape is uniform; a long way apart means a\n"
        "-- few pathological requests, and the bucketed boundaries say how pathological."))
    set_sql(element("panel-24"), percentile_sql(
        "miqat_db_command_duration_seconds_bucket", "0.95",
        "-- The tail of database time. Slow queries sit here long before they move the average.\n"
        "-- This panel used to compute the percentile from a second cumulative sum over values\n"
        "-- that were already cumulative, against a denominator that was the sum of those\n"
        "-- cumulative counts rather than the request count. Every result was too large."))

    # ---- 2. the database row: six hours of raw rows cannot fill a day -----------------------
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
-- A ratio, so the per-minute scaling above does not apply: sum growth over count growth is
-- the mean regardless of how wide the bucket is.
WITH growth AS (
    SELECT
        BucketStartUtc,
        MetricName,
        JSON_VALUE(Labels, '$.kind') AS series_name,
        CASE WHEN ValueLast >= ValueFirst THEN ValueLast - ValueFirst ELSE ValueLast END AS delta
    FROM dbo.MetricRollups
    WHERE MetricName IN ('miqat_db_command_duration_seconds_sum', 'miqat_db_command_duration_seconds_count')
      AND BucketMinutes = {ROLLUP_BUCKET}
      AND $__timeFilter(BucketStartUtc)
), rates AS (
    SELECT
        $__timeGroup(BucketStartUtc, $__interval) AS bucket_at,
        series_name,
        SUM(CASE WHEN MetricName = 'miqat_db_command_duration_seconds_sum' THEN delta ELSE 0 END) AS sum_growth,
        SUM(CASE WHEN MetricName = 'miqat_db_command_duration_seconds_count' THEN delta ELSE 0 END) AS count_growth
    FROM growth
    GROUP BY $__timeGroup(BucketStartUtc, $__interval), series_name
)
SELECT
    bucket_at AS time,
    series_name AS metric,
    CAST(sum_growth / NULLIF(count_growth, 0) AS FLOAT) AS value
FROM rates
ORDER BY 1""")
    set_sql(element("panel-26"), f"""-- The whole vocabulary of command kinds in the range, with how each ended. This is
-- the table to read when a line label above is not what you expected.
WITH growth AS (
    SELECT
        JSON_VALUE(Labels, '$.kind') AS kind,
        CASE WHEN ValueLast >= ValueFirst THEN ValueLast - ValueFirst ELSE ValueLast END AS delta
    FROM dbo.MetricRollups
    WHERE MetricName = 'miqat_db_commands_total'
      AND BucketMinutes = {ROLLUP_BUCKET}
      AND $__timeFilter(BucketStartUtc)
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
    set_sql(element("panel-62"), f"""-- How many one-hour rollup buckets saw the uptime gauge fall: one restart each.
-- A restart resets every counter on this dashboard, so the number explains a
-- discontinuity elsewhere rather than being one itself.
-- Read from rollups because the raw gauge is kept for one hour. A bucket reports a restart
-- when its last sample is below its first, so two restarts inside the same hour count once;
-- at one hour of resolution that is the finest answer the layer can give.
SELECT CAST(COUNT(*) AS FLOAT) AS value
FROM dbo.MetricRollups
WHERE MetricName = 'miqat_uptime_seconds'
  AND BucketMinutes = {ROLLUP_BUCKET}
  AND $__timeFilter(BucketStartUtc)
  AND ValueLast < ValueFirst""")

    for annotation in spec.get("annotations") or []:
        annotation_spec = annotation.get("spec") or {}
        if annotation_spec.get("name") != "API restarts":
            continue
        query_spec = annotation_spec["query"]["spec"]
        query_spec["rawSql"] = f"""-- Marks every restart on every panel: the uptime gauge only falls when a new
-- process starts reporting. Every counter on this dashboard resets with it.
-- One hour of rollups rather than raw rows: the gauge is kept raw for one hour, so over any
-- wider range the export marked only the most recent restart and looked as though the others
-- had never happened.
SELECT
    BucketStartUtc AS time,
    'Miqat API restarted' AS text
FROM dbo.MetricRollups
WHERE MetricName = 'miqat_uptime_seconds'
  AND BucketMinutes = {ROLLUP_BUCKET}
  AND $__timeFilter(BucketStartUtc)
  AND ValueLast < ValueFirst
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

    # ---- 8. the selector's label says what it does -----------------------------------------
    for variable in spec.get("variables") or []:
        variable_spec = variable.get("spec") or {}
        if variable_spec.get("name") == "target":
            variable_spec["label"] = "Site (health panels)"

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
