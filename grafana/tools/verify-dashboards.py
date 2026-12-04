#!/usr/bin/env python3
"""Checks the Grafana assets before they reach a server.

A dashboard is a large JSON document that fails silently: a misspelled table or column, or a
variable that was never declared, produces an empty panel - and an empty panel looks exactly like
a system with nothing to report. That is the worst possible failure for the one tool whose job is
to say something is wrong, so every mistake this script can catch is caught here rather than at
three in the morning while someone is watching a blank chart.

The schema it checks against is read out of Web.Monitoring/Storage/MonitoringSchema.cs rather than
written down here, so a column renamed in the storage layer breaks this check instead of blanking
a panel in production.

Run from the repository root:  python3 grafana/tools/verify-dashboards.py
"""

from __future__ import annotations

import json
import re
import subprocess
import sys
from pathlib import Path

# The tables the monitor creates. A query against anything else is a query against a table that
# does not exist - or, worse, one belonging to a monitored application, which this monitor is
# never allowed to connect to and neither may its dashboard.
CREATE_TABLE_PATTERN = re.compile(r"CREATE\s+TABLE\s+dbo\.(\w+)\s*\(", re.IGNORECASE)

TABLE_PATTERN = re.compile(r"\b(dbo\.[A-Za-z_][A-Za-z0-9_]*)", re.IGNORECASE)
# Also matches the ${name:format} form, which the plain $name form walks straight past: a query
# written as ${target:sqlstring} still depends on a variable being declared, and a checker that
# only recognises $target would call that dependency invisible.
VARIABLE_PATTERN = re.compile(r"\$\{?([A-Za-z_][A-Za-z0-9_]*)")
IDENTIFIER_PATTERN = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")
ALIAS_PATTERN = re.compile(r"\bAS\s+([A-Za-z_][A-Za-z0-9_]*)", re.IGNORECASE)

# A common table expression is named *before* its AS, so ALIAS_PATTERN walks straight past it:
# WITH growth AS (...) puts the word growth where no "AS growth" appears. A dashboard that
# differences counters with a CTE would otherwise have every one of its CTE names reported as a
# misspelled column.
CTE_PATTERN = re.compile(
    r"(?:\bWITH\s+|\)\s*,\s*)([A-Za-z_][A-Za-z0-9_]*)\s+AS\s*\(", re.IGNORECASE)

# A derived table can name its own columns: FROM (VALUES ...) AS stages (stage, sort_order).
# Those names exist nowhere else in the query, so without reading them here a funnel built out of
# a VALUES list reports every one of its columns as a misspelling.
DERIVED_COLUMN_PATTERN = re.compile(
    r"\bAS\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(\s*([^()]*?)\s*\)", re.IGNORECASE)

# Grafana's own macros. Everything else a query writes as $name has to be declared.
BUILTIN = {
    "__from", "__to", "__interval", "__interval_ms", "__timeFilter", "__timeGroup",
    "__timeGroupAlias", "__rate", "__condition", "__range", "__name", "__all",
}

# Words that look like identifiers in a query but are not columns: the vocabulary of T-SQL and of
# the date arithmetic the bucket expressions are written in.
SQL_WORDS = {
    "select", "from", "where", "group", "by", "order", "having", "join", "inner", "left", "right",
    "outer", "full", "on", "as", "and", "or", "not", "null", "is", "in", "like", "between", "asc",
    "desc", "case", "when", "then", "else", "end", "union", "all", "distinct", "top", "with",
    "count", "sum", "avg", "min", "max", "cast", "convert", "try_cast", "isnull", "coalesce",
    "nullif", "dateadd", "datediff", "datename", "datepart", "getutcdate", "getdate",
    "sysdatetimeoffset", "sysutcdatetime", "minute", "hour", "day", "month", "year", "week",
    "quarter", "second", "millisecond", "decimal", "bigint", "int", "float", "nvarchar", "varchar",
    "nchar", "char", "datetime", "datetime2", "bit", "numeric", "real", "smallint", "tinyint",
    "money", "uniqueidentifier", "image", "text", "ntext", "rowversion", "timestamp", "dbo",
    # Set operators and window clauses. A dashboard that reads raw counters differences them
    # with LAG, and LAG is written as a function call followed by OVER (PARTITION BY ...), so
    # the two words between the parenthesis and the BY are not columns.
    "cross", "apply", "over", "partition", "collate",
}

# The raw-retention window the monitor's default rules give each metric-name pattern, in
# minutes, in the order RetentionOptions.BuildDefaultRules lists them: the first match wins.
# Kept here rather than read from the C# because the rule is a policy the dashboard has to
# respect, and a dashboard that asks for more history than the policy keeps is wrong whatever
# the numbers happen to be today.
DEFAULT_RETENTION = (
    ("*_in_flight", 60),
    ("*_uptime_seconds", 60),
    ("*_process_*", 60),
    ("*_business_*", 2 * 1440),
    ("*_otp_*", 2 * 1440),
    ("*_subscription_*", 2 * 1440),
    ("*_http_route_*", 6 * 60),
    ("*_db_*", 6 * 60),
    ("*", 24 * 60),
)

# Two shapes, because a query writes them both ways. The list form is deliberately bounded: a
# greedy capture over quoted strings runs past the closing parenthesis and picks up every literal
# later in the query - '4%', 'error share', a space - and reports those as metric names.
METRIC_NAME_PATTERN = re.compile(
    r"MetricName\s*(?:=\s*'([^']+)'|IN\s*\(\s*((?:'[^']+'\s*,?\s*)*)\))", re.IGNORECASE)
RANGE_PATTERN = re.compile(r"now-(\d+)([smhdwMy])", re.IGNORECASE)
RANGE_UNITS = {"s": 1 / 60, "m": 1, "h": 60, "d": 1440, "w": 10080, "M": 43200, "y": 525600}

# Declared inside a CREATE TABLE block but not a column.
NOT_A_COLUMN = {"CONSTRAINT", "PRIMARY", "UNIQUE", "FOREIGN", "CHECK", "INDEX"}

problems: list[str] = []
warnings: list[str] = []
checked = 0


def fail(dashboard: str, message: str) -> None:
    problems.append(f"{dashboard}: {message}")


def warn(dashboard: str, message: str) -> None:
    """A defect worth naming that does not stop the dashboard from drawing.

    Kept separate from fail() so that the guard can say something about a dashboard without
    turning a green build red over a portability wart.
    """
    warnings.append(f"{dashboard}: {message}")


def raw_retention_minutes(metric_name: str) -> int:
    """The window the raw layer keeps one metric for, under the default rules."""
    for pattern, minutes in DEFAULT_RETENTION:
        like = "^" + re.escape(pattern).replace(r"\*", ".*") + "$"
        if re.match(like, metric_name):
            return minutes
    return DEFAULT_RETENTION[-1][1]


def range_minutes(value: object) -> int | None:
    """Converts a Grafana relative range such as now-24h into minutes."""
    if not isinstance(value, str):
        return None
    match = RANGE_PATTERN.search(value)
    if not match:
        return None
    unit = RANGE_UNITS.get(match.group(2))
    return None if unit is None else int(int(match.group(1)) * unit)


def metric_names_in(sql: str) -> list[str]:
    """The metric names a query selects, from its MetricName predicates only.

    Reading every quoted string would also pick up label values - 'registration_submitted',
    'Healthy' - and a label value is not a series with a retention rule of its own.
    """
    found: list[str] = []
    for match in METRIC_NAME_PATTERN.finditer(sql):
        single, listing = match.group(1), match.group(2)
        if single:
            found.append(single)
        elif listing:
            found.extend(re.findall(r"'([^']+)'", listing))
    return found


def read_schema(root: Path) -> dict[str, list[str]]:
    """The tables and columns the monitor creates, read from the DDL it actually ships."""
    source = (root / "Web.Monitoring" / "Storage" / "MonitoringSchema.cs").read_text(encoding="utf-8")
    tables: dict[str, list[str]] = {}

    for match in CREATE_TABLE_PATTERN.finditer(source):
        name = match.group(1)

        # Walk to the closing paren of the column list, counting nested ones so that
        # NVARCHAR(1000) and DECIMAL(5,2) do not end the block early.
        index = match.end()
        depth = 1
        while depth and index < len(source):
            depth += (source[index] == "(") - (source[index] == ")")
            index += 1

        body = source[match.end():index - 1]

        columns: list[str] = []
        depth = 0
        part = ""
        for character in body:
            depth += (character == "(") - (character == ")")
            if character == "," and depth == 0:
                columns.append(part)
                part = ""
            else:
                part += character
        columns.append(part)

        names = []
        for column in columns:
            token = column.strip().split()[0].strip("[]") if column.strip() else ""
            if token and token.upper() not in NOT_A_COLUMN:
                names.append(token)

        tables["dbo." + name] = names

    return tables


def strip_noise(sql: str) -> str:
    """Removes the parts of a query that would otherwise be mistaken for column references.

    Comments come first and matter most: a dashboard that explains itself in SQL - and this one
    should, because the reason a panel reads what it reads is not recoverable from the chart -
    would otherwise hand every English word in those comments to the identifier scan and bury the
    real mistakes under hundreds of false ones. A guard that cries wolf this loudly gets disabled,
    and a disabled guard catches nothing.

    Scanned rather than substituted with regular expressions, because a ``--`` inside a string
    literal is not a comment and a quote inside a comment is not the start of a string.
    """
    out: list[str] = []
    index = 0
    length = len(sql)
    variable = re.compile(r"\$\{?[A-Za-z_][A-Za-z0-9_]*(?::[A-Za-z]+)?\}?")

    while index < length:
        char = sql[index]

        if char == "-" and sql.startswith("--", index):
            end = sql.find("\n", index)
            index = length if end < 0 else end
            continue

        if char == "/" and sql.startswith("/*", index):
            # T-SQL block comments nest.
            depth = 1
            index += 2
            while index < length and depth:
                if sql.startswith("/*", index):
                    depth += 1
                    index += 2
                elif sql.startswith("*/", index):
                    depth -= 1
                    index += 2
                else:
                    index += 1
            out.append(" ")
            continue

        if char == "'":
            index += 1
            while index < length:
                if sql[index] == "'":
                    if sql.startswith("''", index):
                        index += 2
                        continue
                    index += 1
                    break
                index += 1
            out.append(" '' ")
            continue

        # N'...' is a Unicode string literal; the N is a prefix, not an identifier.
        if char in "Nn" and index + 1 < length and sql[index + 1] == "'":
            index += 1
            continue

        if char == "[":
            end = sql.find("]", index)
            index = length if end < 0 else end + 1
            out.append(" ")
            continue

        if char == "$":
            match = variable.match(sql, index)
            if match:
                index = match.end()
                out.append(" ")
                continue

        out.append(char)
        index += 1

    return "".join(out)


def column_problems(panel: dict, sql: str, tables: dict[str, list[str]]) -> list[str]:
    """Flags an identifier that is not a column of the table it is used against.

    A misspelled column is the quietest mistake a dashboard can make: SQL Server would raise, but
    Grafana renders the panel empty and tells nobody why.
    """
    found: list[str] = []
    query = strip_noise(sql)
    title = panel.get("title") or "(untitled)"

    by_lower = {name.lower(): columns for name, columns in tables.items()}
    every_column = {column.lower() for columns in tables.values() for column in columns}

    used = [name for name in TABLE_PATTERN.findall(query) if name.lower() in by_lower]

    allowed: set[str] = set()
    for name in used:
        allowed |= {column.lower() for column in by_lower[name.lower()]}

    aliases = {match.group(1).lower() for match in ALIAS_PATTERN.finditer(query)}
    aliases |= {match.group(1).lower() for match in CTE_PATTERN.finditer(query)}

    for match in DERIVED_COLUMN_PATTERN.finditer(query):
        for name in match.group(2).split(","):
            token = name.strip().strip("[]")
            if token:
                aliases.add(token.lower())

    for match in IDENTIFIER_PATTERN.finditer(query):
        word = match.group(0)
        lowered = word.lower()

        after = query[match.end():match.end() + 40].lstrip()
        before = query[:match.start()].rstrip()

        # A function or type call, the schema qualifier itself, or the tail of a qualified name.
        if after.startswith("(") or after.startswith("."):
            continue
        if before.endswith(".") or before.lower().endswith("dbo"):
            continue
        # COLLATE takes a collation name, which is a server object rather than a column.
        if before.lower().endswith("collate"):
            continue

        if lowered in SQL_WORDS or lowered in aliases or lowered in allowed:
            continue

        if lowered in every_column:
            owners = [
                name for name, columns in tables.items()
                if lowered in {column.lower() for column in columns}
            ]
            found.append(f"panel {title!r}: '{word}' is a column of {owners}, "
                         f"not of {used or 'any table'}")
        else:
            found.append(f"panel {title!r}: '{word}' is not a column anywhere in the schema")

    # Prefixed by the caller, which is the only place that knows the file name.
    return found


def normalize(document: dict) -> dict:
    """Reads either export shape into one structure the checks below do not have to know about.

    Grafana has two dashboard formats in circulation and a checker that knows only the older one
    reads the newer as an empty dashboard: it finds no panels, reports nothing, and the build goes
    green over a file that was never looked at. That is the failure this script exists to prevent,
    so the first thing it does is work out which format it is holding.

    schemaVersion 39  panels is a list;   each panel has gridPos and targets[].rawSql;
                      variables live in templating.list;             the range is in time.from
    grafana.app/v2    panels is spec.elements, a dictionary;          queries live under
                      spec.data.spec.queries[].spec.query.spec.rawQuery; positions live in
                      spec.layout.spec.rows[].spec.layout.spec.items[]; variables in spec.variables;
                      the range is in spec.timeSettings.from
    """
    if str(document.get("apiVersion") or "").startswith("dashboard.grafana.app/"):
        return normalize_v2(document)
    return normalize_v39(document)


def normalize_v39(document: dict) -> dict:
    panels = []
    for panel in document.get("panels") or []:
        grid = panel.get("gridPos") or {}
        panels.append({
            "id": panel.get("id"),
            "title": panel.get("title"),
            "sql": [target.get("rawSql") or "" for target in panel.get("targets") or []],
            "boxes": [(grid.get("x") or 0, grid.get("y") or 0,
                       grid.get("w") or 0, grid.get("h") or 0)],
            "group": panel.get("type"),
        })

    variables = {
        variable.get("name") for variable in (document.get("templating", {}).get("list") or [])
        if variable.get("name")
    }
    return {
        "version": "v39",
        "title": document.get("title"),
        "panels": panels,
        "variables": variables,
        "datasource_variables": {
            variable.get("name") for variable in (document.get("templating", {}).get("list") or [])
            if variable.get("type") == "datasource" and variable.get("name")
        },
        # One synthetic row holding every panel, because the old format puts them all in a flat
        # list with a single global y axis. The layout checks below then work the same way on
        # both formats instead of needing a second implementation.
        "rows": [{
            "title": "(whole dashboard)",
            "items": [str(panel.get("id")) for panel in panels],
            "boxes": [(str(panel.get("id")), box) for panel in panels for box in panel["boxes"]],
        }],
        "range_from": (document.get("time") or {}).get("from"),
    }


def normalize_v2(document: dict) -> dict:
    spec = document.get("spec") or {}
    elements = spec.get("elements") or {}

    panels = []
    for reference, element in elements.items():
        element_spec = element.get("spec") or {}
        group = (element.get("spec") or {}).get("data") or {}
        queries = ((group.get("spec") or {}).get("queries")) or []
        sql = []
        for query in queries:
            inner = ((query.get("spec") or {}).get("query") or {}).get("spec") or {}
            if inner.get("rawSql"):
                sql.append(inner["rawSql"])
        panels.append({
            "id": element_spec.get("id"),
            "title": element_spec.get("title"),
            "sql": sql,
            "boxes": [],
            "reference": reference,
            "group": (element_spec.get("vizConfig") or {}).get("group"),
        })

    # Positions live on the rows, not on the panels, and every row carries its own grid: y is
    # relative to the row and restarts at zero in each one. Comparing boxes across rows would
    # report an overlap between the first panel of one row and the first of the next.
    rows = []
    positioned: dict[str, list[tuple[int, int, int, int]]] = {}
    for row in (((spec.get("layout") or {}).get("spec")) or {}).get("rows") or []:
        row_spec = row.get("spec") or {}
        items = (((row_spec.get("layout") or {}).get("spec")) or {}).get("items") or []
        names = []
        row_boxes = []
        for item in items:
            item_spec = item.get("spec") or {}
            name = ((item_spec.get("element") or {}).get("name")) or ""
            names.append(name)
            box = (item_spec.get("x") or 0, item_spec.get("y") or 0,
                   item_spec.get("width") or 0, item_spec.get("height") or 0)
            row_boxes.append((name, box))
            positioned.setdefault(name, []).append(box)
        rows.append({"title": row_spec.get("title"), "items": names, "boxes": row_boxes})

    for panel in panels:
        panel["boxes"] = positioned.get(panel.get("reference") or "", [])

    variables = set()
    datasource_variables = set()
    for variable in spec.get("variables") or []:
        variable_spec = variable.get("spec") or {}
        name = variable_spec.get("name")
        if not name:
            continue
        variables.add(name)
        if variable.get("kind") in {"DatasourceVariable", "QueryVariable"} and \
                variable_spec.get("type") == "datasource":
            datasource_variables.add(name)

    return {
        "version": "v2",
        "title": spec.get("title"),
        "panels": panels,
        "variables": variables,
        "datasource_variables": datasource_variables,
        "rows": rows,
        "range_from": (spec.get("timeSettings") or {}).get("from"),
    }


def collect_datasources(document: dict) -> set[str]:
    """Every datasource name a query in this document points at, literals and variables alike."""
    found: set[str] = set()

    def walk(node: object) -> None:
        if isinstance(node, dict):
            for key, value in node.items():
                if key == "datasource" and isinstance(value, dict):
                    # v2 names it "name"; v39 names it "uid". The built-in Grafana annotation
                    # source is "-- Grafana --" and points at nothing, so it is not a choice.
                    for field in ("name", "uid"):
                        name = value.get(field)
                        if isinstance(name, str) and not name.startswith("--"):
                            found.add(name)
                else:
                    walk(value)
        elif isinstance(node, list):
            for item in node:
                walk(item)

    walk(document)
    return found


def layout_problems(name: str, normalized: dict) -> None:
    """Overlaps and panels outside the 24-column grid are broken; a gutter is merely wasteful."""
    for row in normalized["rows"]:
        title = row["title"] or "(untitled row)"
        boxes = row["boxes"]

        for i, (a, pa) in enumerate(boxes):
            for b, pb in boxes[i + 1:]:
                if (pa[0] < pb[0] + pb[2] and pb[0] < pa[0] + pa[2]
                        and pa[1] < pb[1] + pb[3] and pb[1] < pa[1] + pa[3]):
                    fail(name, f"row {title!r}: {a} and {b} overlap, so one of them is hidden")
            if pa[0] + pa[2] > 24:
                fail(name, f"row {title!r}: {a} starts at column {pa[0]} and is {pa[2]} wide, "
                           f"which runs past the 24-column grid")
            if not pa[2] or not pa[3]:
                fail(name, f"row {title!r}: {a} has no width or height, so Grafana has to guess")

        # A row whose lines do not all reach column 24 leaves a gutter down its right edge.
        # Measured between the first and last line the row actually uses: a dashboard whose
        # panels start below the top of the grid is not empty above them, it just starts lower.
        first = min((box[1] for _, box in boxes), default=0)
        lowest = max((box[1] + box[3] for _, box in boxes), default=0)
        short = [
            y for y in range(first, lowest)
            if sum(box[2] for _, box in boxes if box[1] <= y < box[1] + box[3]) < 24
        ]
        if short:
            warn(name, f"row {title!r}: {len(short)} of its {lowest} lines fall short of 24 "
                       f"columns, so the right edge of the row is empty")


def retention_problems(name: str, normalized: dict, panels: list[dict]) -> None:
    """A panel asking for more history than the raw layer keeps is wrong, not merely sparse.

    The monitor deletes raw rows on a schedule and keeps the summarised layers instead. A panel
    reading the raw table over a range wider than that table's window draws whatever happened to
    survive, and the survivor set shrinks every hour - so the chart looks like a quiet system
    while quietly losing the part nobody can get back.
    """
    window = range_minutes(normalized["range_from"])
    if window is None:
        return

    for panel in panels:
        for sql in panel["sql"]:
            for metric in metric_names_in(sql):
                kept = raw_retention_minutes(metric)
                if kept >= window:
                    continue
                title = panel.get("title") or panel.get("reference") or "(untitled)"
                reads_rollups = any("rollups" in statement.lower() for statement in panel["sql"])
                if reads_rollups:
                    continue
                fail(name, f"panel {title!r} reads {metric} from the raw table over "
                           f"{window // 60}h, but the retention rules keep it raw for only "
                           f"{kept // 60}h - most of the range will be empty. Read it from "
                           f"dbo.MetricRollups or dbo.HealthRollups instead.")


def check_panel(dashboard: str, panel: dict, declared: set[str],
                tables: dict[str, list[str]]) -> None:
    title = panel.get("title") or panel.get("reference") or "(untitled)"

    if panel.get("id") is None:
        fail(dashboard, f"panel {title!r} has no id")

    # A text panel is prose, not a query, and demanding SQL from it would only teach whoever
    # reads this message to ignore it.
    if not panel["sql"] and panel.get("group") != "text":
        fail(dashboard, f"panel {title!r} has no query, so it can never draw anything")

    for sql in panel["sql"]:
        if not sql.strip():
            fail(dashboard, f"panel {title!r} has a query with no SQL in it")
            continue

        for table in TABLE_PATTERN.findall(sql):
            # The pattern matches case-insensitively because SQL is written that way, but the
            # table list is not: dbo.metricrollups and dbo.MetricRollups are the same table.
            if table.lower() not in {known.lower() for known in tables}:
                fail(dashboard, f"panel {title!r} reads {table}, which the monitor never creates")

        for name in VARIABLE_PATTERN.findall(sql):
            if name in BUILTIN or name in declared:
                continue
            fail(dashboard, f"panel {title!r} uses ${name}, which is not a declared variable")

        for problem in column_problems(panel, sql, tables):
            fail(dashboard, problem)


def check_dashboard(path: Path, tables: dict[str, list[str]]) -> None:
    global checked

    try:
        document = json.loads(path.read_text(encoding="utf-8"))
    except json.JSONDecodeError as error:
        fail(path.name, f"not valid JSON: {error}")
        return

    checked += 1
    normalized = normalize(document)

    if not normalized["title"]:
        fail(path.name, "has no title")

    panels = normalized["panels"]
    if not panels:
        fail(path.name, "has no panels")

    seen: dict[object, str] = {}
    for panel in panels:
        identifier = panel.get("id")
        title = panel.get("title") or panel.get("reference") or "(untitled)"

        if identifier in seen:
            fail(path.name, f"panel id {identifier} is used by both {seen[identifier]!r} "
                            f"and {title!r}")
        seen[identifier] = title

        check_panel(path.name, panel, normalized["variables"], tables)

    layout_problems(path.name, normalized)
    retention_problems(path.name, normalized, panels)

    # A dashboard nobody can point at a database is a dashboard that only works on the machine it
    # was drawn on. With one database per monitored project that is how a chart ends up quietly
    # showing the wrong one. Queries that disagree about which database to read are the harmful
    # version of that; naming one literally everywhere is only a portability cost, so it is a
    # warning rather than a failure.
    sources = collect_datasources(document)
    literal = sorted(name for name in sources if not name.startswith("$"))
    variable = sorted(name for name in sources if name.startswith("$"))

    if len(literal) > 1:
        fail(path.name, f"its queries point at {len(literal)} different datasources: {literal}")
    if literal and variable:
        warn(path.name, "some queries name a datasource literally and others through a variable")
    if literal and not normalized["datasource_variables"]:
        warn(path.name, f"every query names the datasource {literal} literally rather than "
                        f"through a variable, so moving this dashboard to another server means "
                        f"editing all of them")

    # The raw tables are deleted on a schedule; that is the point of the rollups. A dashboard that
    # reads only raw rows looks correct for a week and then silently starts losing data.
    queried = " ".join(sql for panel in panels for sql in panel["sql"]).lower()

    if "dbo.metricrollups" not in queried and "dbo.healthrollups" not in queried:
        fail(path.name, "reads no summarised layer, so it goes blank as the raw rows are deleted")


def check_secrets(root: Path) -> None:
    """The provisioning files are committed and this repository is public."""
    for path in sorted((root / "grafana" / "provisioning").rglob("*.yml")):
        text = path.read_text(encoding="utf-8")
        for match in re.finditer(r"(?i)password\s*:\s*['\"]?([^\s'\"]+)", text):
            value = match.group(1)
            if not value.startswith("$") and value.lower() not in {"change-me", "change-me-too"}:
                fail(str(path.relative_to(root)), f"appears to carry a literal password: '{value}'")

    # .env exists on every deployment and holds the password, so its presence is not a problem.
    # What matters is that git would never take it.
    gitignore = root / "grafana" / ".gitignore"
    if not gitignore.exists() or ".env" not in gitignore.read_text(encoding="utf-8"):
        fail("grafana/.gitignore", "does not ignore .env, so a password could be committed")

    # The ignore rule is only half the answer: a file that is already tracked stays tracked no
    # matter what .gitignore says afterwards. This repository is public and has carried a real
    # .env with a SQL Server password and a Grafana admin password in it, so the guard checks the
    # index rather than the ignore file.
    tracked = subprocess.run(
        ["git", "ls-files"], cwd=root, capture_output=True, text=True, check=False)
    if tracked.returncode != 0:
        return

    for name in tracked.stdout.splitlines():
        if not name.endswith("/.env") and name != ".env":
            continue
        path = root / name
        if not path.exists():
            continue
        example = path.with_name(".env.example")
        if example.exists() and path.read_text(encoding="utf-8") == example.read_text(encoding="utf-8"):
            continue
        fail(name, "is a tracked .env that differs from its .env.example, so it carries real "
                   "credentials into a public repository")


def main() -> int:
    root = Path(__file__).resolve().parents[2]
    dashboard_dir = root / "grafana" / "dashboards"

    if not dashboard_dir.is_dir():
        print(f"no dashboards in {dashboard_dir}")
        return 1

    schema = read_schema(root)
    if not schema:
        problems.append("Web.Monitoring/Storage/MonitoringSchema.cs declares no tables, so the "
                        "dashboards cannot be checked against anything")

    for path in sorted(dashboard_dir.glob("*.json")):
        check_dashboard(path, schema)

    check_secrets(root)

    for warning in warnings:
        print(f"::warning title=dashboard::{warning}")

    if problems:
        for problem in problems:
            print(f"::error title=dashboard::{problem}")
        print(f"\n{len(problems)} problem(s) and {len(warnings)} warning(s) "
              f"in {checked} dashboard(s)")
        return 1

    print(f"{checked} dashboard(s) verified: every panel has a query, every table and column "
          f"exists in the schema, every variable is declared")
    return 0


if __name__ == "__main__":
    sys.exit(main())