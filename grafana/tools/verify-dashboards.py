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
import sys
from pathlib import Path

# The tables the monitor creates. A query against anything else is a query against a table that
# does not exist - or, worse, one belonging to a monitored application, which this monitor is
# never allowed to connect to and neither may its dashboard.
CREATE_TABLE_PATTERN = re.compile(r"CREATE\s+TABLE\s+dbo\.(\w+)\s*\(", re.IGNORECASE)

TABLE_PATTERN = re.compile(r"\b(dbo\.[A-Za-z_][A-Za-z0-9_]*)", re.IGNORECASE)
VARIABLE_PATTERN = re.compile(r"\$([A-Za-z_][A-Za-z0-9_]*)")
IDENTIFIER_PATTERN = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")
ALIAS_PATTERN = re.compile(r"\bAS\s+([A-Za-z_][A-Za-z0-9_]*)", re.IGNORECASE)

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
}

# Declared inside a CREATE TABLE block but not a column.
NOT_A_COLUMN = {"CONSTRAINT", "PRIMARY", "UNIQUE", "FOREIGN", "CHECK", "INDEX"}

problems: list[str] = []
checked = 0


def fail(dashboard: str, message: str) -> None:
    problems.append(f"{dashboard}: {message}")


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
    """Removes the parts of a query that would otherwise be mistaken for column references."""
    sql = re.sub(r"'(?:[^']|'')*'", " '' ", sql)   # string literals
    sql = re.sub(r"\[[^\]]*\]", " ", sql)          # bracketed identifiers
    sql = re.sub(r"\$\w+", " ", sql)               # $variables and $__macros
    return sql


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


def check_panel(dashboard: str, panel: dict, declared: set[str],
                tables: dict[str, list[str]]) -> None:
    title = panel.get("title") or "(untitled)"

    for field in ("id", "type", "title", "gridPos"):
        if field not in panel:
            fail(dashboard, f"panel {title!r} has no {field}")

    grid = panel.get("gridPos") or {}
    if not grid.get("w") or not grid.get("h"):
        fail(dashboard, f"panel {title!r} has no width and height, so Grafana has to guess "
                        f"where to put it")

    targets = panel.get("targets") or []
    if not targets:
        fail(dashboard, f"panel {title!r} has no query, so it can never draw anything")

    for target in targets:
        sql = target.get("rawSql") or ""
        if not sql.strip():
            fail(dashboard, f"panel {title!r} has a target with no rawSql")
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

    for field in ("uid", "title", "panels"):
        if not document.get(field):
            fail(path.name, f"has no {field}")

    panels = document.get("panels") or []
    if not panels:
        fail(path.name, "has no panels")

    variables_list = (document.get("templating", {}).get("list") or [])
    variables = {
        variable.get("name") for variable in variables_list if variable.get("name")
    }

    seen: dict[object, str] = {}
    for panel in panels:
        identifier = panel.get("id")
        title = panel.get("title") or "(untitled)"

        if identifier in seen:
            fail(path.name, f"panel id {identifier} is used by both {seen[identifier]!r} "
                            f"and {title!r}")
        seen[identifier] = title

        check_panel(path.name, panel, variables, tables)

    # A dashboard nobody can point at a database is a dashboard that only works on the machine it
    # was drawn on. With one database per monitored project that is how a chart ends up quietly
    # showing the wrong one.
    if not any(variable.get("type") == "datasource" for variable in variables_list):
        fail(path.name, "has no datasource variable, so it is pinned to whatever the default is")

    # The raw tables are deleted on a schedule; that is the point of the rollups. A dashboard that
    # reads only raw rows looks correct for a week and then silently starts losing data.
    queried = " ".join(
        (target.get("rawSql") or "")
        for panel in panels
        for target in (panel.get("targets") or [])
    ).lower()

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

    if problems:
        for problem in problems:
            print(f"::error title=dashboard::{problem}")
        print(f"\n{len(problems)} problem(s) in {checked} dashboard(s)")
        return 1

    print(f"{checked} dashboard(s) verified: every panel has a query, every table and column "
          f"exists in the schema, every variable is declared")
    return 0


if __name__ == "__main__":
    sys.exit(main())