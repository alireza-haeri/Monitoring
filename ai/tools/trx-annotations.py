#!/usr/bin/env python3
"""Turn a failed test run into GitHub annotations.

Written because the runner's log lives on a blob host that is not reachable from
where this branch is worked on, so `gh run view --log` and artifact downloads both
end in a bare `EOF`. What *is* reachable is the check run's annotations, and an
annotation only appears if the workflow prints `::error::` - which means the job
has to read its own results and say so.

The TRX file is the right source rather than the console log: it carries the test
name, the outcome and the assertion message as structured data, so no parsing has
to guess at where a message starts.

Usage: python3 ai/tools/trx-annotations.py [path-or-glob ...]     (default: TestResults)
"""

from __future__ import annotations

import glob
import sys
import xml.etree.ElementTree as ET

NAMESPACE = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"

# How much of a message to publish. xUnit assertion messages can run to a page when
# they dump a collection, and an annotation that long is an annotation nobody reads.
MAX_MESSAGE = 900


def text(element: ET.Element | None) -> str:
    """The text of an element, or empty. Attributes are read with .get, not through here."""
    return (element.text or "").strip() if element is not None else ""


def collect(paths: list[str]) -> list[str]:
    files: list[str] = []
    for path in paths:
        if any(character in path for character in "*?["):
            files.extend(sorted(glob.glob(path, recursive=True)))
        else:
            files.extend(sorted(glob.glob(path + "/**/*.trx", recursive=True)))
    return files


def main(argv: list[str]) -> int:
    files = collect(argv[1:] or ["TestResults"])
    if not files:
        print("::warning::trx-annotations: no .trx files found, so nothing could be reported")
        return 0

    failures = 0
    unreadable: list[str] = []
    for path in files:
        try:
            tree = ET.parse(path)
        except ET.ParseError as exception:
            # Said, and not passed over: a result file this tool cannot read is a result nobody
            # has looked at, and reporting "everything passed" over it would be a lie.
            unreadable.append(path)
            print(f"::warning::trx-annotations: {path} could not be read: {exception}")
            continue

        for result in tree.getroot().iter(f"{NAMESPACE}UnitTestResult"):
            if (result.get("outcome") or "") not in {"Failed", "Error", "Timeout", "Aborted"}:
                continue

            failures += 1
            test = result.get("testName") or "(unnamed test)"
            message = text(result.find(f"{NAMESPACE}Output/{NAMESPACE}ErrorInfo/{NAMESPACE}Message"))
            stack = text(result.find(f"{NAMESPACE}Output/{NAMESPACE}ErrorInfo/{NAMESPACE}StackTrace"))

            print(f"::error::FAILED {test}")
            for line in (message or "(no message)").splitlines():
                if line.strip():
                    print(f"::error::  {line.strip()[:MAX_MESSAGE]}")

            # The first frames only. A stack trace through the async state machine is mostly
            # repetition, and the frame that matters is the one in this repository.
            frames = [line.strip() for line in stack.splitlines() if "Web.Monitoring" in line]
            for frame in frames[:4]:
                # The frame already begins with "at"; printing one more would read "at at".
                print(f"::error::  {frame.removeprefix('at ').strip()[:MAX_MESSAGE]}")

    if failures:
        print(f"::error::{failures} failed test(s) across {len(files)} result file(s)")
    elif unreadable:
        print(f"::warning::trx-annotations: {len(unreadable)} result file(s) could not be read, so nothing is known about them")
    else:
        print(f"trx-annotations: every test in {len(files)} result file(s) passed")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))