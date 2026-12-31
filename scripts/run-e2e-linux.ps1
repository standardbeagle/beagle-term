# The Linux tier of the Playwright suite: the specs whose first line is "// e2e: linux" or
# "// e2e: linux and windows: <why>", on a Linux machine
# (a fleet runner, or a developer's box).
#
#   tman e2e                                  # on Linux run-e2e.ps1 hands over to this script
#   BEAGLE_E2E_SPECS='dock*,split-panes' tman e2e
#   tman e2e1 tests/dock.spec.ts              # named specs (each must be on the linux tier)
#   BEAGLE_E2E_ANY_TIER=1 tman e2e1 tests/x.spec.ts   # a windows-tier spec here anyway (diagnosis)
#
# The other tier (WSL, ConPTY, win32 branches, the local shell) runs only on Windows, where
# `tman e2e` runs every spec. Each spec's first line says why, and tests/playwright/scripts/check-e2e-platforms.mjs
# fails one that does not. Which machine runs what is decided once, by that line, never by the caller's guess.
#
# What it does, in run-e2e.ps1's shape (fixtures once, a fresh backend for every batch of 8, one
# journal), adapted to a SHARED machine rather than a dedicated box:
#   * one E2E stack per instance and machine at a time. Without BEAGLE_E2E_INSTANCE a run takes the first free of `e2e`,
#     `e2e-w1`, `e2e-w2` and `e2e-w3` (the lanes of fixtures/lanes.ts), so runs from separate checkouts go side by side; a
#     named instance is the only one it takes. One run per checkout: its build outputs, Playwright's test-results and
#     .ssh-test-state are the checkout's;
#   * one user of the Docker fixtures per machine: their names and ports are machine-wide. The specs that need them run in
#     batches of their own, first when the fixtures are free, else last, and the fixtures go with the last of those batches;
#   * a lock for each of these, under ~/.local/state/beagle-e2e (the checkout's in test-results/e2e). A run waits at most
#     BEAGLE_E2E_LOCK_WAIT_MIN (30) in all, and says for whom. When the fixtures stay taken, their specs are named as notRun;
#   * free ports for the backend and the frontend, never 5280/5273 (a developer's dev servers);
#   * every app location (data, state, logs, crash, transcripts, plugins, history) under the run's
#     own temp root, removed at the end; BEAGLE_PATHS_FILE names a missing file, as in CI;
#   * builds with build-e2e unless the caller just did (BEAGLE_E2E_PREBUILT=1), then starts that build.
#
# Journal: test-results/e2e/<runId>/ as run-e2e.ps1 writes it (run.json with platform=linux,
# batches.jsonl, a failing batch's playwright report), and failed tests in test-results/e2e/failures.jsonl.
# BEAGLE_E2E_STOP_AFTER_MIN=<n>: the tests end when the run (build included, the wait for the machine not) is this old.
# The specs not run to their end are printed and in run.json as notRun, and such a run is not green: 2, or 1 with a failure.
# run.json has the exit code as `exit`, and `notJudged` when the machine and not the code ended the run (a lock, Docker, a download).
# Exit: 0 green, 1 tests failed, 2 stopped by its infrastructure, refused its settings or had no spec to run (no verdict), 4 build failed.

$ErrorActionPreference = 'Continue'
$repo = Split-Path $PSScriptRoot -Parent
$playwrightDir = Join-Path $repo 'tests/playwright'
$forward = @($args)
$runId = Get-Date -Format 'yyyyMMdd-HHmmss'
$began = Get-Date
function Say([string]$m, [string]$c = 'Gray') { Write-Host "[e2e] $m" -ForegroundColor $c }

. (Join-Path $PSScriptRoot 'e2e-platforms.ps1')

# ── Which specs ──────────────────────────────────────────────────────────────────────────
$all = @(Get-ChildItem (Join-Path $playwrightDir 'tests') -Filter '*.spec.ts' | Sort-Object Name | ForEach-Object Name)
$named = @($forward | Where-Object { $_ -match '\.spec\.ts$' } | ForEach-Object { Split-Path $_ -Leaf })
$extra = @($forward | Where-Object { $_ -notmatch '\.spec\.ts$' })   # --grep and the like, passed on
$selected = if ($named) { $named } else { Select-E2eSpecs $all $env:BEAGLE_E2E_SPECS }
# No verdict without a test: whoever asked for one would take 0 for its result.
function Stop-WithoutATest([string]$why) { Say "NO TEST RAN: $why" Red; exit 2 }
$unknown = @($selected | Where-Object { $_ -notin $all })
if ($unknown) { Stop-WithoutATest "there is no such spec in tests/playwright/tests: $($unknown -join ' ')" }
if (-not $selected) { Stop-WithoutATest "BEAGLE_E2E_SPECS='$($env:BEAGLE_E2E_SPECS)' matches no spec" }
$platforms = Read-E2ePlatforms $playwrightDir
$windowsOnly = @($selected | Where-Object { -not (Test-E2eTier $platforms $_ 'linux') })
# @(...) around the whole `if`: an `if` unrolls what it returns, so one selected spec was a string, and the batch's
# $specs[0] its first letter - playwright then ran every spec starting with it.
$specs = @(if ($env:BEAGLE_E2E_ANY_TIER -eq '1') { $selected } else { $selected | Where-Object { $_ -notin $windowsOnly } })
if ($windowsOnly -and $env:BEAGLE_E2E_ANY_TIER -ne '1') {
    Say "$($windowsOnly.Count) selected spec(s) run only on Windows and are left out here: $($windowsOnly -join ' ')" Yellow
}
if (-not $specs) { Stop-WithoutATest 'every selected spec runs only on Windows. Run it there, or here for a diagnosis with BEAGLE_E2E_ANY_TIER=1' }
# This script starts one stack on free ports. With more workers fixtures/lanes.ts sends each one to the ports of a
# Windows lane (5273 and up), where nothing of this run listens: every spec would fail with a refused connection.
if ("$env:BEAGLE_E2E_WORKERS".Trim() -notin '', '1') {
    Say "BEAGLE_E2E_WORKERS='$($env:BEAGLE_E2E_WORKERS)' does not work on Linux, where a run has one app stack. Unset it (scripts/run-e2e.ps1 has the lanes, on Windows)." Red
    exit 2
}
$instances = @(if ($env:BEAGLE_E2E_INSTANCE) { $env:BEAGLE_E2E_INSTANCE } else { 'e2e', 'e2e-w1', 'e2e-w2', 'e2e-w3' })
# BeagleTermPaths.IsTestInstance: on any other name the reset between two tests leaves terminals running, and a later test finds them.
if ($instances -cnotmatch '^(e2e|ci|e2e-w[0-9]+)$') {
    Say "BEAGLE_E2E_INSTANCE='$instances' is no test instance. Use e2e, ci or a lane (e2e-w<number>)." Red
    exit 2
}

# ── The journal ──────────────────────────────────────────────────────────────────────────
$e2eRoot = Join-Path $repo 'test-results/e2e'
New-Item -ItemType Directory -Force -Path $e2eRoot | Out-Null
# A run is named by its second. mkdir, because it fails on a folder that is there: that one is another run's journal.
while ($true) {
    $runDir = Join-Path $e2eRoot $runId
    & mkdir $runDir 2>$null
    if ($LASTEXITCODE -eq 0) { break }
    if (-not (Test-Path $runDir)) { Say "cannot make the journal folder $runDir" Red; exit 2 }
    Start-Sleep -Seconds 1
    $runId = Get-Date -Format 'yyyyMMdd-HHmmss'
}
$run = [ordered]@{ runId = $runId; platform = 'linux'; host = [Environment]::MachineName; instance = $null; state = 'running'; reason = $null
                   pid = $PID; startedAt = $began.ToString('o'); endedAt = $null
                   commit = (& git -C $repo rev-parse --short HEAD 2>$null); dirty = [bool](& git -C $repo status --porcelain 2>$null)
                   batchSize = $null; specs = $specs; leftOut = $windowsOnly; fixtures = $null; ports = $null
                   buildMinutes = $null; setupMinutes = $null; waitMinutes = $null; notRun = @()
                   notJudged = $false; exit = $null }
function Write-Run { $run | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $runDir 'run.json') }
Write-Run

# ── One run per checkout, one E2E stack per instance, one user of the fixtures ───────────
$stateDir = Join-Path $HOME '.local/state/beagle-e2e'
New-Item -ItemType Directory -Force -Path $stateDir | Out-Null
$lockWaitMin = if ($env:BEAGLE_E2E_LOCK_WAIT_MIN) { [int]$env:BEAGLE_E2E_LOCK_WAIT_MIN } else { 30 }
$checkoutLock = Join-Path $e2eRoot 'checkout.lock'
$fixturesLock = Join-Path $stateDir 'linux-fixtures.lock'
$script:locks = @{}
$script:waited = [TimeSpan]::Zero   # for all locks together: a caller plans with one wait
# Takes the first free one of the locks and returns its path; nothing when all are taken.
function Enter-FreeLock([string[]]$Paths) {
    foreach ($path in $Paths) {
        try { $script:locks[$path] = [IO.File]::Open($path, 'OpenOrCreate', 'ReadWrite', 'None') } catch { continue }
        "pid $PID run $runId in $repo since $((Get-Date).ToString('s'))" | Set-Content "$path.owner"
        return $path
    }
}
function Get-LockOwners([string[]]$Paths) { @($Paths | ForEach-Object { Get-Content "$_.owner" -ErrorAction SilentlyContinue }) -join '; ' }
# The same, and waits for one. Not in time: returns nothing, and $run.reason says who has them.
function Wait-Lock([string[]]$Paths, [string]$What) {
    $since = Get-Date
    $before = $script:waited
    $said = $null
    while (-not ($got = Enter-FreeLock $Paths)) {
        $script:waited = $before + ((Get-Date) - $since)
        $owner = Get-LockOwners $Paths
        if ($script:waited.TotalMinutes -ge $lockWaitMin) { $run.reason = "another E2E $What still holds this machine after $lockWaitMin min ($owner)"; Say $run.reason Red; return }
        if ($owner -ne $said) { Say "another E2E $What runs on this machine ($owner); waiting" Yellow; $said = $owner }
        Start-Sleep -Seconds ([math]::Max(1, [math]::Min(5, $lockWaitMin * 60 - $script:waited.TotalSeconds)))
    }
    $script:waited = $before + ((Get-Date) - $since)
    $got
}
function Exit-Lock([string]$Path) {
    if (-not $script:locks[$Path]) { return }
    Remove-Item "$Path.owner" -ErrorAction SilentlyContinue
    $script:locks[$Path].Dispose()
    $script:locks.Remove($Path)
}
function Exit-Locks { foreach ($path in @($script:locks.Keys)) { Exit-Lock $path } }
$stackLocks = [ordered]@{}
foreach ($i in $instances) { $stackLocks[(Join-Path $stateDir $(if ($i -eq 'e2e') { 'linux-stack.lock' } else { "linux-stack-$i.lock" }))] = $i }
$stackLock = if (Wait-Lock $checkoutLock 'run in this checkout') { Wait-Lock @($stackLocks.Keys) 'stack' }
$run.waitMinutes = [math]::Round($script:waited.TotalMinutes, 1)
if (-not $stackLock) {
    $run.state = 'aborted'; $run.notJudged = $true; $run.exit = 2; $run.endedAt = (Get-Date).ToString('o')
    Write-Run
    Say "RUN STOPPED: $($run.reason); journal $runDir" Red
    Exit-Locks
    exit 2
}
$instance = $stackLocks[$stackLock]
$env:BEAGLE_E2E_INSTANCE = $instance   # Playwright, the SSH fixtures' setup and the stand-ins' state go by it
$run.instance = $instance
$fixtureSpecs = @($specs | Where-Object { Test-E2eUsesFixtures (Join-Path $playwrightDir "tests/$_") })
$worksSince = Get-Date

# ── The run's own everything ─────────────────────────────────────────────────────────────
$tmpBase = if ($env:TMPDIR) { $env:TMPDIR } else { [IO.Path]::GetTempPath() }
$root = Join-Path $tmpBase "bt-$instance-$runId"   # the instance too: another checkout's run can have started in the same second
New-Item -ItemType Directory -Force -Path $root | Out-Null
$dirs = [ordered]@{ BEAGLE_DATA_DIR = 'data'; BEAGLE_STATE_DIR = 'state'; BEAGLE_LOG_DIR = 'logs'; BEAGLE_CRASH_DIR = 'crash'
                    BEAGLE_TRANSCRIPT_DIR = 'transcripts'; BEAGLE_PLUGINS_DIR = 'plugins'; BEAGLE_SCREENS_DIR = 'screens' }
foreach ($k in $dirs.Keys) { $p = Join-Path $root $dirs[$k]; New-Item -ItemType Directory -Force -Path $p | Out-Null; Set-Item "Env:$k" $p }
$env:BEAGLE_HISTORY_FILE = Join-Path $root 'history.txt'
$env:BEAGLE_DEBUG_LOG_DIR = Join-Path $root 'logs'   # the GUI backend's debug log
$env:BEAGLE_PATHS_FILE = Join-Path $root 'paths.conf.absent'
$env:BEAGLE_E2E_TEMP_ROOT = Join-Path $root 'specs'
New-Item -ItemType Directory -Force -Path $env:BEAGLE_E2E_TEMP_ROOT | Out-Null

function Get-FreePort {
    $l = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0); $l.Start()
    try { $l.LocalEndpoint.Port } finally { $l.Stop() }
}
$backendPort = Get-FreePort
do { $frontendPort = Get-FreePort } while ($frontendPort -eq $backendPort)
$env:BACKEND_PORT = "$backendPort"
$env:BASE_URL = "http://127.0.0.1:$frontendPort"
$env:BEAGLE_FRONTEND_PORT = "$frontendPort"
$env:BEAGLE_SKIP_SESSION_SERVER_BUILD = 'true'
# The specs gate on these to know the mocks are wired (run-e2e.ps1 sets the same).
$env:BEAGLE_CLAUDE_PATH = "node $([IO.Path]::GetFullPath((Join-Path $playwrightDir 'fixtures/mock-claude.js')))"
# Claude's own folder is the run's too: the daemon lists the conversations kept there, and must not list this user's. A project
# with a `.mock-claude-keeps` file has the mock keep its conversations in it (claude-resume-list.spec.ts).
$env:CLAUDE_CONFIG_DIR = Join-Path $root 'claude'
New-Item -ItemType Directory -Force -Path $env:CLAUDE_CONFIG_DIR | Out-Null
# As somebody who has used Claude here left it: its first page is done and the projects the specs make under the home folder
# are trusted. Without that the daemon rightly starts no agent in a project's own folder (ClaudeAccountSetup).
$trusted = @{ hasCompletedOnboarding = $true; projects = @{ $HOME = @{ hasTrustDialogAccepted = $true } } }
$trusted | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $env:CLAUDE_CONFIG_DIR '.claude.json')
$env:BEAGLE_ACP_COMMAND = "node $([IO.Path]::GetFullPath((Join-Path $repo 'tests/BeagleTerm.Tests/Fixtures/mock-acp.js')))"
$env:BEAGLE_E2E_AGENT_SHIMS = Join-Path $playwrightDir 'fixtures/agent-shims'

$run.ports = "$backendPort/$frontendPort"
Write-Run

# ── Processes this run starts, each the leader of its own process group ──────────────────
$script:children = @{}
function Start-Group([string]$Name, [string]$Log, [string[]]$Argv) {
    $p = Start-Process setsid -ArgumentList $Argv -PassThru -RedirectStandardOutput $Log -RedirectStandardError "$Log.err" -WorkingDirectory $repo
    $script:children[$Name] = $p
    $p
}
function Stop-Group([string]$Name) {
    $p = $script:children[$Name]
    if (-not $p) { return }
    & kill -TERM -- "-$($p.Id)" 2>$null
    if (-not $p.WaitForExit(15000)) { & kill -KILL -- "-$($p.Id)" 2>$null }
    $script:children.Remove($Name)
}
function Test-Url([string]$Url) {
    try { (Invoke-WebRequest $Url -TimeoutSec 5 -UseBasicParsing -ErrorAction Stop).StatusCode -eq 200 } catch { $false }
}
function Wait-Url([string]$Url, [int]$Seconds) {
    $until = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $until) { if (Test-Url $Url) { return $true }; Start-Sleep -Milliseconds 500 }
    $false
}
$daemonDll = Join-Path $repo 'src/BeagleTerm.SessionServer/bin/Debug/net10.0/BeagleTerm.SessionServer.dll'
function Stop-LocalDaemon {
    if (-not (Test-Path $daemonDll)) { return }
    $saved = $env:BEAGLETERM_INSTANCE, $env:UID
    try { $env:BEAGLETERM_INSTANCE = $instance; $env:UID = 'beagle-e2e'; & dotnet $daemonDll --stop-local *> $null }
    finally { $env:BEAGLETERM_INSTANCE, $env:UID = $saved }
}
function Restart-Backend {
    Stop-Group 'backend'
    Stop-LocalDaemon
    $log = Join-Path $root 'backend.log'
    $started = Get-Date
    [void](Start-Group 'backend' $log @('pwsh', '-NoProfile', '-File', (Join-Path $PSScriptRoot 'start-backend-e2e.ps1'),
        '-Port', "$backendPort", '-Instance', $instance, '-FrontendPort', "$frontendPort", '-NoBuild'))
    if (Wait-Url "http://127.0.0.1:$backendPort/health" 300) {
        Say ("backend (:{0}) healthy after {1:n0}s" -f $backendPort, ((Get-Date) - $started).TotalSeconds) DarkGray; return $true
    }
    Say "backend (:$backendPort) did not come up in 5 min; last lines of $log :" Red
    Get-Content $log, "$log.err" -Tail 20 -ErrorAction SilentlyContinue | ForEach-Object { "    $_" }
    $false
}

# ── Fixtures, for the batches whose specs drive them ─────────────────────────────────────
$script:fixturesUp = $false
# With the lock held. Whether they are up; if not, $run.reason says why.
function Start-Fixtures {
    & docker info *> $null
    if ($LASTEXITCODE -ne 0) { $run.reason = "docker does not answer, and $($fixtureSpecs.Count) selected spec(s) need its fixtures"; Say $run.reason Red; return $false }
    $script:fixturesUp = $true   # from the first on: a setup that fails half way leaves containers too
    New-Item -ItemType File -Force -Path (Join-Path $runDir 'fixtures-up') | Out-Null   # for whoever cleans up after a killed run
    foreach ($f in 'ssh', 'docker') {
        Say "setting up the $f fixture (once for this run)" Cyan
        & bash (Join-Path $playwrightDir "fixtures/$f/setup.sh") 2>&1 | Select-Object -Last 4 | ForEach-Object { Write-Host "    $_" }
        if ($LASTEXITCODE -ne 0) { $run.reason = "$f fixture setup failed (exit $LASTEXITCODE)"; Say $run.reason Red; return $false }
    }
    $run.fixtures = 'up'
    $true
}
# The containers first, then the lock: the next run must not find them. The backend before both, or it reconnects to them.
function Stop-Fixtures {
    if ($script:fixturesUp) {
        Stop-Group 'backend'
        Stop-LocalDaemon
        foreach ($f in 'ssh', 'docker') { & bash (Join-Path $playwrightDir "fixtures/$f/teardown.sh") *> $null }
        Remove-Item (Join-Path $runDir 'fixtures-up') -ErrorAction SilentlyContinue
        $script:fixturesUp = $false
    }
    Exit-Lock $fixturesLock
}
# Spec files in batches of $Size, each knowing whether it needs the fixtures.
function Split-Batches([string[]]$Specs, [int]$Size, [bool]$Fixtures) {
    for ($i = 0; $i -lt $Specs.Count; $i += $Size) {
        [pscustomobject]@{ specs = @($Specs[$i..([Math]::Min($i + $Size, $Specs.Count) - 1)]); fixtures = $Fixtures }
    }
}

# The run, start to verdict, into $script:result; every way out goes through the `finally` below.
function Invoke-Run {
    # ── Build ────────────────────────────────────────────────────────────────────────────
    if ($env:BEAGLE_E2E_PREBUILT -ne '1') {
        $b = Get-Date
        $env:BEAGLE_E2E_SPECS = ($specs -join ',')
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'build-e2e.ps1')
        $code = $LASTEXITCODE
        $run.buildMinutes = [math]::Round(((Get-Date) - $b).TotalMinutes, 1)
        if ($code -ne 0) { $run.state = 'build failed'; Say "build failed (exit $code)" Red; $script:result = 4; return }
    }
    $setupBegan = Get-Date
    foreach ($dir in 'src/BeagleTerm.Frontend', 'tests/playwright') {
        # Every run, not only a fresh checkout: a reused worktree's node_modules can be an older lockfile's (a
        # no-op in seconds when it is current). --ignore-scripts: tests/playwright's install script downloads
        # browsers with no bound; that is the step below, bounded.
        & pnpm --dir (Join-Path $repo $dir) install --frozen-lockfile --ignore-scripts 2>&1 | Select-Object -Last 1 |
            ForEach-Object { Say "$dir`: $_" DarkGray }
        if ($LASTEXITCODE -ne 0) { $run.reason = "pnpm install in $dir failed (exit $LASTEXITCODE)"; Say $run.reason Red; $script:result = 2; return }
    }
    # The browser this Playwright version drives, once per machine (~/.cache/ms-playwright is shared). Bounded:
    # a download that stalled on a Linux runner (2026-12-13, no byte for 20 min, one socket open) held its booking for
    # nothing. A miss here stops the run (2) and says so; nothing is retried behind the caller's back.
    $pwCli = Join-Path $playwrightDir 'node_modules/@playwright/test/cli.js'
    $browserMin = if ($env:BEAGLE_E2E_BROWSER_INSTALL_MIN) { [int]$env:BEAGLE_E2E_BROWSER_INSTALL_MIN } else { 5 }
    $dlLog = Join-Path $root 'browser-install.log'
    $dl = Start-Process node -ArgumentList @($pwCli, 'install', 'chromium-headless-shell') -PassThru -NoNewWindow `
        -RedirectStandardOutput $dlLog -RedirectStandardError "$dlLog.err"
    if (-not $dl.WaitForExit($browserMin * 60000)) {
        & pkill -KILL -P $dl.Id 2>$null; & kill -KILL $dl.Id 2>$null   # its downloader is a child process
        $run.reason = "the Playwright browser download did not finish in $browserMin min (BEAGLE_E2E_BROWSER_INSTALL_MIN)"
        Say $run.reason Red; $run.notJudged = $true; $script:result = 2; return
    }
    if ($dl.ExitCode -ne 0) {
        # Both: Playwright writes "Failed to install browsers" and its cause to standard output, not to standard error.
        Get-Content $dlLog, "$dlLog.err" -Tail 20 -ErrorAction SilentlyContinue | ForEach-Object { "    $_" }
        $run.reason = "playwright install chromium-headless-shell failed (exit $($dl.ExitCode))"
        Say $run.reason Red; $run.notJudged = $true; $script:result = 2; return
    }

    $env:BEAGLE_SKIP_FIXTURE_SETUP = 'true'   # Start-Fixtures does it, once
    $run.fixtures = if ($fixtureSpecs) { 'not up' } else { 'not needed' }

    # ── Frontend, for the whole run ─────────────────────────────────────────────────────
    [void](Start-Group 'frontend' (Join-Path $root 'frontend.log') @('pnpm', '--dir', 'src/BeagleTerm.Frontend', 'dev', '--host', '127.0.0.1',
        '--port', "$frontendPort", '--strictPort'))
    if (-not (Wait-Url "http://127.0.0.1:$frontendPort/" 120)) { $run.reason = "frontend (:$frontendPort) did not come up in 2 min"; Say $run.reason Red; $script:result = 2; return }
    $run.setupMinutes = [math]::Round(((Get-Date) - $setupBegan).TotalMinutes, 1)

    # This run's Vite is always a fresh one, and its first page load transforms the whole app: on a busy
    # runner longer than a spec waits for a page. global-setup.ts loads it once, on its own budget.
    $env:BEAGLE_E2E_COLD_FRONTEND = '1'

    # ── Batches ─────────────────────────────────────────────────────────────────────────
    $batchSize = if ($env:BEAGLE_E2E_BATCH) { [int]$env:BEAGLE_E2E_BATCH } else { 8 }
    $run.batchSize = $batchSize
    $batches = @(Split-Batches @($specs | Where-Object { $_ -notin $fixtureSpecs }) $batchSize $false)
    if ($fixtureSpecs) {
        $needing = @(Split-Batches $fixtureSpecs $batchSize $true)
        # Free: first, so that a run beside this one can have them after. Taken: last, when they may be free.
        if (Enter-FreeLock $fixturesLock) { $batches = $needing + $batches }
        else {
            $batches += $needing
            Say "another E2E run has the Docker fixtures ($(Get-LockOwners $fixturesLock)); the $($fixtureSpecs.Count) spec(s) that need them run last" Yellow
        }
    }
    $total = $batches.Count
    Say "run $runId on $([Environment]::MachineName): $($specs.Count) spec file(s), $total batch(es) of $batchSize, instance $instance, backend :$backendPort frontend :$frontendPort; journal $runDir" Cyan
    Write-Run
    $sum = @{ passed = 0; failed = 0; skipped = 0 }; $failedBatches = 0; $late = @(); $fixturesTaken = $null
    Set-Location $playwrightDir
    $stopAfter = if ($env:BEAGLE_E2E_STOP_AFTER_MIN) { [double]$env:BEAGLE_E2E_STOP_AFTER_MIN } else { 0 }
    for ($n = 1; $n -le $total; $n++) {
        # Under a minute is no time for a batch: its backend has to start first.
        $leftSeconds = if ($stopAfter) { [int]($stopAfter * 60 - ((Get-Date) - $worksSince).TotalSeconds) } else { 0 }
        if ($stopAfter -and $leftSeconds -lt 60) { $late = @($batches[($n - 1)..($total - 1)].specs); break }
        if (-not $batches[$n - 1].fixtures) { Stop-Fixtures }
        elseif (-not $script:fixturesUp) {
            Stop-Group 'backend'   # not up while the fixtures are waited for and set up: it would connect to hosts that restart
            Stop-LocalDaemon
            $waitedBefore = $script:waited
            $got = $script:locks[$fixturesLock] -or (Wait-Lock $fixturesLock 'run with the Docker fixtures')
            $worksSince += $script:waited - $waitedBefore
            $run.waitMinutes = [math]::Round($script:waited.TotalMinutes, 1)
            if (-not $got) {
                # Only specs that need the fixtures are left: they are the last batches when the lock was not free at once.
                $untried = @($batches[($n - 1)..($total - 1)].specs)
                $fixturesTaken = "$($run.reason); not run: $($untried -join ' ')"
                $run.reason = $null
                $run.notRun = $untried
                if ($n -eq 1) { $run.reason = $fixturesTaken; $run.notJudged = $true; $script:result = 2; return }
                break
            }
            if (-not (Start-Fixtures)) {
                $run.notRun = @($batches[($n - 1)..($total - 1)].specs)
                # A failure in an earlier batch is a verdict all the same.
                $run.notJudged = -not $failedBatches; $script:result = if ($failedBatches) { 1 } else { 2 }; return
            }
        }
        $batch = @($batches[$n - 1].specs | ForEach-Object { "tests/$_" })
        if (-not (Restart-Backend)) { $run.reason = "the backend did not come up before batch $n"; $script:result = 2; return }
        Say "batch $n/$total`: $($batch -join ' ')" Cyan
        $json = Join-Path $runDir "batch-$n.json"
        $env:PLAYWRIGHT_JSON_OUTPUT_NAME = $json
        $b = Get-Date
        $limit = @(if ($stopAfter) { "--global-timeout=$([Math]::Max(1, [int]($stopAfter * 60 - ((Get-Date) - $worksSince).TotalSeconds)) * 1000)" })
        # A failure keeps its trace, as in run-e2e.ps1.
        & pnpm exec playwright test '--reporter=./fixtures/agent-refusals-reporter.ts,list,json' '--trace=retain-on-failure' @limit @batch @extra
        $code = $LASTEXITCODE
        Remove-Item Env:BEAGLE_E2E_COLD_FRONTEND -ErrorAction SilentlyContinue # warm from here on
        $record = [ordered]@{ batch = $n; specs = $batch; exitCode = $code; minutes = [math]::Round(((Get-Date) - $b).TotalMinutes, 1)
                              passed = $null; failed = $null; skipped = $null; failures = @(); seconds = $null; endedAt = (Get-Date).ToString('o') }
        if (Test-Path $json) {
            $report = Get-Content $json -Raw | ConvertFrom-Json
            $record.passed = $report.stats.expected; $record.failed = $report.stats.unexpected; $record.skipped = $report.stats.skipped
            foreach ($k in 'passed', 'failed', 'skipped') { $sum[$k] += [int]$record[$k] }
            $record.failures = @(Get-E2eFailures $report)
            $record.seconds = Get-E2eSpecSeconds $report
            foreach ($f in $record.failures) {
                [ordered]@{ runId = $runId; platform = 'linux'; commit = $run.commit; dirty = $run.dirty; batch = $n; at = $record.endedAt
                            file = $f.file; title = $f.title; durationMs = $f.durationMs; error = $f.error } |
                    ConvertTo-Json -Compress | Add-Content (Join-Path $e2eRoot 'failures.jsonl')
            }
            if ($code -eq 0) { Remove-Item $json -ErrorAction SilentlyContinue }
            else {
                # The next playwright process empties its output directory: traces and page snapshots move out first.
                try { Save-E2eArtifacts (Join-Path $playwrightDir 'test-results') $runDir $n | ForEach-Object { Say $_ DarkGray } }
                catch { Say "could not keep batch $n's failure artifacts: $($_.Exception.Message)" DarkGray }
            }
        } else { $run.reason = "playwright exited $code in batch $n without writing a report"; $script:result = 2; return }
        ([pscustomobject]$record) | ConvertTo-Json -Compress -Depth 5 | Add-Content (Join-Path $runDir 'batches.jsonl')
        # Cut off by the limit: what it had not run counts as skipped in the report, and the exit code is 1 without a failure.
        $cutOff = $stopAfter -and $code -ne 0 -and ((Get-Date) - $worksSince).TotalMinutes -ge $stopAfter
        if ($code -ne 0 -and -not ($cutOff -and [int]$record.failed -eq 0)) { $failedBatches++ }
        Say "batch $n/$total exit $code in $($record.minutes) min: passed $($record.passed) failed $($record.failed) skipped $($record.skipped)" $(if ($code -eq 0) { 'Green' } else { 'Red' })
        foreach ($f in $record.failures) { Write-Host "  x batch ${n}: $($f.file) > $($f.title)" -ForegroundColor Red }
        if ($cutOff) { $late = @($batches[($n - 1)..($total - 1)].specs); break }
    }
    $run.notRun = @($run.notRun) + $late
    if ($run.notRun) {
        $run.reason = @(if ($late) { "out of time after $stopAfter min; not run, or not to the end: $($late -join ' ')" }; $fixturesTaken) -ne $null -join '. '
        Say $run.reason Yellow
    }
    $run.state = 'done'
    $code = if ($failedBatches) { 1 } elseif ($run.notRun) { 2 } else { 0 }
    Say "run $runId finished: passed $($sum.passed) failed $($sum.failed) skipped $($sum.skipped) across $total batches$(if ($run.notRun) { ", $($run.notRun.Count) spec(s) not run" })" $(if ($code) { 'Red' } else { 'Green' })
    if ($run.fixtures -ne 'up' -and $run.fixtures -ne 'not needed') { Say "FIXTURES $($run.fixtures)" Yellow }
    $script:result = $code
}

$script:result = 2
try {
    # Out-Host streams each line as it comes: the hub follows "[e2e] batch n/N exit" live.
    Invoke-Run | Out-Host
} catch {
    $run.reason = "the script failed: $($_.Exception.Message)"
} finally {
    Set-Location $repo
    Stop-Group 'backend'
    Stop-LocalDaemon
    Stop-Group 'frontend'
    Stop-Fixtures
    if ($run.state -eq 'running') { $run.state = 'aborted' }
    if ($run.state -eq 'aborted') { Say "RUN STOPPED: $($run.reason)" Red }
    $run.endedAt = (Get-Date).ToString('o')
    $run.exit = $script:result
    Write-Run
    # The run's own logs (backend, frontend, the GUI's debug log and the local daemon's) are kept with the journal
    # when the run did not pass: the temp root goes, and a failure is read from these.
    if ($script:result -ne 0) {
        $keep = Join-Path $runDir 'logs'
        New-Item -ItemType Directory -Force -Path $keep | Out-Null
        Get-ChildItem $root -File -Filter '*.log*' -ErrorAction SilentlyContinue | Copy-Item -Destination $keep -ErrorAction SilentlyContinue
        foreach ($d in 'logs', 'data', 'state') {
            Get-ChildItem (Join-Path $root $d) -Recurse -File -Include '*.log' -ErrorAction SilentlyContinue |
                Copy-Item -Destination $keep -ErrorAction SilentlyContinue
        }
    }
    # What still runs from the temp root, whose name only this run has: the PTY host outlives its daemon by a minute.
    & pkill -TERM -f -- "$root/"
    for ($i = 0; $i -lt 20 -and (& pgrep -f -- "$root/"); $i++) { Start-Sleep -Milliseconds 250 }
    & pkill -KILL -f -- "$root/"
    Remove-Item -Recurse -Force $root -ErrorAction SilentlyContinue
    Exit-Locks
}
exit $script:result
