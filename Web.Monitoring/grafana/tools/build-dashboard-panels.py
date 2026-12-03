#!/usr/bin/env python3
"""Regenerates the business and routing sections of the Grafana dashboard.

    python3 src/Web.Monitoring/grafana/tools/build-dashboard-panels.py
    python3 src/Web.Monitoring/grafana/tools/verify-dashboard.py

The dashboard is a repository asset, and every panel is a SQL query against
dbo.MetricSamples - the table src/Web.Monitoring writes. Ten of those queries
are long enough that hand-editing the JSON is how they get broken, so the
sections added for the business metrics are generated from this file instead.

The script owns every panel whose id is >= GENERATED_ID_BASE and nothing else:
running it again replaces exactly those and leaves the rest of the dashboard -
including the ids Grafana deep links use - untouched. Between two runs of an
unchanged script only the dashboard's `version` moves, which is how Grafana
notices that a provisioned dashboard changed. Every query follows the
SQL idioms already in the dashboard:
  * counters are differenced with LAG(...) per label set and divided by the
    elapsed seconds of the same label set, so a scrape gap does not distort a rate;
  * gauge families (_max) are read as values, never differenced;
  * $__timeFilter(CollectedAtUtc) scopes every query to the selected range.

Only for maintainers: no build, workflow or deploy reads this file.
"""

import json
import pathlib
import re

GRAFANA_DIR = pathlib.Path(__file__).resolve().parents[1]
DASHBOARD = GRAFANA_DIR / "dashboards" / "wagecore-api-monitoring.json"

# Ids below this belong to the panels that were in the dashboard before the
# business sections were generated; ids at and above it belong to this script.
GENERATED_ID_BASE = 100

BUSINESS_RANGE_DAYS = 30
BUSINESS_RANGE = f"{BUSINESS_RANGE_DAYS}d"

MSSQL = {"type": "mssql", "uid": "wagecore-mssql"}
TIME_SERIES = "time_series"
TABLE = "table"

# --------------------------------------------------------------------------- query helpers


def strip_and(condition):
    """The callers pass \"AND x = 1\" out of habit; only the condition belongs here."""
    return re.sub(r"^\s*AND\s+", "", condition, flags=re.IGNORECASE).strip()


def timeseries_rate(counter, series_sql, extra_where="", comment="", metric_name=None):
    """Per-minute rate of one counter, one line per label value.

    series_sql is a SQL expression producing the series name, and must also be
    used as the grouping expression.
    """
    metric_name = metric_name or counter
    condition = strip_and(extra_where)
    where = f"      AND {condition}\n" if condition else ""
    return f"""{comment}WITH samples AS (
    SELECT
        CollectedAtUtc,
        [Value],
        {series_sql} AS series_name,
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value,
        LAG(CollectedAtUtc) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_at
    FROM dbo.MetricSamples
    WHERE MetricName = '{metric_name}'
      AND $__timeFilter(CollectedAtUtc)
{where})
SELECT
    $__timeGroupAlias(CollectedAtUtc, $__interval),
    series_name AS metric,
    CAST(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END) * 60.0
         / NULLIF(SUM(DATEDIFF(SECOND, previous_at, CollectedAtUtc)), 0) AS FLOAT) AS value
FROM samples
WHERE previous_value IS NOT NULL
GROUP BY $__timeGroup(CollectedAtUtc, $__interval), series_name
ORDER BY 1"""


def timeseries_rate_union(parts, comment="", series_alias="series_name"):
    """One per-minute rate chart fed by several families.

    Each part is a (metric name, series expression, extra filter) triple. The LAG
    partition stays on Labels, which is unique inside a family, so the families
    never mix their previous values.
    """
    selects = []
    for metric_name, series_sql, extra_where in parts:
        condition = strip_and(extra_where)
        where = f"\n      AND {condition}" if condition else ""
        selects.append(
            f"""    SELECT
        CollectedAtUtc,
        Labels,
        [Value],
        {series_sql} AS {series_alias},
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value,
        LAG(CollectedAtUtc) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_at
    FROM dbo.MetricSamples
    WHERE MetricName = '{metric_name}'
      AND $__timeFilter(CollectedAtUtc){where}""")

    members = "\nUNION ALL\n".join(selects)
    return f"""{comment}WITH samples AS (
{members}
)
SELECT
    $__timeGroupAlias(CollectedAtUtc, $__interval),
    {series_alias} AS metric,
    CAST(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END) * 60.0
         / NULLIF(SUM(DATEDIFF(SECOND, previous_at, CollectedAtUtc)), 0) AS FLOAT) AS value
FROM samples
WHERE previous_value IS NOT NULL
GROUP BY $__timeGroup(CollectedAtUtc, $__interval), {series_alias}
ORDER BY 1"""


def stat_delta(counter, label_filter="", comment="", metric_name=None):
    """One counter (optionally one label set) -> its total growth over the range."""
    metric_name = metric_name or counter
    where = f"      AND {label_filter}\n" if label_filter else ""
    return f"""{comment}WITH samples AS (
    SELECT
        CollectedAtUtc,
        [Value],
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = '{metric_name}'
      AND $__timeFilter(CollectedAtUtc)
{where})
SELECT CAST(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END) AS FLOAT) AS value
FROM samples
WHERE previous_value IS NOT NULL"""


def stat_ratio(scope_filter, numerator_filter, comment="", metric_name="wagecore_business_operations_total"):
    """Share of one operation's outcomes that match a filter, in percent.

    The denominator is the same operation's total, not the whole family: a ratio
    of one result against every business operation would be meaningless.
    """
    return f"""{comment}WITH samples AS (
    SELECT
        CollectedAtUtc,
        [Value],
        JSON_VALUE(Labels, '$.operation') AS operation,
        JSON_VALUE(Labels, '$.result') AS result,
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = '{metric_name}'
      AND $__timeFilter(CollectedAtUtc)
), deltas AS (
    SELECT
        operation,
        result,
        CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END AS delta
    FROM samples
    WHERE previous_value IS NOT NULL
      AND {scope_filter}
)
SELECT CAST(100.0 * SUM(CASE WHEN {numerator_filter} THEN delta ELSE 0 END)
            / NULLIF(SUM(delta), 0) AS FLOAT) AS value
FROM deltas"""


def stat_event_delta(event, comment="", metric_name="wagecore_business_events_total"):
    """One weighted event -> its total growth over the range."""
    return stat_delta(metric_name, f"JSON_VALUE(Labels, '$.event') = '{event}'", comment)


def stat_average_duration(operation, comment="", metric_name="wagecore_business_operation_duration_seconds"):
    """Mean seconds of one operation over the range, in milliseconds."""
    return f"""{comment}WITH samples AS (
    SELECT
        CollectedAtUtc,
        MetricName,
        [Value],
        LAG([Value]) OVER (PARTITION BY MetricName ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName IN ('{metric_name}_sum', '{metric_name}_count')
      AND JSON_VALUE(Labels, '$.operation') = '{operation}'
      AND $__timeFilter(CollectedAtUtc)
)
SELECT CAST(1000.0 * SUM(CASE WHEN MetricName = '{metric_name}_sum'
                               AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END)
            / NULLIF(SUM(CASE WHEN MetricName = '{metric_name}_count'
                              AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END), 0)
            AS FLOAT) AS value
FROM samples
WHERE previous_value IS NOT NULL"""


# --------------------------------------------------------------------------- panel builders


def raw_target(sql, fmt):
    # rawQuery is not decoration: without it the MSSQL data source ignores rawSql and
    # builds a query from the (empty) builder fields, which is what made the generated
    # panels answer with an error instead of data.
    return {
        "refId": "A",
        "datasource": MSSQL,
        "format": fmt,
        "rawQuery": True,
        "rawSql": sql,
    }


def panel_new_id(panel_id, title, panel_type, grid_pos, sql, fmt, field_config,
                 options, description=None):
    panel = {
        "datasource": MSSQL,
        "fieldConfig": field_config,
        "gridPos": grid_pos,
        "id": panel_id,
        "options": options,
        "targets": [raw_target(sql, fmt)],
        "title": title,
        "type": panel_type,
    }
    if description:
        panel["description"] = description
    return panel


def field_defaults(**overrides):
    defaults = {"color": {"mode": "palette-classic"}}
    defaults.update(overrides)
    return {"defaults": defaults, "overrides": []}


def time_series_field(unit="short", decimals=2, thresholds=None, fill=10, stacking="none"):
    defaults = {
        "unit": unit,
        "min": 0,
        "color": {"mode": "palette-classic"},
        "custom": {
            "drawStyle": "line",
            "lineInterpolation": "smooth",
            "lineWidth": 1,
            "fillOpacity": fill,
            "gradientMode": "opacity",
            "showPoints": "never",
            "pointSize": 5,
            "spanNulls": False,
            "stacking": {"mode": stacking, "group": "A"},
            "axisPlacement": "auto",
            "axisSoftMin": 0,
            "scaleDistribution": {"type": "linear"},
            "hideFrom": {"legend": False, "tooltip": False, "viz": False},
            "thresholdsStyle": {"mode": "off"},
        },
        "decimals": decimals,
    }
    if thresholds:
        defaults["thresholds"] = thresholds
    return {"defaults": defaults, "overrides": []}


def stat_field(unit="short", decimals=0, steps=None, color_mode="value"):
    return {
        "defaults": {
            "unit": unit,
            "color": {"mode": "thresholds"},
            "thresholds": {"mode": "absolute",
                           "steps": steps or [{"color": "text", "value": None}]},
            "decimals": decimals,
        },
        "overrides": [],
    }


def table_field(overrides=None, unit="short"):
    return {
        "defaults": {
            "unit": unit,
            "custom": {"align": "auto", "cellOptions": {"type": "auto"},
                       "inspect": False, "filterable": False},
        },
        "overrides": overrides or [],
    }


def gauge_column(name, steps, unit="short"):
    return {
        "matcher": {"id": "byName", "options": name},
        "properties": [
            {"id": "custom.cellOptions", "value": {"type": "gauge", "mode": "gradient"}},
            {"id": "min", "value": 0},
            {"id": "unit", "value": unit},
            {"id": "color", "value": {"mode": "thresholds"}},
            {"id": "thresholds", "value": {"mode": "absolute", "steps": steps}},
        ],
    }


def number_column(name, unit="short", decimals=0):
    return {
        "matcher": {"id": "byName", "options": name},
        "properties": [
            {"id": "unit", "value": unit},
            {"id": "decimals", "value": decimals},
        ],
    }


TIME_SERIES_OPTIONS = {
    "legend": {"showLegend": True, "displayMode": "list", "placement": "bottom",
               "calcs": ["mean", "max"]},
    "tooltip": {"mode": "multi", "sort": "desc"},
}

STAT_OPTIONS = {
    "reduceOptions": {"calcs": ["lastNotNull"], "fields": "/value/", "values": False},
    "colorMode": "value",
    "graphMode": "none",
    "justifyMode": "auto",
    "textMode": "auto",
    "wideLayout": True,
    "orientation": "auto",
}

TABLE_OPTIONS = {
    "showHeader": True,
    "cellHeight": "sm",
    "footer": {"countRows": False, "fields": "", "reducer": ["sum"], "show": False},
}

# Step lists, not threshold objects: stat_field(steps=...) and gauge_column(name, steps)
# wrap them in {"mode": "absolute", "steps": ...}. Passing a whole object here nested the
# block one level too deep, which Grafana cannot read.
GREEN_ORANGE_RED = [{"color": "green", "value": None},
                    {"color": "orange", "value": 1},
                    {"color": "red", "value": 5}]

GREEN_ORANGE = [{"color": "green", "value": None},
                {"color": "orange", "value": 1}]

RED_WHEN_POSITIVE = [{"color": "green", "value": None},
                     {"color": "red", "value": 1}]

GREEN_WHEN_HIGH = [{"color": "red", "value": None},
                   {"color": "orange", "value": 90},
                   {"color": "green", "value": 99}]


# Every panel carries a description: the dashboard is read by whoever is on call,
# and a panel that needs the README open beside it is a panel that will be misread.
DESCRIPTIONS = {
    "Sign-in per minute by outcome": "Every OTP verification, split by what happened to the code. "
        "Reads as the answer to \"why can people not log in?\" - expired codes arrived late, "
        "wrong_code was mistyped, attempts_exceeded was someone guessing.",
    "Codes requested per minute by outcome": "Calls for a login code and what the API did with them: "
        "issued a new one, reused a live one, refused as throttled, or failed to send.",
    "Accounts and sessions per minute": "Registrations, sign-ins and completed profiles per minute. "
        "Sign-ins far above registrations is a returning user base; profiles far below "
        "registrations is a funnel that loses people at the profile step.",
    "Payment pipeline per minute": "Receipts submitted by buyers against receipts decided by reviewers. "
        "The two diverging is the review backlog growing.",
    "Revenue per minute (rial)": "Money accepted per minute, in rials. Spiky by nature - a subscription "
        "is one large event - so read it as a rate, and use the range total for a sum.",
    "Subscriptions issued per minute": "Paid subscriptions against free grants, per minute. The paid line is "
        "the number that funds the product.",
    "Money by kind (range)": "Every counted money stream in the range: what was received (subscription.paid, "
        "subscription.payment_due) and what was paid out through payroll (payroll.issued_net, payroll.paid_net).",
    "Payment decisions per minute": "Approvals and rejections per minute: the throughput of the receipt review.",
    "Payslips issued (range)": "Payslips calculated and stored in the range.",
    "Payslips recalculated (range)": "Payslips whose numbers changed: a salary decree edited after the period, "
        "or work input corrected late. Every one is a customer seeing different numbers.",
    "Payroll net recorded (range)": "Net pay on the payslips issued in the range, in rials: the size of the work "
        "the product is trusted with.",
    "Import rows rejected (range)": "Excel rows the importer refused. The import is all-or-nothing, so one "
        "rejected row means the whole file was refused and the user has to fix it.",
    "Payslip lifecycle per minute": "The month's work as it moves: issued, approved, paid, reverted. A steady "
        "approved line with no paid line under it is the backlog to chase.",
    "Payroll import per minute": "Excel imports: files committed or rejected, and the rows inside them accepted "
        "or refused. A spike in refused rows is usually a template that changed.",
    "Average payroll calculation time": "How long one payroll calculation takes, averaged per minute. This is the "
        "product's own slowest operation: it walks the labour law rules, the formulas and the "
        "employee's history for every payslip.",
    "Top routes (range)": "Which endpoints are used, and which ones answer errors. The route is the template the "
        "request matched, so this stays one row per endpoint however many ids were passed to it.",
    "Top routes by client errors (range)": "The endpoints clients are most often refused on. The route label "
        "carries the status class, not the numeric code, so 403 and 429 are told apart by the "
        "blocked-requests and 429 panels above.",
    "Slowest routes since API start": "The worst single response per endpoint since the API started: which endpoint "
        "to open when the average is fine but somebody waited.",
    "Blocked requests per minute by gate": "Which gate turns users away: an unfinished profile or a subscription "
        "that is not active. Each one is a different fix.",
    "Database commands by source (range)": "The hand-written Dapper statements against the EF Core contexts, and how "
        "each path ends.",
    "Slow database commands (range)": "Commands slower than Metrics:SlowDbCommandMilliseconds (500ms by default). "
        "Each one is a query to open, not a statistic.",
    "Operations and outcomes (range)": "Every business operation with every result it returned. This is the table "
        "to read when a label value somewhere else is not what you expected: it says what the "
        "vocabulary actually is.",
    "Slowest operations (range)": "Average and worst time per business operation. The average is what the user "
        "feels, the slowest is what to fix first.",
}


def build_sections():
    """The new rows and their panels, in dashboard order."""
    sections = []

    # ----------------------------------------------------------- business: sign-up
    signup = {
        "title": "Business - sign-up and sign-in",
        "panels": [
            panel_new_id(
                0, "Registrations (range)", "stat",
                {"h": 4, "w": 4, "x": 0, "y": 0},
                stat_delta("wagecore_business_events_total", "JSON_VALUE(Labels, '$.event') = 'user.registered'",
                           comment="-- New accounts created in the selected range. A flat zero\n-- while traffic is healthy means the funnel is broken, not quiet.\n"),
                TABLE, stat_field(), STAT_OPTIONS,
                "Counted where VerifyOtp writes a new user."),
            panel_new_id(
                0, "Logins (range)", "stat",
                {"h": 4, "w": 4, "x": 4, "y": 0},
                stat_delta("wagecore_business_events_total", "JSON_VALUE(Labels, '$.event') = 'user.logged_in'",
                           comment="-- Successful sign-ins: people who came back.\n"),
                TABLE, stat_field(), STAT_OPTIONS,
                "Counted where VerifyOtp issues a token to an existing user."),
            panel_new_id(
                0, "Profiles completed (range)", "stat",
                {"h": 4, "w": 4, "x": 8, "y": 0},
                stat_delta("wagecore_business_events_total", "JSON_VALUE(Labels, '$.event') = 'profile.completed'",
                           comment="-- Registrations that filled the profile in: the step between\n-- \"has an account\" and \"can use the product\".\n"),
                TABLE, stat_field(), STAT_OPTIONS,
                "The gap between this and Logins is where the sign-up loses people."),
            panel_new_id(
                0, "OTP verify success rate (range)", "stat",
                {"h": 4, "w": 4, "x": 12, "y": 0},
                stat_ratio(
                    "operation = 'otp.verify'", "result = 'success'",
                    comment="-- Share of code submissions that signed somebody in. A drop here is\n-- what \"users cannot log in\" looks like before anyone complains.\n"),
                TABLE, stat_field(unit="percent", decimals=1,
                                  steps=[{"color": "red", "value": None},
                                         {"color": "orange", "value": 90},
                                         {"color": "green", "value": 97}]),
                STAT_OPTIONS,
                "Expired codes, wrong codes and exceeded attempts are all failures here."),
            panel_new_id(
                0, "SMS failures (range)", "stat",
                {"h": 4, "w": 4, "x": 16, "y": 0},
                stat_delta("wagecore_business_operations_total",
                           "JSON_VALUE(Labels, '$.operation') LIKE 'sms.%' AND JSON_VALUE(Labels, '$.result') = 'failed'",
                           comment="-- Messages that the provider could not deliver. The login code is\n-- the only way into the product, so this is never a cosmetic number.\n"),
                TABLE, stat_field(steps=RED_WHEN_POSITIVE), STAT_OPTIONS,
                "Every sms.<template> operation whose outcome was 'failed'."),
            panel_new_id(
                0, "Blocked requests (range)", "stat",
                {"h": 4, "w": 4, "x": 20, "y": 0},
                stat_delta("wagecore_requests_blocked_total",
                           comment="-- Requests refused by a business gate: an incomplete profile or an\n-- expired subscription. The 403s nobody sees in a dashboard otherwise.\n"),
                TABLE, stat_field(steps=GREEN_ORANGE), STAT_OPTIONS,
                "Both gates, summed. The per-gate split is the next row."),
            panel_new_id(
                0, "Sign-in per minute by outcome", "timeseries",
                {"h": 8, "w": 12, "x": 0, "y": 4},
                timeseries_rate(
                    "wagecore_business_operations_total",
                    "JSON_VALUE(Labels, '$.result')",
                    "      AND JSON_VALUE(Labels, '$.operation') = 'otp.verify'",
                    comment="-- Every code submission per minute, split by what happened to it.\n-- \"expired\" says the code arrived late, \"wrong_code\" says it was\n-- mistyped, \"attempts_exceeded\" says someone was guessing.\n"),
                TIME_SERIES, time_series_field(fill=15, stacking="normal"), TIME_SERIES_OPTIONS),
            panel_new_id(
                0, "Codes requested per minute by outcome", "timeseries",
                {"h": 8, "w": 12, "x": 12, "y": 4},
                timeseries_rate(
                    "wagecore_business_operations_total",
                    "JSON_VALUE(Labels, '$.result')",
                    "      AND JSON_VALUE(Labels, '$.operation') = 'otp.request'",
                    comment="-- Who asked for a login code and what the product did:\n-- issued a new one, reused a live one, refused as throttled.\n"),
                TIME_SERIES, time_series_field(fill=15, stacking="normal"), TIME_SERIES_OPTIONS),
            panel_new_id(
                0, "Accounts and sessions per minute", "timeseries",
                {"h": 7, "w": 24, "x": 0, "y": 12},
                timeseries_rate(
                    "wagecore_business_events_total",
                    "JSON_VALUE(Labels, '$.event')",
                    "      AND JSON_VALUE(Labels, '$.event') IN ('user.registered', 'user.logged_in', 'profile.completed')",
                    comment="-- Registrations, sign-ins and finished profiles per minute.\n-- Sign-ins far above registrations is a healthy, returning user base.\n"),
                TIME_SERIES, time_series_field(fill=10), TIME_SERIES_OPTIONS),
        ],
    }
    sections.append(signup)

    # ----------------------------------------------------------- business: money
    money = {
        "title": "Business - payments, subscriptions and revenue",
        "panels": [
            panel_new_id(
                0, "Payment approval rate (range)", "stat",
                {"h": 4, "w": 5, "x": 0, "y": 0},
                stat_ratio(
                    "operation = 'subscription.payment_decided'", "result = 'approved'",
                    comment="-- Approved share of every receipt a reviewer decided on. Both a\n-- product and a support signal: a falling rate means receipts are\n-- arriving wrong, or the review is refusing more than it should.\n"),
                TABLE, stat_field(unit="percent", decimals=1,
                                  steps=[{"color": "red", "value": None},
                                         {"color": "orange", "value": 60},
                                         {"color": "green", "value": 80}]),
                STAT_OPTIONS,
                "Decisions only: receipts still waiting to be reviewed are not in this number."),
            panel_new_id(
                0, "Subscriptions issued (range)", "stat",
                {"h": 4, "w": 5, "x": 5, "y": 0},
                stat_delta("wagecore_business_operations_total",
                           "JSON_VALUE(Labels, '$.operation') = 'subscription.issued'",
                           comment="-- Subscriptions that came into existence: paid ones and free grants.\n"),
                TABLE, stat_field(), STAT_OPTIONS,
                "One per subscription the issuer committed."),
            panel_new_id(
                0, "Revenue counted (range)", "stat",
                {"h": 4, "w": 5, "x": 10, "y": 0},
                stat_delta("wagecore_business_amount_rial_total", "JSON_VALUE(Labels, '$.kind') = 'subscription.paid'",
                           comment="-- Rials of approved receipts in the range, as the API counted them.\n-- A counter of money accepted, not an accounting figure.\n"),
                TABLE, stat_field(unit="currencyIRR", decimals=0), STAT_OPTIONS,
                "Amounts are recorded in rials by the subscription issuer."),
            panel_new_id(
                0, "Subscription days granted (range)", "stat",
                {"h": 4, "w": 5, "x": 15, "y": 0},
                stat_delta("wagecore_business_events_total", "JSON_VALUE(Labels, '$.event') = 'subscription.days_granted'",
                           comment="-- Days of service handed out in the range: the size of what was\n-- sold, which the subscription count alone does not tell.\n"),
                TABLE, stat_field(unit="d"), STAT_OPTIONS,
                "Weighted event: one observation of subscription.days_granted carries its days as the value."),
            panel_new_id(
                0, "Pay-as-you-go volume (range)", "stat",
                {"h": 4, "w": 4, "x": 20, "y": 0},
                stat_event_delta("payroll.record_paid",
                                 comment="-- Payslips marked as paid: how much the product is actually being\n-- used to pay people, which is the number that keeps a customer.\n"),
                TABLE, stat_field(), STAT_OPTIONS,
                "Weighted event: marking ten records at once adds ten."),
            panel_new_id(
                0, "Payment pipeline per minute", "timeseries",
                {"h": 8, "w": 12, "x": 0, "y": 4},
                timeseries_rate(
                    "wagecore_business_operations_total",
                    "CONCAT(JSON_VALUE(Labels, '$.operation'), ' / ', JSON_VALUE(Labels, '$.result'))",
                    "      AND JSON_VALUE(Labels, '$.operation') LIKE 'subscription.payment_%'",
                    comment="-- Receipts sent by buyers against decisions made by reviewers:\n-- submitted, approved, rejected. The two lines diverging is the\n-- review backlog building up.\n"),
                TIME_SERIES, time_series_field(fill=15), TIME_SERIES_OPTIONS),
            panel_new_id(
                0, "Revenue per minute (rial)", "timeseries",
                {"h": 8, "w": 12, "x": 12, "y": 4},
                timeseries_rate(
                    "wagecore_business_amount_rial_total",
                    "'approved receipts'",
                    "      AND JSON_VALUE(Labels, '$.kind') = 'subscription.paid'",
                    comment="-- Money accepted per minute. Read it as a rate, not as a daily total:\n-- a subscription is a single large event, so the line is spiky.\n"),
                TIME_SERIES, time_series_field(unit="currencyIRR", decimals=0, fill=15),
                TIME_SERIES_OPTIONS),
            panel_new_id(
                0, "Subscriptions issued per minute", "timeseries",
                {"h": 7, "w": 12, "x": 0, "y": 12},
                timeseries_rate(
                    "wagecore_business_operations_total",
                    "JSON_VALUE(Labels, '$.result')",
                    "      AND JSON_VALUE(Labels, '$.operation') = 'subscription.issued'",
                    comment="-- Paid subscriptions against free grants, per minute.\n"),
                TIME_SERIES, time_series_field(fill=15, stacking="normal"), TIME_SERIES_OPTIONS),
            panel_new_id(
                0, "Review time per minute", "timeseries",
                {"h": 7, "w": 12, "x": 12, "y": 12},
                """-- How long a receipt waited between being uploaded and being decided on,
-- averaged over the decisions taken in that minute. This is the age of the
-- receipts the reviewers closed, so it trails a queue that is growing.
WITH samples AS (
    SELECT
        CollectedAtUtc,
        MetricName,
        [Value],
        LAG([Value]) OVER (PARTITION BY MetricName ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName IN ('wagecore_business_operation_duration_seconds_sum',
                         'wagecore_business_operation_duration_seconds_count')
      AND JSON_VALUE(Labels, '$.operation') = 'subscription.review'
      AND $__timeFilter(CollectedAtUtc)
)
SELECT
    $__timeGroupAlias(CollectedAtUtc, $__interval),
    'average review time' AS metric,
    CAST(SUM(CASE WHEN MetricName = 'wagecore_business_operation_duration_seconds_sum'
                  AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END)
         / NULLIF(SUM(CASE WHEN MetricName = 'wagecore_business_operation_duration_seconds_count'
                           AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END), 0)
         / 3600.0 AS FLOAT) AS value
FROM samples
WHERE previous_value IS NOT NULL
GROUP BY $__timeGroup(CollectedAtUtc, $__interval)
ORDER BY 1""",
                TIME_SERIES, time_series_field(unit="h", decimals=2, fill=15), TIME_SERIES_OPTIONS,
                "The duration is measured from the receipt's own upload timestamp."),
            panel_new_id(
                0, "Money by kind (range)", "table",
                {"h": 6, "w": 12, "x": 0, "y": 19},
                """-- Every counted money stream in the range: what was received, what was
-- paid out through payroll. Rials, as the API recorded them.
WITH samples AS (
    SELECT
        CollectedAtUtc,
        JSON_VALUE(Labels, '$.kind') AS kind,
        [Value],
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'wagecore_business_amount_rial_total'
      AND $__timeFilter(CollectedAtUtc)
)
SELECT
    kind AS [Kind],
    CAST(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END) AS FLOAT) AS [Rials]
FROM samples
WHERE previous_value IS NOT NULL
GROUP BY kind
ORDER BY [Rials] DESC""",
                TABLE,
                table_field(overrides=[gauge_column("Rials", GREEN_ORANGE, unit="currencyIRR")]),
                TABLE_OPTIONS),
            panel_new_id(
                0, "Payment decisions per minute", "timeseries",
                {"h": 6, "w": 12, "x": 12, "y": 19},
                timeseries_rate(
                    "wagecore_business_operations_total",
                    "JSON_VALUE(Labels, '$.result')",
                    "      AND JSON_VALUE(Labels, '$.operation') = 'subscription.payment_decided'",
                    comment="-- Approvals and rejections per minute: the throughput of the review.\n"),
                TIME_SERIES, time_series_field(fill=15, stacking="normal"), TIME_SERIES_OPTIONS),
        ],
    }
    sections.append(money)

    # ----------------------------------------------------------- business: payroll
    payroll = {
        "title": "Business - payroll work",
        "panels": [
            panel_new_id(
                0, "Payslips issued (range)", "stat",
                {"h": 4, "w": 6, "x": 0, "y": 0},
                stat_delta("wagecore_business_operations_total",
                           "JSON_VALUE(Labels, '$.operation') = 'payroll.issue' AND JSON_VALUE(Labels, '$.result') = 'issued'",
                           comment="-- Payslips calculated and stored in the range.\n"),
                TABLE, stat_field(), STAT_OPTIONS),
            panel_new_id(
                0, "Payslips recalculated (range)", "stat",
                {"h": 4, "w": 6, "x": 6, "y": 0},
                stat_delta("wagecore_business_operations_total",
                           "JSON_VALUE(Labels, '$.operation') = 'payroll.issue' AND JSON_VALUE(Labels, '$.result') = 'updated'",
                           comment="-- Existing payslips whose numbers changed: a salary decree edited\n-- after the period, or work input corrected late.\n"),
                TABLE, stat_field(steps=GREEN_ORANGE), STAT_OPTIONS),
            panel_new_id(
                0, "Payroll net recorded (range)", "stat",
                {"h": 4, "w": 6, "x": 12, "y": 0},
                stat_delta("wagecore_business_amount_rial_total", "JSON_VALUE(Labels, '$.kind') = 'payroll.paid_net'",
                           comment="-- Net pay on the payslips marked as paid in the range. The size of\n-- the work the product is trusted with.\n"),
                TABLE, stat_field(unit="currencyIRR", decimals=0), STAT_OPTIONS),
            panel_new_id(
                0, "Import rows rejected (range)", "stat",
                {"h": 4, "w": 6, "x": 18, "y": 0},
                stat_delta("wagecore_business_events_total", "JSON_VALUE(Labels, '$.event') = 'payroll.import_rows_failed'",
                           comment="-- Excel rows the importer refused. The import is all-or-nothing, so\n-- one rejected row means the whole file was refused.\n"),
                TABLE, stat_field(steps=RED_WHEN_POSITIVE), STAT_OPTIONS),
            panel_new_id(
                0, "Payslip lifecycle per minute", "timeseries",
                {"h": 8, "w": 12, "x": 0, "y": 4},
                timeseries_rate_union(
                    [
                        ("wagecore_business_operations_total",
                         "CONCAT(JSON_VALUE(Labels, '$.operation'), ' / ', JSON_VALUE(Labels, '$.result'))",
                         "JSON_VALUE(Labels, '$.operation') = 'payroll.issue'"),
                        ("wagecore_business_events_total",
                         "JSON_VALUE(Labels, '$.event')",
                         "JSON_VALUE(Labels, '$.event') IN ('payroll.record_approved', 'payroll.record_paid', 'payroll.record_reverted')"),
                    ],
                    comment="-- The month's work as it moves: issued, approved, paid, reverted.\n-- Approved without paid on the same day is the backlog to chase.\n"),
                TIME_SERIES, time_series_field(fill=15), TIME_SERIES_OPTIONS),
            panel_new_id(
                0, "Payroll import per minute", "timeseries",
                {"h": 8, "w": 12, "x": 12, "y": 4},
                timeseries_rate(
                    "wagecore_business_events_total",
                    "JSON_VALUE(Labels, '$.event')",
                    "      AND JSON_VALUE(Labels, '$.event') LIKE 'payroll.import%'",
                    comment="-- Excel imports: files committed or rejected, and the rows inside\n-- them that were accepted or refused. A spike in failed rows is a\n-- template that changed, not a customer mistake.\n"),
                TIME_SERIES, time_series_field(fill=15), TIME_SERIES_OPTIONS),
            panel_new_id(
                0, "Average payroll calculation time", "timeseries",
                {"h": 7, "w": 12, "x": 0, "y": 12},
                """-- How long one payroll calculation takes, averaged per minute. This is the
-- product's own slowest operation: it walks the labour law rules, the
-- formulas and the employee's history for every payslip.
WITH samples AS (
    SELECT
        CollectedAtUtc,
        MetricName,
        [Value],
        LAG([Value]) OVER (PARTITION BY MetricName ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName IN ('wagecore_business_operation_duration_seconds_sum',
                         'wagecore_business_operation_duration_seconds_count')
      AND JSON_VALUE(Labels, '$.operation') = 'payroll.calculate'
      AND $__timeFilter(CollectedAtUtc)
)
SELECT
    $__timeGroupAlias(CollectedAtUtc, $__interval),
    'average calculation time' AS metric,
    CAST(1000.0 * SUM(CASE WHEN MetricName = 'wagecore_business_operation_duration_seconds_sum'
                           AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END)
         / NULLIF(SUM(CASE WHEN MetricName = 'wagecore_business_operation_duration_seconds_count'
                           AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END), 0) AS FLOAT) AS value
FROM samples
WHERE previous_value IS NOT NULL
GROUP BY $__timeGroup(CollectedAtUtc, $__interval)
ORDER BY 1""",
                TIME_SERIES, time_series_field(unit="ms", decimals=1, fill=15), TIME_SERIES_OPTIONS),
            panel_new_id(
                0, "Slowest operation since API start", "timeseries",
                {"h": 7, "w": 12, "x": 12, "y": 12},
                """-- The worst single run of each business operation since the API started.
-- It climbs in steps and drops to nothing when the API restarts, so a step
-- is one slow request and the reset is not an outage.
SELECT
    $__timeGroupAlias(CollectedAtUtc, $__interval),
    JSON_VALUE(Labels, '$.operation') AS metric,
    CAST(1000.0 * [Value] AS FLOAT) AS value
FROM dbo.MetricSamples
WHERE MetricName = 'wagecore_business_operation_duration_seconds_max'
  AND JSON_VALUE(Labels, '$.operation') <> 'other'
  AND $__timeFilter(CollectedAtUtc)
ORDER BY 1""",
                TIME_SERIES, time_series_field(unit="ms", decimals=1, fill=0), TIME_SERIES_OPTIONS,
                "Read as \"since the process started\", like the response-time maximum above."),
        ],
    }
    sections.append(payroll)

    # ----------------------------------------------------------- where the work goes
    routing = {
        "title": "Where the work goes",
        "panels": [
            panel_new_id(
                0, "Top routes (range)", "table",
                {"h": 8, "w": 8, "x": 0, "y": 0},
                """-- Which endpoint is being used, and which one is answering errors.
-- The route is the template the request matched, so this stays one row per
-- endpoint no matter how many ids were passed to it.
WITH samples AS (
    SELECT
        CollectedAtUtc,
        JSON_VALUE(Labels, '$.route') AS route,
        JSON_VALUE(Labels, '$.method') AS method,
        JSON_VALUE(Labels, '$.status') AS status_class,
        [Value],
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'wagecore_http_route_requests_total'
      AND $__timeFilter(CollectedAtUtc)
)
SELECT TOP (20)
    route AS [Route],
    method AS [Method],
    CAST(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END) AS FLOAT) AS [Requests],
    CAST(100.0 * SUM(CASE WHEN status_class IN ('4xx', '5xx') AND [Value] >= previous_value
                          THEN [Value] - previous_value ELSE 0 END)
         / NULLIF(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END), 0) AS FLOAT) AS [Failed %]
FROM samples
WHERE previous_value IS NOT NULL
GROUP BY route, method
ORDER BY [Requests] DESC""",
                TABLE,
                table_field(overrides=[
                    gauge_column("Requests", GREEN_ORANGE),
                    number_column("Failed %", unit="percent", decimals=1),
                ]),
                TABLE_OPTIONS),
            panel_new_id(
                0, "Top routes by client errors (range)", "table",
                {"h": 8, "w": 8, "x": 8, "y": 0},
                """-- The routes a client is most often refused on. The route label carries the
-- status class, not the numeric code, to keep one row per endpoint: for the
-- exact code read the two panels that do carry it, blocked requests and the
-- 429 chart in the row above.
WITH samples AS (
    SELECT
        CollectedAtUtc,
        JSON_VALUE(Labels, '$.route') AS route,
        JSON_VALUE(Labels, '$.status') AS status_class,
        [Value],
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'wagecore_http_route_requests_total'
      AND $__timeFilter(CollectedAtUtc)
)
SELECT TOP (20)
    route AS [Route],
    CAST(SUM(CASE WHEN status_class = '4xx' AND [Value] >= previous_value
                  THEN [Value] - previous_value ELSE 0 END) AS FLOAT) AS [Client errors]
FROM samples
WHERE previous_value IS NOT NULL
GROUP BY route
ORDER BY [Client errors] DESC""",
                TABLE,
                table_field(overrides=[gauge_column("Client errors", GREEN_ORANGE)]),
                TABLE_OPTIONS),
            panel_new_id(
                0, "Slowest routes since API start", "timeseries",
                {"h": 8, "w": 8, "x": 16, "y": 0},
                """-- The worst single response time per route since the API started: the
-- panel that says which endpoint to look at when the average is fine but
-- somebody waited.
SELECT
    $__timeGroupAlias(CollectedAtUtc, $__interval),
    CONCAT(JSON_VALUE(Labels, '$.route'), ' ', JSON_VALUE(Labels, '$.method')) AS metric,
    CAST(1000.0 * [Value] AS FLOAT) AS value
FROM dbo.MetricSamples
WHERE MetricName = 'wagecore_http_route_duration_seconds_max'
  AND JSON_VALUE(Labels, '$.route') <> 'other'
  AND $__timeFilter(CollectedAtUtc)
ORDER BY 1""",
                TIME_SERIES, time_series_field(unit="ms", decimals=1, fill=0), TIME_SERIES_OPTIONS),
            panel_new_id(
                0, "Blocked requests per minute by gate", "timeseries",
                {"h": 7, "w": 8, "x": 0, "y": 8},
                timeseries_rate(
                    "wagecore_requests_blocked_total",
                    "JSON_VALUE(Labels, '$.gate')",
                    comment="-- Which gate is turning users away: an unfinished profile, or a\n-- subscription that is not active. Each one is a different fix.\n"),
                TIME_SERIES, time_series_field(fill=15, stacking="normal"), TIME_SERIES_OPTIONS),
            panel_new_id(
                0, "Database commands by source (range)", "table",
                {"h": 7, "w": 8, "x": 8, "y": 8},
                """-- Read and written paths side by side: the hand-written Dapper queries
-- against the EF Core contexts, and how each ends.
WITH samples AS (
    SELECT
        CollectedAtUtc,
        JSON_VALUE(Labels, '$.source') AS source,
        JSON_VALUE(Labels, '$.result') AS result,
        [Value],
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'wagecore_db_commands_by_source_total'
      AND $__timeFilter(CollectedAtUtc)
)
SELECT
    source AS [Source],
    result AS [Result],
    CAST(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END) AS FLOAT) AS [Commands]
FROM samples
WHERE previous_value IS NOT NULL
GROUP BY source, result
ORDER BY [Commands] DESC""",
                TABLE,
                table_field(overrides=[gauge_column("Commands", GREEN_ORANGE)]),
                TABLE_OPTIONS),
            panel_new_id(
                0, "Slow database commands (range)", "stat",
                {"h": 7, "w": 8, "x": 16, "y": 8},
                stat_delta("wagecore_db_slow_commands_total",
                           comment="-- Commands over the slow threshold (Metrics:SlowDbCommandMilliseconds,\n-- 500ms by default). Each one is a query to open, not a statistic.\n"),
                TABLE, stat_field(unit="short", steps=RED_WHEN_POSITIVE), STAT_OPTIONS),
        ],
    }
    sections.append(routing)

    # ----------------------------------------------------------- debugging vocabulary
    debug = {
        "title": "Business debugging",
        "panels": [
            panel_new_id(
                0, "Operations and outcomes (range)", "table",
                {"h": 9, "w": 12, "x": 0, "y": 0},
                """-- The whole vocabulary of business outcomes in one place: every
-- operation, every result it returned, and how often. This is the table to
-- read when a counter somewhere else looks wrong - it says what the value
-- of a label actually is.
WITH samples AS (
    SELECT
        CollectedAtUtc,
        JSON_VALUE(Labels, '$.operation') AS operation,
        JSON_VALUE(Labels, '$.result') AS result,
        [Value],
        LAG([Value]) OVER (PARTITION BY Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName = 'wagecore_business_operations_total'
      AND $__timeFilter(CollectedAtUtc)
)
SELECT TOP (30)
    operation AS [Operation],
    result AS [Result],
    CAST(SUM(CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END) AS FLOAT) AS [Count]
FROM samples
WHERE previous_value IS NOT NULL
GROUP BY operation, result
ORDER BY [Count] DESC""",
                TABLE,
                table_field(overrides=[gauge_column("Count", GREEN_ORANGE)]),
                TABLE_OPTIONS),
            panel_new_id(
                0, "Slowest operations (range)", "table",
                {"h": 9, "w": 12, "x": 12, "y": 0},
                """-- Average and worst time per business operation. The average says what
-- the user feels, the slowest says what to fix first.
WITH samples AS (
    SELECT
        CollectedAtUtc,
        MetricName,
        JSON_VALUE(Labels, '$.operation') AS operation,
        [Value],
        LAG([Value]) OVER (PARTITION BY MetricName, Labels ORDER BY CollectedAtUtc) AS previous_value
    FROM dbo.MetricSamples
    WHERE MetricName IN ('wagecore_business_operation_duration_seconds_sum',
                         'wagecore_business_operation_duration_seconds_count',
                         'wagecore_business_operation_duration_seconds_max')
      AND $__timeFilter(CollectedAtUtc)
)
SELECT TOP (25)
    operation AS [Operation],
    CAST(SUM(CASE WHEN MetricName = 'wagecore_business_operation_duration_seconds_count'
                  AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END) AS FLOAT) AS [Runs],
    CAST(1000.0 * SUM(CASE WHEN MetricName = 'wagecore_business_operation_duration_seconds_sum'
                           AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END)
         / NULLIF(SUM(CASE WHEN MetricName = 'wagecore_business_operation_duration_seconds_count'
                           AND [Value] >= previous_value THEN [Value] - previous_value ELSE 0 END), 0) AS FLOAT) AS [Average ms],
    CAST(1000.0 * MAX(CASE WHEN MetricName = 'wagecore_business_operation_duration_seconds_max'
                           THEN [Value] ELSE 0 END) AS FLOAT) AS [Slowest ms]
FROM samples
WHERE previous_value IS NOT NULL
GROUP BY operation
ORDER BY [Slowest ms] DESC""",
                TABLE,
                table_field(overrides=[
                    gauge_column("Runs", GREEN_ORANGE),
                    number_column("Average ms", unit="ms", decimals=1),
                    number_column("Slowest ms", unit="ms", decimals=1),
                ]),
                TABLE_OPTIONS),
        ],
    }
    sections.append(debug)

    return sections


def main():
    dashboard = json.loads(DASHBOARD.read_text(encoding="utf-8"))

    # Regenerate, not append: everything this script owns goes first, the rest of
    # the dashboard keeps its ids, its order and its queries.
    panels = [panel for panel in dashboard["panels"] if panel["id"] < GENERATED_ID_BASE]

    notes_row = next(p for p in panels if p["type"] == "row" and p["title"] == "Notes")
    notes_panel = next(p for p in panels if p["type"] == "text")

    # The new rows go directly under the panels a person wrote, whatever position
    # the notes row is sitting at after a previous run; the notes move below them.
    # Deriving the position from the authored panels is what makes a second run
    # produce the same file instead of stacking another copy under the last one.
    authored = [panel for panel in panels
                if panel is not notes_row and panel is not notes_panel]
    y = max(panel["gridPos"]["y"] + panel["gridPos"]["h"] for panel in authored)
    new_entries = []
    for section in build_sections():
        new_entries.append({
            "collapsed": False,
            "gridPos": {"h": 1, "w": 24, "x": 0, "y": y},
            "id": 0,
            "panels": [],
            "title": section["title"],
            "type": "row",
        })
        content_y = y + 1
        for panel in section["panels"]:
            panel["gridPos"]["y"] += content_y
            new_entries.append(panel)
        y = max(panel["gridPos"]["y"] + panel["gridPos"]["h"] for panel in section["panels"])

    # A fixed base and a fixed order keep every id stable between runs, so a link
    # to a panel keeps working after the dashboard is regenerated.
    for offset, entry in enumerate(new_entries):
        entry["id"] = GENERATED_ID_BASE + offset

    notes_row["gridPos"]["y"] = y
    notes_panel["gridPos"]["y"] = y + 1
    panels.extend(new_entries)

    for entry in new_entries:
        if entry["type"] == "row":
            continue
        entry["description"] = DESCRIPTIONS.get(entry["title"], entry.get("description"))
        assert entry["description"], entry["title"]

        # A total over "the range" is read as a business number - daily sign-ups,
        # monthly revenue - so it must not silently become a six-hour total because
        # the picker above happens to be on the technical default. These panels pin
        # their own 30 days and say so.
        if entry["type"] == "stat" and entry["title"].endswith("(range)"):
            entry["timeFrom"] = BUSINESS_RANGE
            entry["description"] += (
                f" Reads the last {BUSINESS_RANGE_DAYS} days whatever range the picker shows.")

    dashboard["panels"] = panels
    dashboard["version"] = dashboard.get("version", 0) + 1

    DASHBOARD.write_text(
        json.dumps(dashboard, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"{DASHBOARD.name}: {len(new_entries)} generated entries, notes moved to y={y}")


if __name__ == "__main__":
    main()
