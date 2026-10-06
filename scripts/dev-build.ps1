# Dev build + verify script for BeagleTerm
# Runs frontend build, backend build, type-check, and unit tests.
# Skips steps when source files haven't changed.
#
# Usage:
#   ./scripts/dev-build.ps1              # incremental build + verify
#   ./scripts/dev-build.ps1 -Run         # build if needed, then launch Photino app
#   ./scripts/dev-build.ps1 -Watch       # build, then dotnet watch + frontend dev server
#   ./scripts/dev-build.ps1 -SkipTests   # skip unit tests
#   ./scripts/dev-build.ps1 -Force       # rebuild everything

param(
    [switch]$Force,
    [switch]$SkipTests,
    [switch]$Run,
    [switch]$Watch
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$StampDir = Join-Path $RepoRoot ".build-stamps"
$Backend = Join-Path $RepoRoot "src/BeagleTerm/BeagleTerm.csproj"
$Frontend = Join-Path $RepoRoot "src/BeagleTerm.Frontend"
$Tests = Join-Path $RepoRoot "tests/BeagleTerm.Tests"

# Kill running BeagleTerm to release locked binaries
$btProcs = Get-Process -Name "BeagleTerm" -ErrorAction SilentlyContinue
if ($btProcs) {
    Write-Host "Stopping running BeagleTerm..." -ForegroundColor Yellow
    $btProcs | Stop-Process -Force
    Start-Sleep -Milliseconds 500
}

if (!(Test-Path $StampDir)) { New-Item -ItemType Directory -Path $StampDir | Out-Null }

function Get-LatestWrite([string]$Path, [string[]]$Include) {
    $files = Get-ChildItem -Path $Path -Recurse -Include $Include -File -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '[\\/](node_modules|\.svelte-kit|dist|bin|obj)[\\/]' }
    if ($files) {
        return ($files | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1).LastWriteTimeUtc
    }
    return [DateTime]::MinValue
}

function Get-Stamp([string]$Name) {
    $file = Join-Path $StampDir "$Name.stamp"
    if (Test-Path $file) {
        return (Get-Item $file).LastWriteTimeUtc
    }
    return [DateTime]::MinValue
}

function Set-Stamp([string]$Name) {
    $file = Join-Path $StampDir "$Name.stamp"
    [IO.File]::WriteAllText($file, (Get-Date -Format o))
}

$failed = $false
$steps = @()

# --- Step 1: Frontend build ---
$frontendLatest = Get-LatestWrite $Frontend @("*.svelte", "*.ts", "*.js", "*.css", "*.html", "*.json")
$frontendStamp = Get-Stamp "frontend-build"

if ($Force -or ($frontendLatest -gt $frontendStamp)) {
    Write-Host "[1/4] Building frontend..." -ForegroundColor Cyan
    Push-Location $Frontend
    try {
        & pnpm install --frozen-lockfile 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "pnpm install failed" }
        & pnpm build
        if ($LASTEXITCODE -ne 0) { throw "Frontend build failed" }
        Set-Stamp "frontend-build"
        $steps += "frontend-build: rebuilt"

        # Prune stale hashed bundles. vite.config.ts sets emptyOutDir:false on purpose
        # (deleting mid-copy is the MSB3030 race with MSBuild's content enumeration), so
        # every build's content-hashed assets accumulate in wwwroot forever — 53 generations
        # / 474 MB before anyone measured it, all of which then ship. Age-based, not
        # reference-based: index.html only names entry chunks, not the chunks those import,
        # and a week-old file cannot be mid-copy in any build that is still running.
        $assetsDir = Join-Path $RepoRoot "src/BeagleTerm/wwwroot/assets"
        if (Test-Path $assetsDir) {
            $cutoff = (Get-Date).AddDays(-7)
            $stale = Get-ChildItem $assetsDir -File | Where-Object { $_.LastWriteTime -lt $cutoff }
            if ($stale) {
                $stale | Remove-Item -Force
                $freedMB = [math]::Round(($stale | Measure-Object Length -Sum).Sum / 1MB, 1)
                Write-Host "  Pruned $($stale.Count) stale bundle(s) from wwwroot/assets ($freedMB MB)" -ForegroundColor DarkGray
            }
        }
    } catch {
        Write-Host "  FAILED: $_" -ForegroundColor Red
        $failed = $true
    } finally {
        Pop-Location
    }
} else {
    Write-Host "[1/4] Frontend build: up to date" -ForegroundColor DarkGray
    $steps += "frontend-build: skipped"
}

# --- Step 2: Backend build ---
$backendSources = Join-Path $RepoRoot "src"
$backendLatest = Get-LatestWrite $backendSources @("*.cs", "*.csproj")
$backendStamp = Get-Stamp "backend-build"

$SessionServer = Join-Path $RepoRoot "src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj"
$SessionServerOut = Join-Path $RepoRoot "src/BeagleTerm/bin/Debug/net10.0/session-server"

if ($Force -or ($backendLatest -gt $backendStamp)) {
    Write-Host "[2/4] Building backend + session server..." -ForegroundColor Cyan
    & dotnet build $Backend -c Debug -p:SkipFrontend=true --nologo -v q
    if ($LASTEXITCODE -ne 0) {
        Write-Host "  FAILED" -ForegroundColor Red
        $failed = $true
    } else {
        # The WSL/SSH payloads (session-server/linux-x64 and linux-x64-fd) are published by
        # BeagleTerm.csproj's PublishSessionServer target as part of the build above. It cleans
        # both outputs, gives the FD flavor its own bin/obj, and fails on a contaminated FD
        # deps.json. Do not publish them again here: two `dotnet publish` calls into the same
        # bin/obj is how an FD payload ends up carrying the self-contained deps.json.
        $payloadStamp = Join-Path $SessionServerOut "payload.stamp"
        if (!(Test-Path $payloadStamp)) {
            Write-Host "  FAILED: session-server payload was not produced ($payloadStamp missing)" -ForegroundColor Red
            $failed = $true
        } else {
            Set-Stamp "backend-build"
            $steps += "backend-build: rebuilt (+ session server)"
        }
    }
} else {
    Write-Host "[2/4] Backend build: up to date" -ForegroundColor DarkGray
    $steps += "backend-build: skipped"
}

if ($failed) {
    Write-Host "`nBuild failed. Skipping checks." -ForegroundColor Red
    exit 1
}

# --- Step 3: Frontend type-check (skip with -Run/-Watch for speed) ---
if ($Run -or $Watch) {
    $reason = if ($Run) { "-Run" } else { "-Watch" }
    Write-Host "[3/4] Frontend type-check: skipped ($reason)" -ForegroundColor DarkGray
    $steps += "frontend-check: skipped ($reason)"
} elseif ($Force -or ($frontendLatest -gt (Get-Stamp "frontend-check"))) {
    Write-Host "[3/4] Frontend type-check..." -ForegroundColor Cyan
    Push-Location $Frontend
    try {
        & npx svelte-check --threshold error
        if ($LASTEXITCODE -ne 0) { throw "svelte-check failed" }
        Set-Stamp "frontend-check"
        $steps += "frontend-check: passed"
    } catch {
        Write-Host "  FAILED: $_" -ForegroundColor Red
        $failed = $true
    } finally {
        Pop-Location
    }
} else {
    Write-Host "[3/4] Frontend type-check: up to date" -ForegroundColor DarkGray
    $steps += "frontend-check: skipped"
}

# --- Step 4: Unit tests (skip with -Run/-Watch or -SkipTests) ---
if ($Run -or $Watch -or $SkipTests) {
    $reason = if ($Run) { "-Run" } elseif ($Watch) { "-Watch" } else { "-SkipTests" }
    Write-Host "[4/4] Unit tests: skipped ($reason)" -ForegroundColor DarkGray
    $steps += "unit-tests: skipped ($reason)"
} elseif ($Force -or ($backendLatest -gt (Get-Stamp "unit-tests"))) {
    Write-Host "[4/4] Running unit tests..." -ForegroundColor Cyan
    & dotnet test $Tests -c Debug -p:SkipFrontend=true --nologo -v q
    if ($LASTEXITCODE -ne 0) {
        # Never stamp a failed run: the stamp means "passed at this source state", and a stamp
        # here made the next invocation skip the tests and report success.
        Write-Host "  Unit tests FAILED (check output above)" -ForegroundColor Red
        $steps += "unit-tests: FAILED"
        $failed = $true
    } else {
        Set-Stamp "unit-tests"
        $steps += "unit-tests: passed"
    }
} else {
    Write-Host "[4/4] Unit tests: up to date" -ForegroundColor DarkGray
    $steps += "unit-tests: skipped"
}

# --- Summary ---
Write-Host ""
foreach ($s in $steps) {
    $color = if ($s -match "skipped") { "DarkGray" } elseif ($s -match "FAILED") { "Red" } else { "Green" }
    Write-Host "  $s" -ForegroundColor $color
}

if ($failed) {
    Write-Host "`nBuild failed." -ForegroundColor Red
    exit 1
}

# --- Launch ---
if ($Run) {
    # Launch the Photino desktop app
    Write-Host "`nLaunching BeagleTerm..." -ForegroundColor Cyan
    $pshome_path = Split-Path (Get-Command pwsh).Source
    $env:PSHOME = $pshome_path
    Start-Process -FilePath "dotnet" -ArgumentList "run", "--project", $Backend, "--no-build" -WindowStyle Normal
    Write-Host "  BeagleTerm launched." -ForegroundColor Green
} elseif ($Watch) {
    Write-Host ""

    # Kill existing dev servers on our ports
    $backendPort = Get-NetTCPConnection -LocalPort 5280 -ErrorAction SilentlyContinue
    $frontendPort = Get-NetTCPConnection -LocalPort 5273 -ErrorAction SilentlyContinue
    if ($backendPort) {
        Write-Host "Stopping existing backend on :5280..." -ForegroundColor Yellow
        $backendPort | ForEach-Object { Stop-Process -Id $_.OwningProcess -Force -ErrorAction SilentlyContinue }
        Start-Sleep -Milliseconds 500
    }
    if ($frontendPort) {
        Write-Host "Stopping existing frontend on :5273..." -ForegroundColor Yellow
        $frontendPort | ForEach-Object { Stop-Process -Id $_.OwningProcess -Force -ErrorAction SilentlyContinue }
        Start-Sleep -Milliseconds 500
    }

    # Start backend with dotnet watch (auto-reloads on C# changes)
    Write-Host "Starting backend (dotnet watch) on :5280..." -ForegroundColor Cyan
    $pshome_path = Split-Path (Get-Command pwsh).Source
    $env:PSHOME = $pshome_path
    Start-Process -FilePath "dotnet" -ArgumentList "watch", "run", "--project", $Backend, "-p:SkipFrontend=true", "--", "--dev-server", "--port", "5280" -WindowStyle Normal

    # Start frontend dev server (Vite HMR)
    Write-Host "Starting frontend (pnpm dev) on :5273..." -ForegroundColor Cyan
    Push-Location $Frontend
    Start-Process -FilePath "cmd" -ArgumentList "/c", "pnpm dev"
    Pop-Location

    # Wait for ports
    Write-Host "Waiting for servers..." -ForegroundColor Gray
    $timeout = 30
    $elapsed = 0
    while ($elapsed -lt $timeout) {
        $b = Get-NetTCPConnection -LocalPort 5280 -ErrorAction SilentlyContinue
        $f = Get-NetTCPConnection -LocalPort 5273 -ErrorAction SilentlyContinue
        if ($b -and $f) { break }
        Start-Sleep -Seconds 1
        $elapsed++
    }

    Write-Host @"

  Backend (watch): http://localhost:5280
  Frontend (HMR):  http://localhost:5273

"@ -ForegroundColor Green
} else {
    Write-Host "`nAll checks passed." -ForegroundColor Green
}
