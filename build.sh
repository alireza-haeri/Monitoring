#!/usr/bin/env bash
# Builds and tests Web.Monitoring outside Windows (Linux/macOS CI, local checks).
#
#   ./build.sh              restore + build + test (Debug)
#   ./build.sh --release    the same in Release
#   ./build.sh --skip-tests build only
#
# The project carries RuntimeIdentifier=win-x64 because that is what the host runs; a
# framework-dependent build for that runtime identifier works from any OS, so this script
# never needs Windows to answer "does it compile".
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
app="$root/Web.Monitoring/Web.Monitoring.csproj"
tests="$root/Web.Monitoring.Tests/Web.Monitoring.Tests.csproj"

configuration="Debug"
skip_tests=0

for argument in "$@"; do
    case "$argument" in
        --release|-r) configuration="Release" ;;
        --skip-tests) skip_tests=1 ;;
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

if command -v python3 >/dev/null 2>&1 && [ -f "$root/tools/check-delimiters.py" ]; then
    python3 "$root/tools/check-delimiters.py" || true
fi

echo "==> building Web.Monitoring ($configuration)"
dotnet build "$app" -c "$configuration" --nologo

if [ "$skip_tests" -eq 0 ] && [ -f "$tests" ]; then
    echo "==> running tests"
    dotnet test "$tests" -c "$configuration" --nologo
fi

echo "==> done"