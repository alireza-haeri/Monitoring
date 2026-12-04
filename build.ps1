<#
.SYNOPSIS
    Builds and tests Web.Monitoring on Windows.

.DESCRIPTION
    One entry point for the whole repository, so "does it build" has a single answer
    instead of one per folder:

        .\build.ps1              restore + build + test (Debug)
        .\build.ps1 -Release     the same in Release
        .\build.ps1 -Publish     Release + the win-x64 publish folder used for deployment
        .\build.ps1 -SkipTests   build only

    The runtime identifier is passed to `dotnet publish` here rather than pinned in the
    project file, so the same source also builds and tests on Linux and macOS.

    Nothing here deploys anything: it only produces the output, so the script is safe to
    run on a machine that has no access to the monitoring database.
#>
[CmdletBinding()]
param(
    [switch]$Release,
    [switch]$Publish,
    [switch]$SkipTests,
    [string]$Configuration
)

$ErrorActionPreference = 'Stop'

if (-not $Configuration) {
    $Configuration = if ($Release) { 'Release' } else { 'Debug' }
}

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$app = Join-Path $root 'Web.Monitoring\Web.Monitoring.csproj'
$tests = Join-Path $root 'Web.Monitoring.Tests\Web.Monitoring.Tests.csproj'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'The dotnet SDK was not found on PATH. Install .NET SDK 8.0 or newer (https://dotnet.microsoft.com/download) and run this script again.'
}

$python = Get-Command python -ErrorAction SilentlyContinue
if (-not $python) { $python = Get-Command python3 -ErrorAction SilentlyContinue }

if ($python) {
    $check = Join-Path $root 'ai\tools\check-delimiters.py'
    if (Test-Path $check) {
        # Cheap insurance that runs anywhere: the delimiters balance. It is not a compiler and it
        # never blocks the build, so a machine without Python simply skips it.
        & $python.Source $check
    }

    $dashboards = Join-Path $root 'grafana\tools\verify-dashboards.py'
    if (Test-Path $dashboards) {
        # A broken dashboard draws an empty panel rather than an error, so this one does block.
        & $python.Source $dashboards
        if ($LASTEXITCODE -ne 0) { throw 'Dashboard verification failed.' }
    }
}

Write-Host "==> building Web.Monitoring ($Configuration)" -ForegroundColor Cyan
dotnet build $app -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE." }

if (-not $SkipTests) {
    if (-not (Test-Path $tests)) {
        Write-Warning "Test project not found at $tests - skipping tests."
    }
    else {
        Write-Host '==> running tests' -ForegroundColor Cyan
        dotnet test $tests -c $Configuration --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet test failed with exit code $LASTEXITCODE." }
    }
}

if ($Publish) {
    # The runtime identifier lives here rather than in the project file, so the same source
    # builds, tests and publishes on any OS and only this one line says where it is going.
    Write-Host '==> publishing (Release, win-x64, framework-dependent)' -ForegroundColor Cyan
    dotnet publish $app -c Release -r win-x64 --self-contained false --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }
    Write-Host '==> publish output: Web.Monitoring\bin\Release\net8.0\win-x64\publish' -ForegroundColor Green
}

Write-Host '==> done' -ForegroundColor Green