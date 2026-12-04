#!/usr/bin/env python3
"""Reads a dashboard.grafana.app/v2 dashboard and prints what it actually says.

The repository's own checker, grafana/tools/verify-dashboards.py, understands the legacy
schemaVersion 39 shape: a flat ``panels`` array with ``gridPos`` and ``targets``. The v2
export shape is different in three ways that matter, and a checker that only knows the old
shape reads a v2 file as an empty dashboard and reports no problems at all:

  * panels live in ``spec.elements``, a dictionary keyed ``panel-<n>``, not in a list;
  * each panel's queries live under ``spec.data.spec.queries[].spec.query.spec.rawQuery``;
  * the position lives in ``spec.layout.spec.rows[].spec.layout.spec.items[]``, as
    ``x``/``y``/``width``/``height`` next to an ``ElementReference`` back to the element.

This tool exists so those three differences can be seen rather than assumed. It prints the
layout grid, every query, and the retention window each queried metric would actually have.
"""

from __future__ import annotations

import json
import re
import sys
from pathlib import Path

# The raw-retention windows the monitor's default rules give each metric-name pattern, in
# minutes. Kept next to the tool because a dashboard that asks for two days of a metric kept
# for six hours is the single most common way a Grafana panel ends up half empty.
DEFAULT_RETENTION = [
    ("*_in_flight", 60),
    ("*_uptime_seconds", 60),
    ("*_process_*", 60),
    ("*_business_*", 2 * 1440),
    ("*_otp_*", 2 * 1440),
    ("*_subscription_*", 2 * 1440),
    ("*_http_route_*", 6 * 60),
    ("*_db_*", 6 * 60),
    ("*", 24 * 60),
]


def raw_retention_minutes(metric_name: str) -> int:
    """The first matching rule wins, exactly as RetentionRuleEngine resolves them."""
    for pattern, minutes in DEFAULT_RETENTION:
        like = "^" + re.escape(pattern).replace(r"\*", ".*") + "$"
        if re.match(like, metric_name):
            return minutes
    return DEFAULT_RETENTION[-1][1]


def element_queries(element: dict) -> list[str]:
    group = ((element.get("spec") or {}).get("data") or {}).get("spec") or {}
    found = []
    for query in group.get("queries") or []:
        inner = ((query.get("spec") or {}).get("query") or {}).get("spec") or {}
        sql = inner.get("rawSql")
        if sql:
            found.append(sql)
    return found


def rows_of(dashboard: dict) -> list[dict]:
    layout = ((dashboard.get("spec") or {}).get("layout") or {}).get("spec") or {}
    return layout.get("rows") or []


def main() -> int:
    path = Path(sys.argv[1] if len(sys.argv) > 1 else "dashborad.json")
    dashboard = json.loads(path.read_text(encoding="utf-8"))
    elements = (dashboard.get("spec") or {}).get("elements") or {}

    print(f"file            : {path}")
    print(f"apiVersion      : {dashboard.get('apiVersion')}")
    print(f"name            : {(dashboard.get('metadata') or {}).get('name')}")
    print(f"title           : {(dashboard.get('spec') or {}).get('title')}")
    print(f"elements        : {len(elements)}")
    print(f"layout rows     : {len(rows_of(dashboard))}")
    print(f"time settings   : {json.dumps((dashboard.get('spec') or {}).get('timeSettings'), ensure_ascii=False)}")
    print()

    # ---- layout -------------------------------------------------------------
    # Each row carries its own GridLayout, so y is relative to the row and restarts at zero
    # in every one of them. Comparing boxes across rows would report an overlap between the
    # first panel of one row and the first panel of the next, which is not a defect.
    problems = 0
    for row_index, row in enumerate(rows_of(dashboard)):
        row_spec = row.get("spec") or {}
        items = (((row_spec.get("layout") or {}).get("spec")) or {}).get("items") or []
        title = row_spec.get("title") or f"(row {row_index})"
        print(f"--- row {row_index}: {title!r}  ({len(items)} items)")

        boxes: list[tuple[str, dict]] = []
        for item in items:
            item_spec = item.get("spec") or {}
            reference = ((item_spec.get("element") or {}).get("name")) or "?"
            box = {
                "x": item_spec.get("x") or 0, "y": item_spec.get("y") or 0,
                "w": item_spec.get("width") or 0, "h": item_spec.get("height") or 0,
            }
            boxes.append((reference, box))
            element_spec = ((elements.get(reference) or {}).get("spec")) or {}
            print(f"      {reference:12s} id={str(element_spec.get('id')):>4s} "
                  f"x={box['x']:>2} y={box['y']:>2} w={box['w']:>2} h={box['h']:>2}  "
                  f"{(element_spec.get('title') or '(untitled)')!r}")

        for i, (a, pa) in enumerate(boxes):
            for b, pb in boxes[i + 1:]:
                if (pa["x"] < pb["x"] + pb["w"] and pb["x"] < pa["x"] + pa["w"]
                        and pa["y"] < pb["y"] + pb["h"] and pb["y"] < pa["y"] + pa["h"]):
                    print(f"      OVERLAP {a} and {b}")
                    problems += 1
            if pa["x"] + pa["w"] > 24:
                print(f"      OUT OF RANGE {a} x={pa['x']} w={pa['w']}")
                problems += 1

        # A row whose lines do not all reach column 24 leaves a gutter down its right edge.
        # Reported once per row rather than per line, because a partially filled last line is
        # normal and only worth a look when the row could have been packed tighter.
        lowest = max((b["y"] + b["h"] for _, b in boxes), default=0)
        partial = [
            (y, sum(b["w"] for _, b in boxes if b["y"] <= y < b["y"] + b["h"]))
            for y in range(lowest)
        ]
        short = [(y, w) for y, w in partial if w < 24]
        if short:
            first, last = short[0][0], short[-1][0]
            narrowest = min(w for _, w in short)
            problems += 1
            print(f"      GUTTER: {len(short)} of {lowest} lines fall short of 24 columns "
                  f"(y={first}..{last}, narrowest {narrowest}/24)")
        print()

    print(f"layout problems: {problems}")
    print()

    # ---- queries ------------------------------------------------------------
    referenced_tables: set[str] = set()
    metric_names: set[str] = set()
    json_paths: set[str] = set()
    datasource_names: set[str] = set()

    for reference in sorted(elements, key=lambda k: int(k.split("-")[-1])):
        element = elements[reference]
        spec = element.get("spec") or {}
        title = spec.get("title") or "(untitled)"
        viz = (((spec.get("vizConfig") or {}).get("spec") or {}).get("group")) or "?"
        queries = element_queries(element)
        print(f"=== {reference}  id={spec.get('id')}  [{viz}]  {title!r}")
        for sql in queries:
            for table in re.findall(r"\b(?:dbo|dbo)\.(\w+)", sql, re.IGNORECASE):
                referenced_tables.add(table.lower())
            for name in re.findall(r"'([A-Za-z_][A-Za-z0-9_]*_[A-Za-z0-9_*.]*)'", sql):
                metric_names.add(name)
            for path in re.findall(r"\$\.([A-Za-z_][A-Za-z0-9_]*)", sql):
                json_paths.add(path)
            for ds in re.findall(r'"name":\s*"([A-Za-z0-9_\-]+)"', json.dumps(element)):
                datasource_names.add(ds)
            print("    " + "\n    ".join(line for line in sql.splitlines() if line.strip()))
        print()

    print("tables referenced :", sorted(referenced_tables))
    print("datasource names  :", sorted(datasource_names))
    print("json paths        :", sorted(json_paths))
    print()
    print("metric names and the raw window they actually have:")
    for name in sorted(metric_names):
        minutes = raw_retention_minutes(name)
        hours = minutes / 60
        flag = "  <-- shorter than a 2-day view" if minutes < 48 * 60 else ""
        print(f"    {name:46s} {hours:>7.1f} h{flag}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
