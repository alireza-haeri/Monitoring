#!/usr/bin/env bash
# Builds and tests Web.Monitoring outside Windows (Linux/macOS CI, local checks).
#
#   ./build.sh              restore + build + test (Debug)
#   ./build.sh --release    the same in Release
#   ./build.sh --skip-tests build only
#   ./build.sh --publish    Release + the win-x64 publish folder used for deployment
#
# The project no longer pins a runtime identifier: it builds, tests and publishes on any
# OS, and only `--publish` says where the output is going (win-x64, framework-dependent).
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
app="$root/Web.Monitoring/Web.Monitoring.csproj"
tests="$root/Web.Monitoring.Tests/Web.Monitoring.Tests.csproj"

configuration="Debug"
skip_tests=0
publish=0

for argument in "$@"; do
    case "$argument" in
        --release|-r) configuration="Release" ;;
        --skip-tests) skip_tests=1 ;;
        --publish|-p) publish=1 ; configuration="Release" ;;
        --help|-h)
            sed -n '2,9p' "${BASH_SOURCE[0]}"
            exit 0
            ;;
        *)
            echo "unknown option: $argument" >&2
            exit 2
            ;;
    esac
done

if ! command -v dotnet >/dev/null 2>&1; then
    echo "The dotnet SDK was not found on PATH. Install .NET SDK 8.0 or newer and run this script again." >&2
    exit 127
fi

if command -v python3 >/dev/null 2>&1; then
    if [ -f "$root/ai/tools/check-delimiters.py" ]; then
        python3 "$root/ai/tools/check-delimiters.py" || true
    fi

    # A broken dashboard draws an empty panel rather than an error, so it is checked here instead
    # of in a browser. This one does block the build.
    if [ -f "$root/grafana/tools/verify-dashboards.py" ]; then
        python3 "$root/grafana/tools/verify-dashboards.py" || exit 1
    fi
fi

echo "==> building Web.Monitoring ($configuration)"
dotnet build "$app" -c "$configuration" --nologo

if [ "$skip_tests" -eq 0 ] && [ -f "$tests" ]; then
    echo "==> running tests"
    dotnet test "$tests" -c "$configuration" --nologo
fi

if [ "$publish" -eq 1 ]; then
    # The runtime identifier belongs to the publish command, not to the project file, so the
    # same source builds and tests on any OS and only this line says where it is going.
    echo "==> publishing (Release, win-x64, framework-dependent)"
    dotnet publish "$app" -c Release -r win-x64 --self-contained false --nologo
fi

echo "==> done"