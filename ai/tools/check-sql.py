#!/usr/bin/env python3
"""Check every SQL statement the monitor sends to a database.

This exists because of two shipped defects that no test caught, and that a reader's
eye did not catch either:

  1. `Trigger` was written without brackets in a CREATE TABLE. It is reserved in
     T-SQL. The batch is all-or-nothing, so one word took all five CREATE TABLE
     statements down with it, and every maintenance job then reported a table that
     did not exist.

  2. The explanation for fix 1 was written with `//` - a C# comment - inside the SQL
     string. To SQL Server `//` is a division operator, so the fix for defect 1
     introduced defect 2 and the host failed to start.

Both are invisible to a test that compares SQL against SQL, and to a dashboard
verifier that reads its column list from the same text it is checking. What catches
them is treating the SQL as something with its own grammar:

  - comments in T-SQL are `--` and `` ``; `//` is arithmetic
  - a reserved word used as a bare identifier is a syntax error, not a style note
  - every CREATE TABLE ships behind an OBJECT_ID guard, because the schema is
    created lazily by whichever job notices it is missing
  - the schema scripts never destroy anything: they only add

If `sqlglot` is importable it also parses each statement for real, which catches
what the rules above cannot. It is optional on purpose - the checks that caught the
two real defects have no dependencies, and a checker that cannot run is not a check.

Usage: python3 ai/tools/check-sql.py [path ...]      (default: Web.Monitoring)
Exit status: 0 clean, 1 findings.
"""

from __future__ import annotations

import glob
import io
import os
import re
import sys

# ---------------------------------------------------------------------------
# Finding collection
# ---------------------------------------------------------------------------


class Report:
    def __init__(self) -> None:
        self.findings: list[tuple[str, int, str, str]] = []

    def add(self, where: str, line: int, rule: str, message: str) -> None:
        self.findings.append((where, line, rule, message))

    @property
    def ok(self) -> bool:
        return not self.findings


# ---------------------------------------------------------------------------
# T-SQL reserved words
# ---------------------------------------------------------------------------

# Words SQL Server will not accept as a bare identifier. Deliberately the
# unambiguous end of the list: a word that is only reserved in a context we are
# not modelling is left out, because a checker that cries wolf gets ignored and
# then catches nothing.
RESERVED = {
    "ADD", "ALL", "ALTER", "AND", "ANY", "AS", "ASC", "AUTHORIZATION", "BACKUP", "BEGIN",
    "BETWEEN", "BREAK", "BROWSE", "BULK", "BY", "CASCADE", "CASE", "CHECK", "CHECKPOINT",
    "CLOSE", "CLUSTERED", "COALESCE", "COLLATE", "COLUMN", "COMMIT", "COMPUTE", "CONSTRAINT",
    "CONTAINS", "CONTAINSTABLE", "CONTINUE", "CONVERT", "CREATE", "CROSS", "CURRENT",
    "CURRENT_DATE", "CURRENT_TIME", "CURRENT_TIMESTAMP", "CURRENT_USER", "CURSOR", "DATABASE",
    "DBCC", "DEALLOCATE", "DECLARE", "DEFAULT", "DELETE", "DENY", "DESC", "DISK", "DISTINCT",
    "DISTRIBUTED", "DROP", "DUMP", "ELSE", "END", "ERRLVL", "ESCAPE", "EXCEPT", "EXEC",
    "EXECUTE", "EXISTS", "EXIT", "EXTERNAL", "FETCH", "FILE", "FILLFACTOR", "FOR", "FOREIGN",
    "FREETEXT", "FREETEXTTABLE", "FROM", "FULL", "FUNCTION", "GO", "GOTO", "GRANT", "GROUP",
    "HAVING", "HOLDLOCK", "IDENTITY", "IDENTITY_INSERT", "IDENTITYCOL", "IF", "IN", "INDEX",
    "INNER", "INSERT", "INTERSECT", "INTO", "IS", "JOIN", "KEY", "KILL", "LEFT", "LIKE",
    "LINENO", "LOAD", "MERGE", "NOCHECK", "NONCLUSTERED", "NOT", "NULL", "NULLIF", "OF",
    "OFF", "OFFSETS", "ON", "OPEN", "OPENDATASOURCE", "OPENQUERY", "OPENROWSET", "OPENXML",
    "OPTION", "OR", "ORDER", "OUTER", "OVER", "PERCENT", "PIVOT", "PLAN", "PRECISION",
    "PRIMARY", "PRINT", "PROC", "PUBLIC", "RAISERROR", "READ", "READTEXT", "RECONFIGURE",
    "REFERENCES", "REPLICATION", "RESTORE", "RESTRICT", "RETURN", "REVERT", "REVOKE", "RIGHT",
    "ROLLBACK", "ROWCOUNT", "ROWGUIDCOL", "RULE", "SAVE", "SCHEMA", "SECURITYAUDIT", "SELECT",
    "SEMANTICKEYPHRASETABLE", "SEMANTICSIMILARITYDETAILSTABLE", "SEMANTICSIMILARITYTABLE",
    "SESSION_USER", "SET", "SHUTDOWN", "SOME", "STATISTICS", "SYSTEM_USER", "TABLE",
    "TABLESAMPLE", "TEXTSIZE", "THEN", "TO", "TOP", "TRAN", "TRANSACTION", "TRIGGER",
    "TRUNCATE", "TRY_CONVERT", "TSEQUAL", "UNION", "UNIQUE", "UNPIVOT", "UPDATE", "UPDATETEXT",
    "USE", "USER", "VALUES", "VARYING", "VIEW", "WAITFOR", "WHERE", "WHILE", "WITH",
    "WITHIN_GROUP", "WRITETEXT",
}


# ---------------------------------------------------------------------------
# Pulling the SQL out of the C#
# ---------------------------------------------------------------------------

CONSTANT = re.compile(
    r'(?m)^(?P<indent>[ \t]*)(?:public|private|internal|protected)?[^\n=]*?\bstring\s+'
    r'(?P<name>\w+)\s*=\s*(?P<interp>\$*)"""(?P<body>.*?)"""',
    re.S,
)

# A method that returns SQL: `public static string X(int bucket) => $$"""..."""`. Ten of the
# statements the monitor sends are built this way, and for as long as only constants were read,
# all ten were invisible - a reserved word or a bad clause in any of them could not be found here,
# and one of them reached a host.
BUILDER = re.compile(
    r'(?m)^(?P<indent>[ \t]*)(?:public|private|internal|protected)?[^\n(]*?\bstring\s+'
    r'(?P<name>\w+)\s*\((?P<params>[^)]*)\)\s*=>\s*(?P<interp>\$*)"""(?P<body>.*?)"""',
    re.S,
)

# An interpolated hole. Substituted with a value that is legal wherever a value is legal, so the
# template can be parsed as if it had been built. Numbers for the numeric parameters and a
# predicate for anything spliced in as text.
HOLE = re.compile(r'{{\s*(\w+)\s*}}')


def unindent(body: str) -> str:
    """Apply what the C# compiler does to a raw string literal: drop the first
    newline and remove the closing delimiter's indentation from every line."""
    lines = body.split("\n")
    if lines and not lines[0].strip():
        lines = lines[1:]
    widths = [len(x) - len(x.lstrip()) for x in lines if x.strip()]
    width = min(widths) if widths else 0
    return "\n".join(x[width:] if x.strip() else "" for x in lines)


def dialect_for(path: str) -> str:
    """The config store is SQLite; everything under Storage is SQL Server."""
    return "sqlite" if "ConfigStore" in os.path.basename(path) else "tsql"


def collect(paths: list[str]) -> tuple[list[dict], list[str]]:
    """The SQL constants under these paths, and the raw strings that are not SQL.

    A raw string literal in C# is also how test data is written, and the test project holds
    Prometheus exposition text that happens to be assigned to a variable named after its type.
    Reading that as SQL is not wrong exactly - it parses, it has no comments, it names no tables -
    but it is noise that hides the constants that matter, so anything that does not open with a
    statement is set aside. Set aside and *counted*, not silently dropped: a rule that quietly
    stops applying is how a checker rots.
    """
    found: list[dict] = []
    skipped: list[str] = []
    files: list[str] = []
    for path in paths:
        if os.path.isdir(path):
            files.extend(sorted(glob.glob(os.path.join(path, "**", "*.cs"), recursive=True)))
        else:
            files.append(path)
    for path in files:
        text = io.open(path, encoding="utf-8").read()
        # Constants and builder methods are matched separately rather than in one pass: a builder
        # has parameters to substitute and a constant does not, and telling them apart by looking
        # at which groups matched is how a checker quietly stops checking something.
        matches = [(m, None) for m in CONSTANT.finditer(text)]
        matches += [(m, m.group("params")) for m in BUILDER.finditer(text)]

        for match, parameters in matches:
            sql = unindent(match.group("body"))
            if parameters is not None or "{{" in sql:
                sql = instantiate(sql, parameters or "")
            entry = {
                "path": path,
                "name": match.group("name"),
                "sql": sql,
                "line": text[: match.start()].count("\n") + 1,
                "dialect": dialect_for(path),
            }
            if opens_with_a_statement(sql):
                found.append(entry)
            else:
                skipped.append(f"{path} ({entry['name']})")
    return found, skipped


NUMERIC_TYPES = ("int", "long", "short", "byte", "decimal", "double", "float")

# A hole that follows one of these is being spliced in as a predicate rather than as a name, and
# the two need different stand-ins: `1 = 1` is a predicate, `Col` is not.
PREDICATE_BEFORE = re.compile(r"(?:\bAND|\bOR|\bWHERE|\bON)\s+$", re.I)


def instantiate(template: str, parameters: str) -> str:
    """Replaces every interpolated hole with a value that is legal in its position.

    A template is not SQL until it has been built, and a template with a hole in it is not worth
    parsing - four of the most complicated statements in this codebase are built this way and were
    set aside for as long as only whole constants were read.

    The stand-in depends on the position. A parameter declared numeric gets a number; a hole after
    AND/OR/WHERE/ON gets a predicate; anything else gets a column name, because that is what a
    template splices a table or an ordering into. What none of this can check is a value that is
    wrong for the data, and no text check can.
    """
    numeric: set[str] = set()
    for part in parameters.split(","):
        words = part.split()
        if len(words) >= 2 and words[0] in NUMERIC_TYPES:
            numeric.add(words[1])

    def replace(match: re.Match[str]) -> str:
        name = match.group(1)
        if name in numeric:
            return "42"
        if PREDICATE_BEFORE.search(template[: match.start()]):
            return "1 = 1"
        return "Col"

    return HOLE.sub(replace, template)


STATEMENT = re.compile(
    r"^;?\s*(SELECT|INSERT|UPDATE|DELETE|CREATE|ALTER|DROP|SET|IF|WITH|DECLARE|EXEC|EXECUTE|MERGE|PRINT|USE|BEGIN)\b",
    re.I,
)


def opens_with_a_statement(sql: str) -> bool:
    """True when the first line of real code is the start of a SQL statement.

    The leading semicolon is not optional: `;WITH` is how a common table expression is started when
    the statement before it may not have been terminated, and four of the summarising statements
    here are written that way.
    """
    code, _ = strip_comments(sql, "tsql")
    for line in code.split("\n"):
        line = line.strip()
        if line:
            return bool(STATEMENT.match(line))
    return False


# ---------------------------------------------------------------------------
# Comment handling
# ---------------------------------------------------------------------------


def strip_comments(sql: str, dialect: str) -> tuple[str, list[tuple[int, str]]]:
    """Remove comments, returning the code and any findings about comment syntax.

    T-SQL comments are `--` to end of line, and a balanced block. `//` is not one
    of them: it is two division operators, and SQL Server says so.
    """
    findings: list[tuple[int, str]] = []
    out: list[str] = []
    i = 0
    line = 1
    n = len(sql)
    while i < n:
        ch = sql[i]
        if ch == "\n":
            line += 1
            out.append(ch)
            i += 1
            continue
        if ch == "'":
            # String literal: copy verbatim, it may contain anything.
            j = i + 1
            while j < n:
                if sql[j] == "'" and j + 1 < n and sql[j + 1] == "'":
                    j += 2
                    continue
                if sql[j] == "\n":
                    line += 1
                if sql[j] == "'":
                    break
                j += 1
            out.append(sql[i : min(j + 1, n)])
            i = j + 1
            continue
        if sql.startswith("--", i):
            j = sql.find("\n", i)
            j = n if j == -1 else j
            out.append(" " * (j - i))
            i = j
            continue
        if sql.startswith("/*", i):
            j = sql.find("*/", i + 2)
            if j == -1:
                findings.append((line, "an unterminated /* block comment runs to the end of the script"))
                j = n
            else:
                line += sql.count("\n", i, j)
            out.append(" " * (j + 2 - i))
            i = j + 2
            continue
        if ch == "/" and i + 1 < n and sql[i + 1] == "/":
            j = sql.find("\n", i)
            j = n if j == -1 else j
            findings.append(
                (
                    line,
                    "`//` is not a comment in SQL - SQL Server reads it as division. "
                    "Use `--` for a line comment.",
                )
            )
            out.append(" " * (j - i))
            i = j
            continue
        out.append(ch)
        i += 1
    return "".join(out), findings


# ---------------------------------------------------------------------------
# The checks
# ---------------------------------------------------------------------------

CREATE_TABLE = re.compile(r"\bCREATE\s+TABLE\s+(?P<name>(?:\[[^\]]+\]|\w+)(?:\.\w+)?)\s*\((?P<body>.*?)\)\s*;", re.S | re.I)
CREATE_INDEX = re.compile(r"\bCREATE\s+(?P<kind>UNIQUE\s+|CLUSTERED\s+|NONCLUSTERED\s+)?INDEX\s+(?P<name>\S+)\s+ON\s+(?P<table>\S+)", re.I)
GUARD = re.compile(r"IF\s+OBJECT_ID\s*\(\s*N?'[^']+'\s*,\s*N?'[A-Z]+'\s*\)\s+IS\s+NULL\s+BEGIN", re.I)
DESTRUCTIVE = re.compile(r"\b(DROP|ALTER|TRUNCATE\s+TABLE)\b", re.I)


def check_columns(where: str, line0: int, body: str, report: Report, dialect: str) -> None:
    """Every column definition starts with an identifier. Flag the reserved ones."""
    depth = 0
    for offset, raw in enumerate(body.split("\n")):
        line = raw.strip()
        if not line or line.startswith("--"):
            depth += line.count("(") - line.count(")")
            continue
        # A column definition: identifier, then a type. Constraint lines start with
        # a keyword and are not column names.
        match = re.match(r"^(\[[^\]]+\]|\w+)\s+\w", line)
        if not match:
            depth += line.count("(") - line.count(")")
            continue
        name = match.group(1)
        bare = name[1:-1] if name.startswith("[") else name
        if not name.startswith("[") and bare.upper() in RESERVED:
            report.add(
                where,
                line0 + offset + 1,
                "reserved-word",
                f"column `{bare}` is reserved in {dialect}; write it as [{bare}]",
            )
        depth += line.count("(") - line.count(")")


def check_constant(constant: dict, report: Report) -> None:
    where = f"{constant['path']}:{constant['line']} ({constant['name']})"
    dialect = constant["dialect"]
    sql = constant["sql"]

    code, comment_findings = strip_comments(sql, dialect)
    for offset, message in comment_findings:
        report.add(where, offset, "comment-syntax", message)

    is_schema = "TABLES" in constant["name"].upper() or "TABLE" in constant["name"].upper()

    for match in CREATE_TABLE.finditer(code):
        name = match.group("name")
        line0 = code[: match.start()].count("\n")
        if is_schema and not GUARD.search(code, 0, match.start()):
            report.add(
                where,
                line0 + 1,
                "unguarded-create",
                f"CREATE TABLE {name} is not behind an IF OBJECT_ID(...) IS NULL guard; "
                "the schema is created lazily and a second run must be a no-op",
            )
        check_columns(where, line0, match.group("body"), report, dialect)

    if is_schema:
        for match in DESTRUCTIVE.finditer(code):
            report.add(
                where,
                code[: match.start()].count("\n") + 1,
                "destructive",
                f"a schema script contains `{match.group(0)}`; the monitor adds objects and "
                "never removes them, so an upgrade cannot surprise an operator",
            )

    for match in CREATE_INDEX.finditer(code):
        if not match.group("table"):
            report.add(where, code[: match.start()].count("\n") + 1, "index", "CREATE INDEX has no target table")


# Tables the monitor reads and writes that it does not create. Everything else under
# dbo. has to come from one of the schema constants, or a job fails at run time with
# "Invalid object name" - which reads like a broken deployment rather than a missing
# CREATE, and is how the rollup tables went unnoticed for a release.
FOREIGN_OBJECTS = {"fn_DbLogFileName", "sybdbcs"}


def check_references(constants: list[dict], report: Report) -> None:
    """Every dbo object the monitor queries has to be one the monitor creates."""
    created: dict[str, str] = {}
    for constant in constants:
        code, _ = strip_comments(constant["sql"], constant["dialect"])
        for match in CREATE_TABLE.finditer(code):
            created[match.group(1).split(".")[-1]] = constant["name"]

    for constant in constants:
        where = f"{constant['path']}:{constant['line']} ({constant['name']})"
        code, _ = strip_comments(constant["sql"], constant["dialect"])
        for match in re.finditer(r"\bdbo\.(\w+)", code):
            name = match.group(1)
            if name in created or name in FOREIGN_OBJECTS:
                continue
            report.add(
                where,
                code[: match.start()].count("\n") + 1,
                "missing-table",
                f"dbo.{name} is queried but no schema constant creates it; add a guarded "
                f"CREATE TABLE, or list it in FOREIGN_OBJECTS if the host owns it",
            )


# ---------------------------------------------------------------------------
# Optional real parsing
# ---------------------------------------------------------------------------


def parse_with_sqlglot(constants: list[dict], report: Report) -> int:
    try:
        import sqlglot  # noqa: PLC0415
    except ImportError:
        return 0

    # sqlglot logs a line per construct it does not model. Those lines are about
    # sqlglot, not about this code, and they bury the findings.
    import logging  # noqa: PLC0415

    logging.getLogger("sqlglot").setLevel(logging.ERROR)

    parsed = 0
    for constant in constants:
        where = f"{constant['path']}:{constant['line']} ({constant['name']})"
        code, _ = strip_comments(constant["sql"], constant["dialect"])

        # A guarded batch is IF ... BEGIN <statements> END, which sqlglot does not
        # model - it downgrades the whole thing to an opaque command and checks
        # nothing inside it. Pull the inner statements out and parse them on their
        # own, which is also what SQL Server does with them.
        statements: list[tuple[int, str]] = []
        for block in re.finditer(r"\bBEGIN\b(.*?)\bEND\b", code, re.S | re.I):
            for piece in block.group(1).split(";"):
                if piece.strip():
                    offset = block.start(1) + block.group(1).find(piece)
                    statements.append((code[:offset].count("\n"), piece))
        if not statements:
            statements = [(0, code)]

        for offset, statement in statements:
            try:
                sqlglot.parse(statement, dialect=constant["dialect"], error_level=None)
                parsed += 1
            except Exception as exception:  # noqa: BLE001
                report.add(
                    where,
                    offset + 1,
                    "parse",
                    f"{type(exception).__name__}: {str(exception).splitlines()[0][:160]}",
                )
    return parsed


# ---------------------------------------------------------------------------


def main(argv: list[str]) -> int:
    paths = argv[1:] or ["Web.Monitoring"]
    constants, skipped = collect(paths)
    if not constants:
        print(f"check-sql: no SQL constants found under {', '.join(paths)}")
        return 1

    report = Report()
    for constant in constants:
        check_constant(constant, report)
    check_references(constants, report)
    parsed = parse_with_sqlglot(constants, report)

    if report.ok:
        note = f", {parsed} parsed by sqlglot" if parsed else ", sqlglot not installed - structural rules only"
        aside = f" ({len(skipped)} raw strings set aside as not SQL)" if skipped else ""
        print(f"check-sql: {len(constants)} SQL constants clean{note}{aside}")
        return 0

    for where, line, rule, message in report.findings:
        print(f"{where}:{line}: [{rule}] {message}")
    print(f"\ncheck-sql: {len(report.findings)} finding(s) in {len(constants)} constants")
    return 1


if __name__ == "__main__":
    sys.exit(main(sys.argv))