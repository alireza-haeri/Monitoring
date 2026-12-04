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

# --- failed tests, with the assertion that failed ---------------------------------------
# xunit prints the name, then "Error Message:", then the assertion. Keeping the assertion
# next to the name is the difference between a readable failure and a scroll through a log.
#
# The line after "Error Message:" is the one that matters and it is the one that used to be
# missed: the header was kept and the reason was thrown away, which turned every failure into
# a name and a colon. The line below is taken as the reason, and the stack frames that follow
# it are left out on purpose - a frame list is never the reason.
if grep -qE '^ *Failed [A-Za-z0-9_.]+' "$log"; then
    awk '
        function emit() {
            if (name == "") return
            message = name
            if (detail != "") message = message "  ->  " detail
            gsub(/%/, "%25", message)
            gsub(/\r/, "", message)
            print "::error title=test failure::" message
        }
        /^ *Failed [A-Za-z0-9_.]+/ { emit(); name = $2; detail = ""; reason = 0; next }
        /^ *(Passed!|Failed!|Total tests|Test Run)/ { emit(); name = ""; detail = ""; reason = 0; next }
        name != "" && reason == 1 && $0 ~ /[^ \t]/ {
            line = $0
            sub(/^ +/, "", line)
            sub(/ +$/, "", line)
            detail = substr(line, 1, 900)
            reason = 0
            next
        }
        name != "" && /^ *Error Message:/ { reason = 1; next }
        name != "" && (/Assert\./ || /Expected/ || /Actual/) {
            line = $0
            sub(/^ +/, "", line)
            sub(/ +$/, "", line)
            detail = (detail == "" ? line : detail " | " line)
        }
        END { emit() }
    ' "$log" | head -n 40

    annotation_count=1
fi

# --- the summary line, so a green run says how many tests passed ------------------------
summary="$(grep -E '^(Passed!|Failed!)' "$log" | tail -n 1)"
if [ -n "$summary" ]; then
    level="error"
    case "$summary" in Passed!*) level="notice" ;; esac
    echo "::${level} title=test summary::$(encode "$summary")"
fi

# --- whatever the patterns above did not catch -----------------------------------------
if [ "$annotation_count" -eq 0 ]; then
    tail_text="$(tail -n 60 "$log")"
    echo "::error title=build or test failed, log not recognised::$(encode "$tail_text")"
else
    # A short tail alongside the parsed lines: the first error is rarely the whole story.
    echo "::notice title=log tail ($(basename "$log"))::$(encode "$(tail -n 25 "$log")")"
fi