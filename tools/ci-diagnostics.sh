#!/usr/bin/env bash
#
# Turns a build or test log into GitHub annotations.
#
# It exists because the workflow runner's logs are served from a host that is not always
# reachable from everywhere the branch is worked on, while annotations are part of the
# check-run and can be read from the API. The same reason it is worth having for a human:
# the compile errors land next to the code they belong to instead of buried in a scrollback.
#
# Usage: ci-diagnostics.sh <log-file> [max-annotations]
set -uo pipefail

log="${1:-}"
limit="${2:-40}"

if [ ! -f "$log" ]; then
    echo "::warning::no log file at '$log', nothing to annotate"
    exit 0
fi

# Log-command property values escape %, CR and LF; everything else passes through.
encode() {
    local value="$1"
    value="${value//'%'/'%25'}"
    value="${value//$'\r'/'%0D'}"
    value="${value//$'\n'/'%0A'}"
    printf '%s' "$value"
}

annotation_count=0

# --- compiler and restore diagnostics: path/File.cs(12,34): error CS1061: message -------
while IFS= read -r line; do
    [ -n "$line" ] || continue

    path="${line%%(*}"
    rest="${line#*(}"
    location="${rest%%)*}"
    rest="${rest#*) }"

    code="${rest%%:*}"
    message="${rest#*: }"

    row="${location%%,*}"
    column="${location##*,}"

    level="error"
    case "$rest" in warning*) level="warning" ;; esac

    echo "::${level} file=${path},line=${row},col=${column},title=${code}::$(encode "$message")"

    annotation_count=$((annotation_count + 1))
    [ "$annotation_count" -lt "$limit" ] || break
done < <(grep -E '\([0-9]+,[0-9]+\): (error|warning) [A-Z]+[0-9]+' "$log" | head -n "$limit")

# --- failed tests ----------------------------------------------------------------------
if grep -qE '^\s*(Failed|Passed!|Failed!)' "$log"; then
    while IFS= read -r name; do
        [ -n "$name" ] || continue
        echo "::error title=test failure::${name}"
        annotation_count=$((annotation_count + 1))
    done < <(grep -oE 'Failed [A-Za-z0-9_.]+' "$log" | sort -u | head -n 20)
fi

# --- whatever the patterns above did not catch -----------------------------------------
if [ "$annotation_count" -eq 0 ]; then
    tail_text="$(tail -n 60 "$log")"
    echo "::error title=build or test failed, log not recognised::$(encode "$tail_text")"
else
    # A short tail alongside the parsed lines: the first error is rarely the whole story.
    echo "::notice title=log tail ($(basename "$log"))::$(encode "$(tail -n 25 "$log")")"
fi