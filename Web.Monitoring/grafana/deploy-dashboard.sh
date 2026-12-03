#!/usr/bin/env bash
#
# Pushes the dashboard into a Grafana that is already running - the path for an
# installation you manage yourself instead of the compose file next to this script.
#
# Usage:
#   GRAFANA_URL=http://localhost:3000 \
#   GRAFANA_TOKEN=glsa_xxxxxxxx \
#   ./deploy-dashboard.sh
#
# GRAFANA_TOKEN is a service account token: Administration -> Users and access ->
# Service accounts -> Add token (role: Editor is enough). Without a token the
# script falls back to GRAFANA_USER / GRAFANA_PASSWORD, which on Grafana 10+ needs
# GF_AUTH_BASIC_ENABLED=true.
#
# Optional:
#   DATASOURCE_UID      use this data source instead of looking one up
#   DATASOURCE_NAME     look up the data source by name instead of by type
#   GRAFANA_FOLDER_UID  import into this dashboard folder
#   DASHBOARD_FILE      import another dashboard JSON
#
# The dashboard in this repository points at the uid `wagecore-mssql`, which is what
# the provisioning file creates. When you import into an existing Grafana, this
# script rewrites that uid to whatever data source you actually have, so no panel
# has to be fixed by hand.

set -euo pipefail

cd "$(dirname "$0")"

GRAFANA_URL="${GRAFANA_URL:-http://localhost:3000}"
DASHBOARD_FILE="${DASHBOARD_FILE:-dashboards/wagecore-api-monitoring.json}"

for tool in curl jq; do
    command -v "$tool" >/dev/null 2>&1 || {
        echo "error: $tool is required and was not found in PATH." >&2
        exit 1
    }
done

[ -f "$DASHBOARD_FILE" ] || {
    echo "error: $DASHBOARD_FILE not found." >&2
    exit 1
}

auth_args=()
if [ -n "${GRAFANA_TOKEN:-}" ]; then
    auth_args+=(-H "Authorization: Bearer ${GRAFANA_TOKEN}")
elif [ -n "${GRAFANA_USER:-}" ] && [ -n "${GRAFANA_PASSWORD:-}" ]; then
    auth_args+=(-u "${GRAFANA_USER}:${GRAFANA_PASSWORD}")
else
    echo "error: set GRAFANA_TOKEN, or GRAFANA_USER and GRAFANA_PASSWORD." >&2
    exit 1
fi

api() {
    curl --fail --silent --show-error --location "${auth_args[@]}" -H 'Content-Type: application/json' "$@"
}

# --------------------------------------------------------------- data source
if [ -z "${DATASOURCE_UID:-}" ]; then
    echo "Looking up an MSSQL data source on ${GRAFANA_URL}..."
    datasources=$(api "${GRAFANA_URL}/api/datasources")

    DATASOURCE_UID=$(jq -r --arg name "${DATASOURCE_NAME:-}" '
        [ .[] | select(($name != "" and .name == $name) or ($name == "" and .type == "mssql")) ]
        | (.[0].uid // empty)
    ' <<<"$datasources")

    if [ -z "$DATASOURCE_UID" ]; then
        echo "error: no MSSQL data source found. Create one in Grafana (Connections ->" >&2
        echo "       Data sources -> Microsoft SQL Server), then run this script again." >&2
        echo "       Or pass DATASOURCE_UID=<uid> to use an existing one." >&2
        exit 1
    fi
fi
echo "Using data source uid: ${DATASOURCE_UID}"

# ------------------------------------------------------------------ payload
payload=$(jq --arg uid "$DATASOURCE_UID" --arg folder "${GRAFANA_FOLDER_UID:-}" '
    walk(if type == "object" and (.uid? == "wagecore-mssql") then .uid = $uid else . end)
    | { dashboard: ., overwrite: true, message: "deployed by deploy-dashboard.sh" }
    | if $folder == "" then . else . + { folderUid: $folder } end
' "$DASHBOARD_FILE")

title=$(jq -r '.dashboard.title' <<<"$payload")

# POST /api/dashboards/db is how the UI saves a dashboard: same validation, same
# version history, and `overwrite` makes a repeated run safe.
response=$(api -X POST "${GRAFANA_URL}/api/dashboards/db" -d "$payload")

dashboard_url=$(jq -r '.url // empty' <<<"$response")
echo "Imported \"${title}\" (version $(jq -r '.version // "?"' <<<"$response"), uid $(jq -r '.uid // "?"' <<<"$response"))."

if [ -n "$dashboard_url" ]; then
    echo "Open it at: ${GRAFANA_URL}${dashboard_url}"
else
    echo "Open it at: ${GRAFANA_URL} (folder: ${GRAFANA_FOLDER_UID:-General})"
fi
