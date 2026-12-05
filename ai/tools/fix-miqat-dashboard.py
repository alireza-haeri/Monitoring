#!/usr/bin/env python3
"""Turns the exported Miqat dashboard into the one this repository can defend.

The export at the repository root was written against the raw tables alone. That is the
single decision everything else in this file follows from, because the monitor deletes raw
rows on a schedule:

    *_process_*  and *_uptime_seconds   raw 1 hour,    rollup 60 min for 2 days
    *_db_*                               raw 6 hours,   rollup 15 min for 7 days, 60 min for 60 days
    *_business_*                         raw 48 hours,  rollup 5 min for 14 days
    everything else                      raw 24 hours,  rollup 60 min for 30 days

Beyond the raw-retention boundary, the original counter queries shared three bugs that made
newly active series and post-restart metrics disappear or show half their true count:

    1. Dropping ``previous_value IS NULL`` after filtering to ``$__timeFilter`` threw away
       every series' very first appearance in a running process (Prometheus does not emit a
       zero series until its first increment) as well as every metric whose retention window
       had already deleted earlier history (e.g. first INSERT/UPDATE after 6h).
    2. Comparing ``[Value] >= previous_value`` across a restart when the new process had not
       yet exceeded the previous process's final value (e.g. 1 today vs 1 yesterday before an
       overnight restart) hid the restart and computed ``1 - 1 = 0``.
    3. Three rate/ratio panels (panel-10, panel-19, panel-29) used ``ELSE 0`` instead of
       ``ELSE [Value]`` on counter resets, and panel-19 emitted all-NULL legend rows for
       every idle route from earlier in the window.

The generated queries fix all three cleanly:

    - ``LAG`` runs over the surviving table history *before* applying ``$__timeFilter``, so
      window edges keep their continuity.
    - A ``scrape_state`` CTE built from reference metrics whose raw retention is at most the
      target metric's own retention distinguishes "first sample ever after earlier live
      scrapes" (count ``[Value]``) from "series inherited at the retention cutoff" (count 0),
      and flags both intermediate-scrape absences and ``miqat_uptime_seconds`` drops as
      restarts even when ``[Value] >= previous_value``.
    - The two-layer panels align ``dbo.MetricRollups`` (all hours starting before
      ``MIN(CollectedAtUtc)``) and ``dbo.MetricSamples`` at the exact end of the last used
      rollup hour (``end_utc``) so boundary buckets are neither double-counted nor lost.

Run:  python3 ai/tools/fix-miqat-dashboard.py <input.json> <output.json>
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

ROLLUP_BUCKET = 60

# Reference metrics ordered so each metric's raw retention never exceeds the target's own
# cutoff, and single-layer panels (24h default window) never reference 1h/6h-only tables.
REF_6H = "'miqat_uptime_seconds', 'miqat_db_commands_total'"
REF_24H_ROLLUP = "'miqat_uptime_seconds', 'miqat_db_commands_total', 'miqat_http_requests_total'"
REF_24H = "'miqat_http_requests_total', 'miqat_outbound_requests_total'"
REF_48H = "'miqat_http_requests_total', 'miqat_business_events_total'"

# Metrics checked for an immediate counter drop (prev_at = prev_scrape AND [Value] < prev_val)
# to flag same-minute process restarts even when another series reaches >= its old value.
RESTART_6H = "'miqat_uptime_seconds', 'miqat_db_commands_total'"
RESTART_24H_ROLLUP = "'miqat_uptime_seconds', 'miqat_db_commands_total', 'miqat_http_requests_total'"
RESTART_24H = "'miqat_http_requests_total'"

# Rollup retention tiers for the two-layer panels (BucketMinutes = 60):
# *_db_* rollups survive 60 days; catch-all HTTP rollups survive 30 days.
ROLLUP_REF_DB = "'miqat_db_commands_total'"
ROLLUP_REF_HTTP = "'miqat_http_requests_total'"


def refs_for(metric_name: str, *, two_layer: bool = False) -> str:
    if metric_name.startswith("miqat_db_"):
        return REF_6H
    if metric_name == "miqat_business_events_total":
        return REF_48H
    return REF_24H_ROLLUP if two_layer else REF_24H


def restart_refs_for(metric_name: str, *, two_layer: bool = False) -> str:
    if metric_name.startswith("miqat_db_"):
        return RESTART_6H
    return RESTART_24H_ROLLUP if two_layer else RESTART_24H


# --------------------------------------------------------------------------- SQL fragments

def raw_delta_ctes(
    *,
    metric_predicate: str,
    refs: str,
    restart_refs: str | None = None,
    extra_cols: str = "",
    delta_cols: str = "",
    partition_by: str = "Labels",
    include_effective_prev_at: bool = False,
    from_rollup_boundary: bool = False,
) -> str:
    """Shared CTE chain that turns raw counter samples into accurate per-scrape deltas."""
    r_refs = restart_refs or refs
    extra = f"\n        {extra_cols}," if extra_cols else ""
    d_cols = f"\n        {delta_cols}," if delta_cols else ""
    eff_col = (
        "\n        ISNULL(CASE WHEN b.previous_at IS NOT NULL "
        "AND b.previous_at >= st.prev_scrape AND st.is_restart = 0 "
        "THEN b.previous_at ELSE st.prev_scrape END, b.CollectedAtUtc) AS effective_prev_at,"
        if include_effective_prev_at
        else ""
    )
    boundary_join = "\n    CROSS JOIN rollup_boundary AS rbn" if from_rollup_boundary else ""
    boundary_pred = "\n      AND b.CollectedAtUtc >= rbn.end_utc" if from_rollup_boundary else ""
    return f"""scrape_times AS (
    SELECT
        CollectedAtUtc,
        LAG(CollectedAtUtc) OVER (ORDER BY CollectedAtUtc) AS prev_scrape
    FROM (
        SELECT DISTINCT CollectedAtUtc
        FROM dbo.MetricSamples
        WHERE MetricName IN ({refs})
    ) AS sc
),
restart_series AS (
    SELECT
        CollectedAtUtc,
        [Value],
        LAG([Value]) OVER (PARTITION BY MetricName, Labels ORDER BY CollectedAtUtc) AS prev_val,
        LAG(CollectedAtUtc) OVER (PARTITION BY MetricName, Labels ORDER BY CollectedAtUtc) AS prev_at
    FROM dbo.MetricSamples
    WHERE MetricName IN ({r_refs})
),
restart_marks AS (
    SELECT DISTINCT rs.CollectedAtUtc
    FROM restart_series AS rs
    JOIN scrape_times AS sc ON sc.CollectedAtUtc = rs.CollectedAtUtc
    WHERE rs.prev_at = sc.prev_scrape
      AND rs.[Value] < rs.prev_val
),
scrape_state AS (
    SELECT
        sc.CollectedAtUtc,
        sc.prev_scrape,
        CASE WHEN rm.CollectedAtUtc IS NOT NULL THEN 1 ELSE 0 END AS is_restart
    FROM scrape_times AS sc
    LEFT JOIN restart_marks AS rm ON rm.CollectedAtUtc = sc.CollectedAtUtc
),
base AS (
    SELECT
        CollectedAtUtc,{extra}
        [Value],
        LAG([Value]) OVER (PARTITION BY {partition_by} ORDER BY CollectedAtUtc) AS previous_value,
        LAG(CollectedAtUtc) OVER (PARTITION BY {partition_by} ORDER BY CollectedAtUtc) AS previous_at
    FROM dbo.MetricSamples
    WHERE {metric_predicate}
),
deltas AS (
    SELECT
        b.CollectedAtUtc,{d_cols}{eff_col}
        CASE
            WHEN b.previous_value IS NULL THEN
                CASE WHEN st.prev_scrape IS NOT NULL THEN b.[Value] ELSE 0 END
            WHEN b.[Value] < b.previous_value OR b.previous_at < st.prev_scrape OR st.is_restart = 1 THEN b.[Value]
            ELSE b.[Value] - b.previous_value
        END AS delta
    FROM base AS b
    JOIN scrape_state AS st ON st.CollectedAtUtc = b.CollectedAtUtc{boundary_join}
    WHERE $__timeFilter(b.CollectedAtUtc){boundary_pred}
)"""


def raw_rate_sql(
    metric: str,
    series_expr: str,
    why: str,
    *,
    event_filter: str | None = None,
    metric_alias: str = "metric",
) -> str:
    pred = f"MetricName = '{metric}'"
    if event_filter:
        pred += f"\n      AND {event_filter}"
    ctes = raw_delta_ctes(
        metric_predicate=pred,
        refs=refs_for(metric),
        restart_refs=restart_refs_for(metric),
        extra_cols=f"{series_expr} AS series_name",
        delta_cols="b.series_name",
    )
    return f"""{why}
WITH {ctes}
SELECT
    $__timeGroupAlias(CollectedAtUtc, $__interval),
    series_name AS {metric_alias},
    CAST(SUM(delta) * 60000.0 / $__interval_ms AS FLOAT) AS value
FROM deltas
GROUP BY $__timeGroup(CollectedAtUtc, $__interval), series_name
ORDER BY 1"""


def raw_stat_total_sql(
    event_name: str,
    why: str,
    *,
    zero_when_empty: bool = False,
) -> str:
    ctes = raw_delta_ctes(
        metric_predicate=(
            "MetricName = 'miqat_business_events_total'\n"
            f"      AND JSON_VALUE(Labels, '$.event') = '{event_name}'"
        ),
        refs=REF_48H,
        restart_refs=RESTART_24H,
    )
    sum_expr = "ISNULL(SUM(delta), 0)" if zero_when_empty else "SUM(delta)"
    return f"""{why}
WITH {ctes}
SELECT CAST({sum_expr} AS FLOAT) AS value
FROM deltas"""


def raw_ratio_stat_sql(
    metric: str,
    label_expr: str,
    label_filter: str,
    numerator_value: str,
    why: str,
) -> str:
    ctes = raw_delta_ctes(
        metric_predicate=f"MetricName = '{metric}'\n      AND {label_filter}",
        refs=refs_for(metric),
        restart_refs=restart_refs_for(metric),
        extra_cols=f"{label_expr} AS label_value",
        delta_cols="b.label_value",
    )
    return f"""{why}
WITH {ctes}
SELECT CAST(100.0 * SUM(CASE WHEN label_value = '{numerator_value}' THEN delta ELSE 0 END)
            / NULLIF(SUM(delta), 0) AS FLOAT) AS value
FROM deltas"""


def raw_table_sql(
    metric: str,
    cols_expr: str,
    delta_cols: str,
    select_sql: str,
    why: str,
    *,
    extra_filter: str | None = None,
) -> str:
    pred = f"MetricName = '{metric}'"
    if extra_filter:
        pred += f"\n      AND {extra_filter}"
    ctes = raw_delta_ctes(
        metric_predicate=pred,
        refs=refs_for(metric),
        restart_refs=restart_refs_for(metric),
        extra_cols=cols_expr,
        delta_cols=delta_cols,
    )
    return f"""{why}
WITH {ctes}
{select_sql}"""


def raw_mean_duration_sql(
    sum_metric: str,
    count_metric: str,
    series_expr: str,
    why: str,
) -> str:
    ctes = raw_delta_ctes(
        metric_predicate=f"MetricName IN ('{sum_metric}', '{count_metric}')",
        refs=refs_for(sum_metric),
        restart_refs=restart_refs_for(sum_metric),
        extra_cols=f"MetricName,\n        {series_expr} AS series_name",
        delta_cols="b.MetricName,\n        b.series_name",
        partition_by="MetricName, Labels",
    )
    return f"""{why}
WITH {ctes},
rates AS (
    SELECT
        $__timeGroup(CollectedAtUtc, $__interval) AS bucket_at,
        series_name,
        SUM(CASE WHEN MetricName = '{sum_metric}' THEN delta ELSE 0 END) AS sum_growth,
        SUM(CASE WHEN MetricName = '{count_metric}' THEN delta ELSE 0 END) AS count_growth
    FROM deltas
    GROUP BY $__timeGroup(CollectedAtUtc, $__interval), series_name
),
active_series AS (
    SELECT series_name
    FROM rates
    GROUP BY series_name
    HAVING SUM(count_growth) > 0
)
SELECT
    r.bucket_at AS time,
    r.series_name AS metric,
    CAST(r.sum_growth / NULLIF(r.count_growth, 0) AS FLOAT) AS value
FROM rates AS r
JOIN active_series AS a ON a.series_name = r.series_name
ORDER BY 1"""


def rollup_delta_ctes(
    *,
    metric_predicate: str,
    rollup_refs: str,
    extra_cols: str = "",
    delta_cols: str = "",
    partition_by: str = "Labels",
) -> str:
    """Shared CTE chain for the 60-minute rollup half of two-layer counter queries."""
    extra = f"\n        {extra_cols}," if extra_cols else ""
    d_cols = f"\n        {delta_cols}," if delta_cols else ""
    return f"""raw_floor AS (
    SELECT ISNULL(MIN(CollectedAtUtc), CAST('9999-12-31' AS DATETIME2)) AS cutoff
    FROM dbo.MetricSamples
    WHERE MetricName IN ({rollup_refs})
),
rollup_boundary AS (
    SELECT ISNULL(DATEADD(MINUTE, {ROLLUP_BUCKET}, MAX(BucketStartUtc)), CAST('1900-01-01' AS DATETIME2)) AS end_utc
    FROM dbo.MetricRollups, raw_floor
    WHERE MetricName IN ({rollup_refs})
      AND BucketMinutes = {ROLLUP_BUCKET}
      AND $__timeFilter(BucketStartUtc)
      AND BucketStartUtc < raw_floor.cutoff
),
rollup_times AS (
    SELECT
        BucketStartUtc,
        LAG(BucketStartUtc) OVER (ORDER BY BucketStartUtc) AS prev_bucket
    FROM (
        SELECT DISTINCT BucketStartUtc
        FROM dbo.MetricRollups
        WHERE MetricName IN ({rollup_refs})
          AND BucketMinutes = {ROLLUP_BUCKET}
    ) AS rt
),
rollup_base AS (
    SELECT
        BucketStartUtc,{extra}
        ValueFirst,
        ValueLast,
        LAG(ValueLast) OVER (PARTITION BY {partition_by} ORDER BY BucketStartUtc) AS prev_last,
        LAG(BucketStartUtc) OVER (PARTITION BY {partition_by} ORDER BY BucketStartUtc) AS prev_row_bucket
    FROM dbo.MetricRollups
    WHERE {metric_predicate}
      AND BucketMinutes = {ROLLUP_BUCKET}
),
rollup_growth AS (
    SELECT
        rb.BucketStartUtc,{d_cols}
        (CASE WHEN rb.ValueLast >= rb.ValueFirst THEN rb.ValueLast - rb.ValueFirst ELSE rb.ValueLast END)
        + CASE
            WHEN rb.prev_last IS NULL THEN
                CASE WHEN rt.prev_bucket IS NOT NULL THEN rb.ValueFirst ELSE 0 END
            WHEN rb.prev_row_bucket = rt.prev_bucket
                 AND rb.ValueFirst >= rb.prev_last
                THEN rb.ValueFirst - rb.prev_last
            ELSE rb.ValueFirst
          END AS delta
    FROM rollup_base AS rb
    JOIN rollup_times AS rt ON rt.BucketStartUtc = rb.BucketStartUtc
    CROSS JOIN raw_floor AS rf
    WHERE $__timeFilter(rb.BucketStartUtc)
      AND rb.BucketStartUtc < rf.cutoff
)"""


def percentile_sql(metric: str, quantile: str, why: str) -> str:
    """A percentile over both the rollup history and the live raw tail.

    Reading dbo.MetricRollups alone leaves catch-all (24h raw) percentiles empty on the
    default Last 24 hours window because nothing in the window is old enough to have been
    rolled up yet. Reading dbo.MetricSamples alone loses everything older than raw retention
    on multi-day windows. Aligning the two layers at ``rollup_boundary.end_utc`` avoids
    double-counting the cutoff hour while answering accurately over any range.

    growth.observations for a given ``le`` is the growth of that bucket's cumulative counter
    summed over the range, which is the number of requests in the range at or below that
    boundary. total is the ``+Inf`` bucket, which is the whole population. The smallest
    boundary whose count reaches the quantile is therefore the answer, and no second
    cumulative sum is needed - summing already-cumulative values is what the export did, and
    it inflated every result.
    """
    refs = refs_for(metric, two_layer=True)
    r_refs = restart_refs_for(metric, two_layer=True)
    rollup_refs = ROLLUP_REF_DB if metric.startswith("miqat_db_") else ROLLUP_REF_HTTP
    r_ctes = rollup_delta_ctes(
        metric_predicate=f"MetricName = '{metric}'",
        rollup_refs=rollup_refs,
        extra_cols="JSON_VALUE(Labels, '$.le') AS le_text",
        delta_cols="rb.le_text",
    )
    raw_ctes = raw_delta_ctes(
        metric_predicate=f"MetricName = '{metric}'",
        refs=refs,
        restart_refs=r_refs,
        extra_cols="JSON_VALUE(Labels, '$.le') AS le_text",
        delta_cols="b.le_text",
        from_rollup_boundary=True,
    )
    return f"""{why}
-- Combines dbo.MetricRollups (one-hour summaries up to rollup_boundary.end_utc) with
-- dbo.MetricSamples (everything at or after end_utc). On a 24h view of a 24h-raw metric
-- the rollup half returns nothing and the raw tail answers; on a 7d view or a 6h-raw
-- *_db_* metric both halves meet cleanly at end_utc with neither overlap nor gap.
--
-- The +Inf bucket is picked by its text rather than by a failed cast. TRY_CAST('+Inf' AS FLOAT)
-- does return NULL on SQL Server, and the export relied on that to find the population, but a
-- panel whose correctness rests on a conversion refusing to succeed is one upgrade away from
-- silently returning nothing.
--
-- When the quantile falls above the largest finite bucket there is no number to report and
-- this returns no data at all. That is the honest answer, not a broken panel: the buckets say
-- the request was slower than the last boundary, and no boundary in between exists to name.
WITH {r_ctes},
{raw_ctes},
growth AS (
    SELECT le_text, delta FROM rollup_growth
    UNION ALL
    SELECT le_text, delta FROM deltas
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
    earliest effective previous scrape and latest CollectedAtUtc in the group (falling back to
    $__interval_ms / 60000.0 when only one scrape exists), so both layers combine cleanly even
    at the boundary bucket when $__interval >= 1h.
    """
    refs = refs_for(metric, two_layer=True)
    r_refs = restart_refs_for(metric, two_layer=True)
    rollup_refs = ROLLUP_REF_DB if metric.startswith("miqat_db_") else ROLLUP_REF_HTTP
    r_ctes = rollup_delta_ctes(
        metric_predicate=f"MetricName = '{metric}'",
        rollup_refs=rollup_refs,
        extra_cols=f"{series} AS series_name",
        delta_cols="rb.series_name",
    )
    raw_ctes = raw_delta_ctes(
        metric_predicate=f"MetricName = '{metric}'",
        refs=refs,
        restart_refs=r_refs,
        extra_cols=f"{series} AS series_name",
        delta_cols="b.series_name",
        include_effective_prev_at=True,
        from_rollup_boundary=True,
    )
    return f"""{why}
-- Reads dbo.MetricRollups (everything through the last compacted hour before the raw cutoff)
-- plus the live tail in dbo.MetricSamples so the most recent six hours of *_db_* metrics are
-- visible immediately alongside multi-day history.
WITH {r_ctes},
{raw_ctes},
rollup_per_hour AS (
    SELECT
        $__timeGroup(BucketStartUtc, $__interval) AS bucket_at,
        BucketStartUtc,
        series_name,
        SUM(delta) AS delta
    FROM rollup_growth
    GROUP BY $__timeGroup(BucketStartUtc, $__interval), BucketStartUtc, series_name
),
raw_per_bucket AS (
    SELECT
        $__timeGroup(CollectedAtUtc, $__interval) AS bucket_at,
        series_name,
        SUM(delta) AS delta,
        CAST(DATEDIFF(SECOND, MIN(effective_prev_at), MAX(CollectedAtUtc)) / 60.0 AS FLOAT) AS span_minutes
    FROM deltas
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
rollup_boundary AS (
    SELECT ISNULL(DATEADD(MINUTE, {ROLLUP_BUCKET}, MAX(BucketStartUtc)), CAST('1900-01-01' AS DATETIME2)) AS end_utc
    FROM dbo.MetricRollups, raw_floor
    WHERE MetricName IN ({joined})
      AND BucketMinutes = {ROLLUP_BUCKET}
      AND $__timeFilter(BucketStartUtc)
      AND BucketStartUtc < raw_floor.cutoff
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
    FROM dbo.MetricSamples, rollup_boundary
    WHERE MetricName IN ({joined})
      AND $__timeFilter(CollectedAtUtc)
      AND CollectedAtUtc >= rollup_boundary.end_utc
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

    # ---- 1. HTTP traffic & latency (24h raw, plus 30d rollups for p50/p95/p99/Avg) ---------
    set_sql(element("panel-7"), raw_rate_sql(
        "miqat_http_requests_total",
        "CONCAT(LEFT(JSON_VALUE(Labels, '$.status'), 1), 'xx responses')",
        "-- Served requests per minute, split by the numeric status. Miqat records the\n"
        "-- concrete code (200, 404, 429), so a 4xx line is clients being refused rather\n"
        "-- than the API failing."))
    set_sql(element("panel-9"), raw_rate_sql(
        "miqat_http_errors_total",
        "JSON_VALUE(Labels, '$.type')",
        "-- Every refusal, filed under what decided it: an exception type, or http_<code> when a\n"
        "-- status code was the decision. The mix matters more than the total."))

    p10_ctes = raw_delta_ctes(
        metric_predicate="MetricName IN ('miqat_http_requests_total', 'miqat_http_errors_total')",
        refs=REF_24H,
        restart_refs=RESTART_24H,
        extra_cols="MetricName",
        delta_cols="b.MetricName",
        partition_by="MetricName, Labels",
    )
    set_sql(element("panel-10"), f"""-- Errors as a percentage of requests, per interval. Each series is differenced on its
-- own MetricName and Labels first and aggregated per interval afterwards, including first
-- occurrences and post-restart resets so new errors never get hidden as zero.
WITH {p10_ctes}
SELECT
    $__timeGroupAlias(CollectedAtUtc, $__interval),
    'error share' AS metric,
    CAST(100.0 * SUM(CASE WHEN MetricName = 'miqat_http_errors_total' THEN delta ELSE 0 END)
         / NULLIF(SUM(CASE WHEN MetricName = 'miqat_http_requests_total' THEN delta ELSE 0 END), 0) AS FLOAT) AS value
FROM deltas
GROUP BY $__timeGroup(CollectedAtUtc, $__interval)
HAVING SUM(CASE WHEN MetricName = 'miqat_http_requests_total' THEN delta ELSE 0 END) > 0
ORDER BY 1""")

    set_sql(element("panel-11"), raw_table_sql(
        "miqat_http_requests_total",
        "JSON_VALUE(Labels, '$.route') AS route,\n"
        "        JSON_VALUE(Labels, '$.method') AS method,\n"
        "        JSON_VALUE(Labels, '$.status') AS status_code",
        "b.route,\n        b.method,\n"
        "        CASE WHEN b.status_code LIKE '4%' OR b.status_code LIKE '5%' THEN 1 ELSE 0 END AS is_error",
        """SELECT TOP (25)
    CONCAT(method, ' ', route) AS [Route],
    CAST(SUM(delta) AS FLOAT) AS [Requests],
    CAST(SUM(CASE WHEN is_error = 1 THEN delta ELSE 0 END) AS FLOAT) AS [Refused],
    CAST(100.0 * SUM(CASE WHEN is_error = 1 THEN delta ELSE 0 END) / NULLIF(SUM(delta), 0) AS FLOAT) AS [Refused %]
FROM deltas
GROUP BY method, route
ORDER BY [Requests] DESC""",
        "-- Which endpoints carry the work, and which ones refuse. The label is the route\n"
        "-- template (`api/v{version}/Sms/{id}`), never a concrete URL: a table keyed by id\n"
        "-- grows without limit and stops being readable."))

    set_sql(element("panel-12"), raw_rate_sql(
        "miqat_business_events_total",
        "JSON_VALUE(Labels, '$.detail')",
        "-- The rate limiter's own count, per policy. Miqat answers 429 and records which policy\n"
        "-- refused, which is the number to tune: a limit that is too tight shows here first.",
        event_filter="JSON_VALUE(Labels, '$.event') = 'rate_limited'"))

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

    p17_r = rollup_delta_ctes(
        metric_predicate="MetricName IN ('miqat_http_request_duration_seconds_sum', 'miqat_http_request_duration_seconds_count')",
        rollup_refs=ROLLUP_REF_HTTP,
        extra_cols="MetricName",
        delta_cols="rb.MetricName",
        partition_by="MetricName, Labels",
    )
    p17_raw = raw_delta_ctes(
        metric_predicate="MetricName IN ('miqat_http_request_duration_seconds_sum', 'miqat_http_request_duration_seconds_count')",
        refs=REF_24H_ROLLUP,
        restart_refs=RESTART_24H_ROLLUP,
        extra_cols="MetricName",
        delta_cols="b.MetricName",
        partition_by="MetricName, Labels",
        from_rollup_boundary=True,
    )
    set_sql(element("panel-17"), f"""-- Mean seconds per request over the range, from histogram growth across both the rollup
-- history and the live raw tail so it always spans the same range as p50, p95, and p99.
WITH {p17_r},
{p17_raw},
growth AS (
    SELECT MetricName, delta FROM rollup_growth
    UNION ALL
    SELECT MetricName, delta FROM deltas
)
SELECT CAST(SUM(CASE WHEN MetricName = 'miqat_http_request_duration_seconds_sum' THEN delta ELSE 0 END)
            / NULLIF(SUM(CASE WHEN MetricName = 'miqat_http_request_duration_seconds_count' THEN delta ELSE 0 END), 0) AS FLOAT) AS value
FROM growth""")

    p18_ctes = raw_delta_ctes(
        metric_predicate="MetricName = 'miqat_http_request_duration_seconds_bucket'",
        refs=REF_24H,
        extra_cols=(
            "JSON_VALUE(Labels, '$.route') AS route,\n"
            "        JSON_VALUE(Labels, '$.method') AS method,\n"
            "        JSON_VALUE(Labels, '$.le') AS le_text"
        ),
        delta_cols="b.route,\n        b.method,\n        b.le_text",
    )
    set_sql(element("panel-18"), f"""-- The highest latency bucket each route reached in the range, with how many calls
-- it served. The bucket edge is the honest answer here: Grafana's source is a
-- cumulative histogram per scrape, so "the last non-empty bucket" is the fastest
-- statement that is certainly true.
WITH {p18_ctes},
buckets AS (
    SELECT
        route,
        method,
        le_text,
        TRY_CAST(le_text AS FLOAT) AS upper_bound,
        SUM(delta) AS observations
    FROM deltas
    GROUP BY route, method, le_text, TRY_CAST(le_text AS FLOAT)
),
per_route AS (
    SELECT
        route,
        method,
        MAX(CASE WHEN le_text = '+Inf' THEN observations END) AS total_observations
    FROM buckets
    GROUP BY route, method
)
SELECT TOP (20)
    CONCAT(p.method, ' ', p.route) AS [Route],
    CAST(p.total_observations AS FLOAT) AS [Requests],
    CAST(MIN(CASE WHEN b.upper_bound IS NOT NULL AND b.observations >= 0.95 * p.total_observations THEN b.upper_bound END) AS FLOAT) AS [Slowest bucket (s)]
FROM per_route AS p
JOIN buckets AS b ON b.route = p.route AND b.method = p.method
WHERE p.total_observations > 0
GROUP BY p.route, p.method, p.total_observations
ORDER BY [Slowest bucket (s)] DESC""")

    set_sql(element("panel-19"), raw_mean_duration_sql(
        "miqat_http_request_duration_seconds_sum",
        "miqat_http_request_duration_seconds_count",
        "CONCAT(JSON_VALUE(Labels, '$.method'), ' ', JSON_VALUE(Labels, '$.route'))",
        "-- Mean response time per minute, one line per route template. The shape\n"
        "-- says whether one endpoint got slow or everything did.\n"
        "-- Counts first appearances and post-restart resets accurately and omits routes\n"
        "-- with zero requests in the selected window so stale routes do not clutter the legend."))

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

    p23_r = rollup_delta_ctes(
        metric_predicate="MetricName IN ('miqat_db_command_duration_seconds_sum', 'miqat_db_command_duration_seconds_count')",
        rollup_refs=ROLLUP_REF_DB,
        extra_cols="MetricName,\n        JSON_VALUE(Labels, '$.kind') AS series_name",
        delta_cols="rb.MetricName,\n        rb.series_name",
        partition_by="MetricName, Labels",
    )
    p23_raw = raw_delta_ctes(
        metric_predicate="MetricName IN ('miqat_db_command_duration_seconds_sum', 'miqat_db_command_duration_seconds_count')",
        refs=REF_6H,
        extra_cols="MetricName,\n        JSON_VALUE(Labels, '$.kind') AS series_name",
        delta_cols="b.MetricName,\n        b.series_name",
        partition_by="MetricName, Labels",
        from_rollup_boundary=True,
    )
    set_sql(element("panel-23"), f"""-- Mean seconds SQL Server spends per command, per verb. The API's own
-- response time is mostly this chart plus the network.
-- Reads both dbo.MetricRollups (history) and dbo.MetricSamples (last 6h live tail) because
-- a ratio of sum growth over count growth stays exact across both layers.
WITH {p23_r},
{p23_raw},
growth AS (
    SELECT BucketStartUtc AS ts, MetricName, series_name, delta FROM rollup_growth
    UNION ALL
    SELECT CollectedAtUtc AS ts, MetricName, series_name, delta FROM deltas
),
rates AS (
    SELECT
        $__timeGroup(ts, $__interval) AS bucket_at,
        series_name,
        SUM(CASE WHEN MetricName = 'miqat_db_command_duration_seconds_sum' THEN delta ELSE 0 END) AS sum_growth,
        SUM(CASE WHEN MetricName = 'miqat_db_command_duration_seconds_count' THEN delta ELSE 0 END) AS count_growth
    FROM growth
    GROUP BY $__timeGroup(ts, $__interval), series_name
),
active_series AS (
    SELECT series_name
    FROM rates
    GROUP BY series_name
    HAVING SUM(count_growth) > 0
)
SELECT
    r.bucket_at AS time,
    r.series_name AS metric,
    CAST(r.sum_growth / NULLIF(r.count_growth, 0) AS FLOAT) AS value
FROM rates AS r
JOIN active_series AS a ON a.series_name = r.series_name
ORDER BY 1""")

    set_sql(element("panel-24"), percentile_sql(
        "miqat_db_command_duration_seconds_bucket", "0.95",
        "-- The tail of database time. Slow queries sit here long before they move the average.\n"
        "-- This panel used to compute the percentile from a second cumulative sum over values\n"
        "-- that were already cumulative, against a denominator that was the sum of those\n"
        "-- cumulative counts rather than the request count. Every result was too large."))

    set_sql(element("panel-25"), raw_stat_total_sql(
        "database_deadlock",
        "-- A deadlock victim is a transaction SQL Server chose to kill. Each one is a real\n"
        "-- request that failed for a reason the caller cannot cause or fix.",
        zero_when_empty=True))

    p26_r = rollup_delta_ctes(
        metric_predicate="MetricName = 'miqat_db_commands_total'",
        rollup_refs=ROLLUP_REF_DB,
        extra_cols="JSON_VALUE(Labels, '$.kind') AS kind",
        delta_cols="rb.kind",
    )
    p26_raw = raw_delta_ctes(
        metric_predicate="MetricName = 'miqat_db_commands_total'",
        refs=REF_6H,
        extra_cols="JSON_VALUE(Labels, '$.kind') AS kind",
        delta_cols="b.kind",
        from_rollup_boundary=True,
    )
    set_sql(element("panel-26"), f"""-- The whole vocabulary of command kinds in the range, with how each ended. This is
-- the table to read when a line label above is not what you expected.
-- Reads both dbo.MetricRollups and dbo.MetricSamples so the last six hours are included.
WITH {p26_r},
{p26_raw},
growth AS (
    SELECT kind, delta FROM rollup_growth
    UNION ALL
    SELECT kind, delta FROM deltas
)
SELECT
    kind AS [Kind],
    CAST(SUM(delta) AS FLOAT) AS [Commands]
FROM growth
GROUP BY kind
ORDER BY [Commands] DESC""")

    # ---- 3. outbound, admission, teaching/finance, SMS, AI, and quality gates ---------------
    set_sql(element("panel-28"), raw_rate_sql(
        "miqat_outbound_requests_total",
        "CONCAT(JSON_VALUE(Labels, '$.target'), ' ', JSON_VALUE(Labels, '$.outcome'))",
        "-- Calls to a service outside this process, per minute: the SMS provider (kavenegar)\n"
        "-- and the model provider (ai). A failure here is a provider problem, not an API one,\n"
        "-- but it is the API that carries the consequence."))
    set_sql(element("panel-29"), raw_mean_duration_sql(
        "miqat_outbound_duration_seconds_sum",
        "miqat_outbound_duration_seconds_count",
        "JSON_VALUE(Labels, '$.target')",
        "-- Mean seconds per call, per provider. A provider slowing down is invisible\n"
        "-- anywhere else until it becomes this API's latency."))
    set_sql(element("panel-30"), raw_ratio_stat_sql(
        "miqat_outbound_requests_total",
        "JSON_VALUE(Labels, '$.outcome')",
        "JSON_VALUE(Labels, '$.outcome') IN ('success', 'failure')",
        "success",
        "-- Share of outbound calls that were answered successfully. Note what counts as a\n"
        "-- failure: a non-2xx answer from the provider, and for the AI client a body it could\n"
        "-- not read, which the transport never sees."))
    set_sql(element("panel-31"), raw_table_sql(
        "miqat_outbound_requests_total",
        "JSON_VALUE(Labels, '$.target') AS target,\n"
        "        JSON_VALUE(Labels, '$.outcome') AS outcome",
        "b.target,\n        b.outcome",
        """SELECT
    target AS [Provider],
    CAST(SUM(CASE WHEN outcome = 'success' THEN delta ELSE 0 END) AS FLOAT) AS [Succeeded],
    CAST(SUM(CASE WHEN outcome <> 'success' THEN delta ELSE 0 END) AS FLOAT) AS [Failed]
FROM deltas
GROUP BY target
ORDER BY [Succeeded] DESC""",
        "-- The volume and the outcome mix per provider, in one table: which integration the\n"
        "-- API depends on most, and how often it says no."))

    set_sql(element("panel-33"), raw_stat_total_sql(
        "registration_submitted",
        "-- One per submitted admission form, from whichever site did it. The top of the\n"
        "-- funnel; everything below it is a fraction of this number."))
    set_sql(element("panel-34"), raw_stat_total_sql(
        "registration_approved",
        "-- Submissions reviewed and approved. Divided by the number on the left, this is\n"
        "-- the acceptance rate."))
    set_sql(element("panel-35"), raw_stat_total_sql(
        "registration_enrolled",
        "-- People who went all the way through to an enrolled student. This is the number the\n"
        "-- admission path exists to produce."))
    set_sql(element("panel-36"), raw_stat_total_sql(
        "registration_rejected",
        "-- Submissions turned away. Watch the ratio to approvals: a sudden climb is either a\n"
        "-- change in intake rules or bad submissions arriving from the landing page."))

    set_sql(element("panel-37"), raw_rate_sql(
        "miqat_business_events_total",
        "REPLACE(JSON_VALUE(Labels, '$.event'), 'registration_', '')",
        "-- The funnel as a rate per minute, one line per step. Read the distances between the\n"
        "-- lines: a wide submitted-to-approved gap is a review backlog, a wide approved-to-\n"
        "-- enrolled gap is people who were accepted and never came.",
        event_filter=(
            "JSON_VALUE(Labels, '$.event') IN ('registration_submitted', 'registration_approved', "
            "'registration_rescheduled', 'registration_rejected', 'registration_enrolled')"
        )))
    p38_ctes = raw_delta_ctes(
        metric_predicate=(
            "MetricName = 'miqat_business_events_total'\n"
            "      AND JSON_VALUE(Labels, '$.event') IN ("
            "'registration_submitted', 'registration_approved', 'registration_rescheduled', "
            "'registration_rejected', 'registration_enrolled')"
        ),
        refs=REF_48H,
        extra_cols="JSON_VALUE(Labels, '$.event') AS event_name",
        delta_cols="b.event_name",
    )
    set_sql(element("panel-38"), f"""-- The same funnel as one table with the conversion between stages, which is the
-- view that answers "where do we lose people" without reading a chart.
WITH {p38_ctes},
totals AS (
    SELECT event_name, SUM(delta) AS total
    FROM deltas
    GROUP BY event_name
)
SELECT
    stage AS [Stage],
    CAST(ISNULL(total, 0) AS FLOAT) AS [Count],
    CAST(100.0 * ISNULL(total, 0) / NULLIF((SELECT total FROM totals WHERE event_name = 'registration_submitted'), 0) AS FLOAT) AS [% of submitted]
FROM (VALUES
    ('submitted', 'registration_submitted', 1),
    ('approved', 'registration_approved', 2),
    ('rescheduled', 'registration_rescheduled', 3),
    ('rejected', 'registration_rejected', 4),
    ('enrolled', 'registration_enrolled', 5)
) AS stages (stage, event_name, sort_order)
LEFT JOIN totals ON totals.event_name = stages.event_name
ORDER BY sort_order""")

    set_sql(element("panel-40"), raw_rate_sql(
        "miqat_business_events_total",
        "REPLACE(JSON_VALUE(Labels, '$.event'), 'attendance_', '')",
        "-- Each attendance row as it is written, split by what it says. The event name is\n"
        "-- the outcome here, not a detail label: the controller records one event per status\n"
        "-- and puts the count in the amount, so `detail` is empty for all three.",
        event_filter="JSON_VALUE(Labels, '$.event') IN ('attendance_present', 'attendance_absent', 'attendance_late')"))
    set_sql(element("panel-41"), raw_stat_total_sql(
        "attendance_session_recorded",
        "-- One per saved sheet, whatever its size. Paired with the entry count above, the\n"
        "-- ratio is the average sheet size - half-filled sheets show up here as a low ratio."))
    set_sql(element("panel-42"), raw_stat_total_sql(
        "evaluation_recorded",
        "-- One per score. Evaluations run on a different calendar from attendance, which is\n"
        "-- why they have their own panel rather than sharing the one above."))
    set_sql(element("panel-43"), raw_stat_total_sql(
        "receipt_uploaded",
        "-- Parents sending proof of payment. The input to the review path whose decisions\n"
        "-- are counted further down."))
    set_sql(element("panel-44"), raw_stat_total_sql(
        "term_enrollment_requested",
        "-- Requests to enrol in a term. Concentrated in the weeks before a term starts, so a\n"
        "-- 30-day total is a fair read only outside that window."))
    set_sql(element("panel-45"), raw_rate_sql(
        "miqat_business_events_total",
        "REPLACE(JSON_VALUE(Labels, '$.event'), 'receipt_', '')",
        "-- Uploads against decisions. The two lines drifting apart is the review queue\n"
        "-- growing: money credited late, and parents asking why.",
        event_filter="JSON_VALUE(Labels, '$.event') IN ('receipt_uploaded', 'receipt_approved', 'receipt_rejected')"))
    set_sql(element("panel-46"), raw_ratio_stat_sql(
        "miqat_business_events_total",
        "JSON_VALUE(Labels, '$.event')",
        "JSON_VALUE(Labels, '$.event') IN ('receipt_approved', 'receipt_rejected')",
        "receipt_approved",
        "-- Approvals as a share of decisions. A rate that falls sharply is usually a changed\n"
        "-- rule or a changed bank, not a sudden loss of honesty."))

    p47_ctes = raw_delta_ctes(
        metric_predicate=(
            "MetricName = 'miqat_business_events_total'\n"
            "      AND JSON_VALUE(Labels, '$.event') IN ("
            "'class_assigned', 'class_assignment_removed', 'level_change_applied', "
            "'placement_applied', 'evaluation_recorded', 'evaluation_entry_cleared')"
        ),
        refs=REF_48H,
        extra_cols="JSON_VALUE(Labels, '$.event') AS event_name",
        delta_cols="b.event_name",
    )
    set_sql(element("panel-47"), f"""-- Assignments and removals side by side: how much the timetable is being edited,
-- which is the work of running a center rather than a sign of trouble.
WITH {p47_ctes},
totals AS (
    SELECT event_name, SUM(delta) AS total FROM deltas GROUP BY event_name
)
SELECT
    stage AS [Change],
    CAST(ISNULL(total, 0) AS FLOAT) AS [Count]
FROM (VALUES
    ('Students assigned to a class', 'class_assigned', 1),
    ('Assignments removed', 'class_assignment_removed', 2),
    ('Level changes applied', 'level_change_applied', 3),
    ('Placements applied', 'placement_applied', 4),
    ('Evaluation scores written', 'evaluation_recorded', 5),
    ('Evaluation scores cleared', 'evaluation_entry_cleared', 6)
) AS stages (stage, event_name, sort_order)
LEFT JOIN totals ON totals.event_name = stages.event_name
ORDER BY sort_order""")

    set_sql(element("panel-49"), raw_rate_sql(
        "miqat_business_events_total",
        "REPLACE(JSON_VALUE(Labels, '$.event'), 'sms_', '')",
        "-- Messages sent against attempts that failed. The detail label of sms_failed\n"
        "-- carries the pattern key, so the breakdown per message type is in the table below.",
        event_filter="JSON_VALUE(Labels, '$.event') IN ('sms_sent', 'sms_failed')"))
    set_sql(element("panel-50"), raw_table_sql(
        "miqat_business_events_total",
        "JSON_VALUE(Labels, '$.detail') AS pattern_key",
        "b.pattern_key",
        """SELECT
    pattern_key AS [Pattern],
    CAST(SUM(delta) AS FLOAT) AS [Failures]
FROM deltas
GROUP BY pattern_key
ORDER BY [Failures] DESC""",
        "-- Which message keeps failing. The detail label is the pattern key, so this is the\n"
        "-- table that turns \"some SMS did not go out\" into \"the absence notice did not\".",
        extra_filter="JSON_VALUE(Labels, '$.event') = 'sms_failed'"))
    set_sql(element("panel-51"), raw_ratio_stat_sql(
        "miqat_business_events_total",
        "JSON_VALUE(Labels, '$.event')",
        "JSON_VALUE(Labels, '$.event') IN ('sms_sent', 'sms_failed')",
        "sms_sent",
        "-- Delivered as a share of attempts. Note that a retry counts as another attempt,\n"
        "-- so a message that succeeds on the second try appears on both sides."))
    set_sql(element("panel-52"), raw_table_sql(
        "miqat_business_events_total",
        "JSON_VALUE(Labels, '$.detail') AS provider_code",
        "b.provider_code",
        """SELECT
    provider_code AS [Provider code],
    CAST(SUM(delta) AS FLOAT) AS [Occurrences]
FROM deltas
GROUP BY provider_code
ORDER BY [Occurrences] DESC""",
        "-- The provider's own words for why a message did not go out: no credit, a bad\n"
        "-- number, a blocked pattern. The detail label is that code.",
        extra_filter="JSON_VALUE(Labels, '$.event') = 'sms_failure_code'"))
    set_sql(element("panel-53"), raw_rate_sql(
        "miqat_business_events_total",
        "REPLACE(JSON_VALUE(Labels, '$.event'), 'background_job_', '')",
        "-- The recommendation worker and anything else that runs on a timer. A job that\n"
        "-- stops succeeding is invisible to request metrics: no user is waiting on it.",
        event_filter="JSON_VALUE(Labels, '$.event') IN ('background_job_succeeded', 'background_job_failed')"))
    set_sql(element("panel-55"), raw_rate_sql(
        "miqat_business_events_total",
        "JSON_VALUE(Labels, '$.detail')",
        "-- Tokens in and out, per minute. The cost of the feature in the only unit the\n"
        "-- provider bills in, and the one number that predicts an unexpected invoice.",
        event_filter="JSON_VALUE(Labels, '$.event') = 'ai_tokens'"))
    set_sql(element("panel-56"), raw_table_sql(
        "miqat_business_events_total",
        "JSON_VALUE(Labels, '$.detail') AS outcome",
        "b.outcome",
        """SELECT
    outcome AS [Outcome],
    CAST(SUM(delta) AS FLOAT) AS [Calls]
FROM deltas
GROUP BY outcome
ORDER BY [Calls] DESC""",
        "-- Calls to the model with how each ended. The AI client counts a call that\n"
        "-- answered with a body it could not read as a failure, which the transport never sees.",
        extra_filter="JSON_VALUE(Labels, '$.event') = 'ai_request'"))
    set_sql(element("panel-58"), raw_rate_sql(
        "miqat_business_events_total",
        "JSON_VALUE(Labels, '$.detail')",
        "-- Which form people get wrong. Miqat answers a failed validation with HTTP 200 and a\n"
        "-- Result body, so it never appears in the status codes - this is the only place it shows.",
        event_filter="JSON_VALUE(Labels, '$.event') = 'validation_failed'"))
    set_sql(element("panel-59"), raw_rate_sql(
        "miqat_business_events_total",
        "REPLACE(JSON_VALUE(Labels, '$.event'), 'login_', '')",
        "-- Sign-ins against failed sign-ins. A failure line that rises while successes hold\n"
        "-- is people being turned away from a product that is otherwise fine.",
        event_filter="JSON_VALUE(Labels, '$.event') IN ('login_succeeded', 'login_failed')"))
    set_sql(element("panel-63"), raw_table_sql(
        "miqat_business_events_total",
        "JSON_VALUE(Labels, '$.event') AS event_name,\n"
        "        JSON_VALUE(Labels, '$.detail') AS detail",
        "b.event_name,\n        b.detail",
        """SELECT TOP (40)
    event_name AS [Event],
    ISNULL(detail, '') AS [Detail],
    CAST(SUM(delta) AS FLOAT) AS [Count]
FROM deltas
GROUP BY event_name, detail
ORDER BY [Count] DESC""",
        "-- The closed vocabulary of business events, with the details each one carried.\n"
        "-- The table to read when a label above is not what was expected."))

    # ---- 4. the capacity row: one hour of raw rows, and a restart mark ----------------------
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
    set_sql(element("panel-62"), f"""-- How many restarts happened in the range: rollup hours where uptime fell (including
-- boundary drops between rollup buckets), plus any drop seen in the live last hour.
-- A restart resets every counter on this dashboard, so the number explains a discontinuity
-- elsewhere rather than being one itself.
WITH raw_floor AS (
    SELECT ISNULL(MIN(CollectedAtUtc), CAST('9999-12-31' AS DATETIME2)) AS cutoff
    FROM dbo.MetricSamples
    WHERE MetricName = 'miqat_uptime_seconds'
),
rollup_boundary AS (
    SELECT ISNULL(DATEADD(MINUTE, {ROLLUP_BUCKET}, MAX(BucketStartUtc)), CAST('1900-01-01' AS DATETIME2)) AS end_utc
    FROM dbo.MetricRollups, raw_floor
    WHERE MetricName = 'miqat_uptime_seconds'
      AND BucketMinutes = {ROLLUP_BUCKET}
      AND $__timeFilter(BucketStartUtc)
      AND BucketStartUtc < raw_floor.cutoff
),
rollup_uptime AS (
    SELECT
        BucketStartUtc,
        ValueFirst,
        ValueLast,
        LAG(ValueLast) OVER (ORDER BY BucketStartUtc) AS prev_last
    FROM dbo.MetricRollups
    WHERE MetricName = 'miqat_uptime_seconds'
      AND BucketMinutes = {ROLLUP_BUCKET}
),
raw_samples AS (
    SELECT
        CollectedAtUtc,
        [Value],
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'miqat_uptime_seconds'
),
counts AS (
    SELECT COUNT(*) AS cnt
    FROM rollup_uptime, raw_floor
    WHERE $__timeFilter(BucketStartUtc)
      AND BucketStartUtc < raw_floor.cutoff
      AND (ValueLast < ValueFirst
           OR (prev_last IS NOT NULL AND ValueFirst < prev_last))
    UNION ALL
    SELECT COUNT(*) AS cnt
    FROM raw_samples, rollup_boundary
    WHERE $__timeFilter(CollectedAtUtc)
      AND CollectedAtUtc >= rollup_boundary.end_utc
      AND previous_value IS NOT NULL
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
rollup_boundary AS (
    SELECT ISNULL(DATEADD(MINUTE, {ROLLUP_BUCKET}, MAX(BucketStartUtc)), CAST('1900-01-01' AS DATETIME2)) AS end_utc
    FROM dbo.MetricRollups, raw_floor
    WHERE MetricName = 'miqat_uptime_seconds'
      AND BucketMinutes = {ROLLUP_BUCKET}
      AND $__timeFilter(BucketStartUtc)
      AND BucketStartUtc < raw_floor.cutoff
),
rollup_uptime AS (
    SELECT
        BucketStartUtc,
        ValueFirst,
        ValueLast,
        LAG(ValueLast) OVER (ORDER BY BucketStartUtc) AS prev_last
    FROM dbo.MetricRollups
    WHERE MetricName = 'miqat_uptime_seconds'
      AND BucketMinutes = {ROLLUP_BUCKET}
),
raw_samples AS (
    SELECT
        CollectedAtUtc,
        [Value],
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'miqat_uptime_seconds'
)
SELECT
    BucketStartUtc AS time,
    'Miqat API restarted' AS text
FROM rollup_uptime, raw_floor
WHERE $__timeFilter(BucketStartUtc)
  AND BucketStartUtc < raw_floor.cutoff
  AND (ValueLast < ValueFirst
       OR (prev_last IS NOT NULL AND ValueFirst < prev_last))
UNION ALL
SELECT
    CollectedAtUtc AS time,
    'Miqat API restarted' AS text
FROM raw_samples, rollup_boundary
WHERE $__timeFilter(CollectedAtUtc)
  AND CollectedAtUtc >= rollup_boundary.end_utc
  AND previous_value IS NOT NULL
  AND [Value] < previous_value
ORDER BY 1"""

    # ---- 5. the Site variable has to mean something ----------------------------------------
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

    # ---- 6. freshness has to notice a collector that stopped writing ------------------------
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

    # ---- 7. colour that reports something --------------------------------------------------
    for name in ("panel-33", "panel-34", "panel-35", "panel-36",
                 "panel-41", "panel-42", "panel-43", "panel-44"):
        neutral(element(name))
    thresholds(element("panel-17"), [("green", 0), ("orange", 1), ("red", 5)])
    element("panel-17")["spec"]["description"] = (
        "Mean seconds per request over the range, from histogram growth. Kept beside the "
        "quantiles on purpose: a mean that disagrees with its own p50 is a heavy tail. "
        "Coloured on the same seconds scale as the p95 and p99 above it, which the export left "
        "with a single step and therefore no colour at all.")

    # ---- 8. the range has to be one the raw layer can actually answer ----------------------
    spec["timeSettings"]["from"] = "now-24h"

    # ---- 9. the selector's label, live targets, and current default ------------------------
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

    # ---- 10. four rows left a gutter down their right edge ----------------------------------
    rows = spec["layout"]["spec"]["rows"]

    def item_of(row: dict, name: str) -> dict:
        for item in row["spec"]["layout"]["spec"]["items"]:
            if ((item["spec"].get("element") or {}).get("name")) == name:
                return item["spec"]
        raise SystemExit(f"{name} is not in the row")

    item_of(rows[3], "panel-24")["height"] = 8
    item_of(rows[3], "panel-25")["height"] = 8
    item_of(rows[6], "panel-46")["height"] = 6
    item_of(rows[7], "panel-54")["height"] = 9
    item_of(rows[8], "panel-62")["height"] = 8

    # ---- 11. the reading order the dashboard argues for, in the order it is drawn ----------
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
