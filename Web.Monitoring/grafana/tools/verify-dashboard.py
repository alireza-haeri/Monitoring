#!/usr/bin/env python3
"""Checks the Grafana dashboard against the code that renders the metrics.

    python3 src/Web.Monitoring/grafana/tools/verify-dashboard.py

Run it after every change to `dashboards/wagecore-api-monitoring.json`, whether
the change came from `build-dashboard-panels.py` (which must be re-run, not
hand-edited) or from Grafana's export button.

The checks, in order:
  1. the file is exactly the generator's own output format, so a hand edit of a
     generated panel is caught rather than silently kept;
  2. ids are unique, panels never overlap, and everything fits the 24-column grid;
  3. every query parses as T-SQL, is scoped to the range, and names only metric
     families the collector actually renders;
  4. a stat panel reads a value column, a time series returns time and metric,
     and every panel carries a title and a description;
  5. the generated sections are the ones the build script owns, and the notes row
     is still the last thing in the dashboard.

The T-SQL parse is skipped with a warning when sqlglot is not installed; every
other check needs nothing but the standard library.
"""

import json
import pathlib
import re
import sys

GRAFANA_DIR = pathlib.Path(__file__).resolve().parents[1]
REPO_ROOT = GRAFANA_DIR.parents[2]  # grafana -> Web.Monitoring -> src -> repository root
DASHBOARD = GRAFANA_DIR / "dashboards" / "wagecore-api-monitoring.json"
COLLECTOR = (REPO_ROOT / "src" / "Shareds" / "Shared.Web" /
             "Extensions" / "Metrics" / "MetricsCollector.cs")
GENERATED_ID_BASE = 100

failures = []


def check(condition, message):
    if condition:
        print(f"  ok   {message}")
    else:
        failures.append(message)
        print(f"  FAIL {message}")


# Which labels each family carries, as rendered by Shared.Web's MetricsCollector.
# A query that reads a label the family does not have returns NULL rows that look
# like missing data, so the check is worth the duplication. When a label is added
# to the collector, add it here too.
LABELS_BY_METRIC = {
    "wagecore_http_requests_total": {"status"},
    "wagecore_http_requests_in_flight": set(),
    "wagecore_rate_limited_requests_total": set(),
    "wagecore_http_request_duration_seconds_sum": set(),
    "wagecore_http_request_duration_seconds_count": set(),
    "wagecore_http_request_duration_seconds_max": set(),
    "wagecore_http_route_requests_total": {"route", "method", "status"},
    "wagecore_http_route_duration_seconds_sum": {"route", "method"},
    "wagecore_http_route_duration_seconds_count": {"route", "method"},
    "wagecore_http_route_duration_seconds_max": {"route", "method"},
    "wagecore_http_status_total": {"status"},
    "wagecore_requests_blocked_total": {"gate"},
    "wagecore_db_commands_total": set(),
    "wagecore_db_command_errors_total": set(),
    "wagecore_db_command_duration_seconds_sum": set(),
    "wagecore_db_command_duration_seconds_count": set(),
    "wagecore_db_command_duration_seconds_max": set(),
    "wagecore_db_commands_by_source_total": {"source", "result"},
    "wagecore_db_slow_commands_total": {"source"},
    "wagecore_errors_total": {"type"},
    "wagecore_business_operations_total": {"operation", "result"},
    "wagecore_business_events_total": {"event"},
    "wagecore_business_amount_rial_total": {"kind"},
    "wagecore_business_operation_duration_seconds_sum": {"operation"},
    "wagecore_business_operation_duration_seconds_count": {"operation"},
    "wagecore_business_operation_duration_seconds_max": {"operation"},
    "wagecore_uptime_seconds": set(),
    "wagecore_process_start_time_seconds": set(),
}


def emitted_metric_names():
    """Every metric name the collector can write, family and sample alike."""
    text = COLLECTOR.read_text(encoding="utf-8")
    names = set(re.findall(r'"(wagecore_[a-z0-9_]+)"', text))
    expanded = set(names)
    for name in names:
        for suffix in ("_sum", "_count", "_max"):
            expanded.add(name + suffix)
    return expanded


# Grafana interpolates ${var:format} before the query reaches the server. The panels
# read their target as ${target:sqlstring}, which arrives as a quoted literal; the
# parse below should see what SQL Server sees, not the template.
INTERPOLATION = re.compile(r"\$\{[A-Za-z0-9_]+:(?:sqlstring|singlequote|doublequote|raw)\}")


def check_query(sql, where, sqlglot):
    """Parse one query, and check the families and labels it reads.

    Returns the metric names it mentions, so the caller can report them once.
    """
    mentioned = set()
    sql = INTERPOLATION.sub("'value'", sql)
    if sqlglot is not None:
        try:
            sqlglot.parse_one(sql, dialect="tsql")
        except Exception as error:  # noqa: BLE001 - report every parse failure
            failures.append(f"{where}: sqlglot: {error}")
            print(f"  FAIL {where}: sqlglot: {error}")

    for name in set(re.findall(r"'(wagecore_[a-z0-9_]+)'", sql)):
        mentioned.add(name)
        if name not in LABELS_BY_METRIC:
            failures.append(f"{where}: {name} is not a metric the collector renders")
            print(f"  FAIL {where}: {name} is not a metric the collector renders")
            continue
    # JSON_VALUE(Labels, '$.x') on a family that has no label x silently returns NULL,
    # which a panel shows as "No data" rather than as a mistake. Labels are checked per
    # SELECT block: a query that unions two families reads a different label in each.
    for fragment in re.split(r"\bUNION ALL\b", sql, flags=re.IGNORECASE):
        families = {fragment_name for fragment_name in re.findall(r"'(wagecore_[a-z0-9_]+)'", fragment)
                    if fragment_name in LABELS_BY_METRIC}
        if not families:
            continue
        allowed = set().union(*(LABELS_BY_METRIC[family] for family in families))
        for label in set(re.findall(r"JSON_VALUE\(Labels, '\$\.([a-z_]+)'\)", fragment)):
            if label not in allowed:
                message = (f"{where}: {sorted(families)} have no '{label}' label "
                           f"({sorted(allowed) or 'none'})")
                failures.append(message)
                print(f"  FAIL {message}")
    return mentioned


def check_readme(sqlglot):
    """The alert queries in README.md are T-SQL too, and run against the same table."""
    readme = GRAFANA_DIR / "README.md"
    if not readme.exists():
        return
    blocks = re.findall(r"```sql\n(.*?)```", readme.read_text(encoding="utf-8"), re.S)
    statements = [block for block in blocks
                  if block.lstrip().upper().startswith(("SELECT", "WITH"))]
    check(bool(statements), f"the README carries runnable T-SQL ({len(statements)} statements)")
    for block in statements:
        check_query(block, f"README.md: {block.strip().splitlines()[0][:48]}...", sqlglot)
    missing = [name for name in {name for block in statements
                                 for name in re.findall(r"'(wagecore_[a-z0-9_]+)'", block)}
               if name not in emitted_metric_names()]
    check(not missing, f"the README only names metrics the collector renders {sorted(missing)}")
    # A fragment (a DATEADD snippet, say) is documentation, not a statement; count it
    # so a whole block silently turning into prose is noticed.
    check(len(statements) >= 10, f"the README still documents its queries ({len(statements)})")

    # The catalogue in "What the dashboard shows" names panels tile by tile. A rename
    # in the dashboard leaves that prose lying, and it is the part people read first.
    text = readme.read_text(encoding="utf-8")
    catalogue = text[text.index("## 4. What the dashboard shows"):text.index("## 4a.")]
    listed = [row.strip() for row in
              re.findall(r"^\|\s*([^|*`]+?)\s*\|\s*[^|]+\|\s*$", catalogue, re.M)
              if row.strip() not in ("Panel", "---")]
    titles = {panel.get("title") for panel in json.loads(
        DASHBOARD.read_text(encoding="utf-8"))["panels"]}
    unknown = sorted({name for name in listed if name not in titles})
    check(not unknown, f"every panel the README catalogues exists ({unknown})")


def main():
    if not DASHBOARD.exists():
        print(f"missing {DASHBOARD}")
        return 1

    print("1. the artifact")
    raw = DASHBOARD.read_text(encoding="utf-8")
    dashboard = json.loads(raw)
    check(json.dumps(dashboard, indent=2, ensure_ascii=False) + "\n" == raw,
          "the file is exactly json.dumps(indent=2, ensure_ascii=False) of its own content")
    check(dashboard["uid"] == "wagecore-api-monitoring", "the uid is unchanged")

    # A threshold step list nested inside another object is unreadable to Grafana and
    # takes the whole panel down; it is easy to do by passing a threshold object where
    # a list of steps is expected.
    misnested = []

    def find_misnested(node, where):
        if isinstance(node, dict):
            for key, value in node.items():
                if key == "steps" and not isinstance(value, list):
                    misnested.append(where)
                find_misnested(value, f"{where}/{key}")
        elif isinstance(node, list):
            for index, value in enumerate(node):
                find_misnested(value, f"{where}[{index}]")

    for panel in dashboard["panels"]:
        find_misnested(panel, f"panel {panel['id']} ({panel.get('title')})")
    check(not misnested, f"every threshold block holds a list of steps ({misnested[:3]})")

    panels = dashboard["panels"]
    panel_datasources = {target["datasource"]["uid"]
                         for panel in panels for target in panel.get("targets", [])}
    check(panel_datasources <= {"wagecore-mssql"},
          f"every query reads the provisioned MSSQL datasource ({sorted(panel_datasources)})")

    print("2. layout")
    ids = [panel["id"] for panel in panels]
    check(len(ids) == len(set(ids)), f"panel ids are unique ({len(ids)} panels)")
    occupied = {}
    overlaps = []
    for panel in panels:
        grid_pos = panel["gridPos"]
        check(grid_pos["x"] >= 0 and grid_pos["x"] + grid_pos["w"] <= 24,
              f"{panel.get('title')}: inside the 24 columns")
        check(grid_pos["w"] > 0 and grid_pos["h"] > 0, f"{panel.get('title')}: has a size")
        for y in range(grid_pos["y"], grid_pos["y"] + grid_pos["h"]):
            for x in range(grid_pos["x"], grid_pos["x"] + grid_pos["w"]):
                if (y, x) in occupied:
                    overlaps.append((panel.get("title"), occupied[(y, x)], y, x))
                occupied[(y, x)] = panel.get("title")
    check(not overlaps, f"no two panels overlap ({len(overlaps)} shared cells)")
    rows = [panel for panel in panels if panel["type"] == "row"]
    check(all(panel["gridPos"]["w"] == 24 for panel in rows),
          "every row spans the full width of the dashboard")

    print("3. the queries")
    try:
        import sqlglot
    except ImportError:
        sqlglot = None
        print("  ..   sqlglot is not installed: the T-SQL parse check is skipped")
    for panel in panels:
        for target in panel.get("targets", []):
            sql = target.get("rawSql")
            check(sql is not None, f"{panel.get('title')}: has a rawSql")
            # Without rawQuery the MSSQL data source ignores rawSql and builds its own
            # query from the builder fields, which comes back as an error, not as data.
            check(target.get("rawQuery") is True,
                  f"{panel.get('title')}: the target is a raw SQL query")
            if sql is None:
                continue
            if panel["id"] >= GENERATED_ID_BASE:
                check("$__timeFilter" in sql,
                      f"{panel.get('title')}: is scoped by $__timeFilter")
            check_query(sql, panel.get("title"), sqlglot)

    print("4. the panels")
    for panel in panels:
        if panel["type"] == "row":
            continue
        check(bool(panel.get("title")), f"panel {panel['id']}: has a title")
        if panel["type"] != "text":
            check(bool(panel.get("description")), f"{panel.get('title')}: has a description")
        if panel["type"] not in ("stat", "timeseries"):
            continue
        target = panel["targets"][0]
        if panel["type"] == "stat":
            check(target["format"] == "table", f"{panel.get('title')}: a stat reads a table")
            check("/value/" in json.dumps(panel["options"]),
                  f"{panel.get('title')}: a stat reduces the value column")
        if panel["type"] == "timeseries":
            check(target["format"] == "time_series",
                  f"{panel.get('title')}: a time series reads time_series")
            # Either an explicit alias or Grafana's own $__timeGroupAlias(...), which
            # expands to $__timeGroup(...) AS time. Both are a bucketed time column.
            check("AS time" in target["rawSql"] or "$__timeGroupAlias(" in target["rawSql"],
                  f"{panel.get('title')}: a time series returns a time column")
            check("AS metric" in target["rawSql"],
                  f"{panel.get('title')}: a time series returns a metric column")

    print("5. the generated sections")
    generated = [panel for panel in panels if panel["id"] >= GENERATED_ID_BASE]
    check(generated, "the generated section is present")
    check(sorted(panel["id"] for panel in generated)
          == list(range(GENERATED_ID_BASE, GENERATED_ID_BASE + len(generated))),
          "the generated ids start at the base and run without gaps")

    notes_row = next((panel for panel in panels
                      if panel["type"] == "row" and panel["title"] == "Notes"), None)
    notes_panel = next((panel for panel in panels if panel["type"] == "text"), None)
    check(notes_row is not None and notes_panel is not None, "the notes panel still exists")
    if notes_row and notes_panel:
        bottom = max(panel["gridPos"]["y"] + panel["gridPos"]["h"]
                     for panel in panels if panel is not notes_panel)
        check(notes_panel["gridPos"]["y"] >= bottom - notes_panel["gridPos"]["h"],
              "the notes text panel sits after every other panel")
        check(notes_row["gridPos"]["y"] < notes_panel["gridPos"]["y"],
              "the notes row comes before its panel")

    print("6. the README's alert queries")
    check_readme(sqlglot)

    print()
    if failures:
        print(f"{len(failures)} check(s) failed")
        return 1
    print("ALL CHECKS PASS")
    return 0


if __name__ == "__main__":
    sys.exit(main())
