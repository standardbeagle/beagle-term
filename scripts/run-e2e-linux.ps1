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
#   * one E2E stack per machine at a time (a lock under ~/.local/state/beagle-e2e): the instance's
#     local daemon socket and the Docker fixtures' names and ports are machine-wide. A second run
#     waits for the first (BEAGLE_E2E_LOCK_WAIT_MIN, 30) and says whose it is;
#   * free ports for the backend and the frontend, never 5280/5273 (a developer's dev servers);
#   * every app location (data, state, logs, crash, transcripts, plugins, history) under the run's
#     own temp root, removed at the end; BEAGLE_PATHS_FILE names a missing file, as in CI;
#   * builds with build-e2e unless the caller just did (BEAGLE_E2E_PREBUILT=1), then starts that build.
#
# Journal: test-results/e2e/<runId>/ as run-e2e.ps1 writes it (run.json with platform=linux,
# batches.jsonl, a failing batch's playwright report), and failed tests in test-results/e2e/failures.jsonl.
# BEAGLE_E2E_STOP_AFTER_MIN=<n>: the tests end when the run (build included, the wait for the machine not) is this old.
# The specs not run to their end are printed and in run.json as notRun, and such a run is not green: 2, or 1 with a failure.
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

# ── One E2E stack per machine ────────────────────────────────────────────────────────────
$stateDir = Join-Path $HOME '.local/state/beagle-e2e'
New-Item -ItemType Directory -Force -Path $stateDir | Out-Null
$lockPath = Join-Path $stateDir 'linux-stack.lock'
$lockWaitMin = if ($env:BEAGLE_E2E_LOCK_WAIT_MIN) { [int]$env:BEAGLE_E2E_LOCK_WAIT_MIN } else { 30 }
$lockDeadline = (Get-Date).AddMinutes($lockWaitMin)
$lock = $null
while (-not $lock) {
    try { $lock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None') }
    catch {
        if ((Get-Date) -gt $lockDeadline) { Say "another E2E stack still holds this machine after $lockWaitMin min ($(Get-Content "$lockPath.owner" -ErrorAction SilentlyContinue))" Red; exit 2 }
        Say "another E2E stack runs on this machine ($(Get-Content "$lockPath.owner" -ErrorAction SilentlyContinue)); waiting" Yellow
        Start-Sleep -Seconds 20
    }
}
$worksSince = Get-Date
"pid $PID run $runId in $repo since $((Get-Date).ToString('s'))" | Set-Content "$lockPath.owner"

# ── The run's own everything ─────────────────────────────────────────────────────────────
$tmpBase = if ($env:TMPDIR) { $env:TMPDIR } else { [IO.Path]::GetTempPath() }
$root = Join-Path $tmpBase "bt-e2e-$runId"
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
$env:BEAGLE_ACP_COMMAND = "node $([IO.Path]::GetFullPath((Join-Path $repo 'tests/BeagleTerm.Tests/Fixtures/mock-acp.js')))"
$env:BEAGLE_E2E_AGENT_SHIMS = Join-Path $playwrightDir 'fixtures/agent-shims'

$e2eRoot = Join-Path $repo 'test-results/e2e'
$runDir = Join-Path $e2eRoot $runId
New-Item -ItemType Directory -Force -Path $runDir | Out-Null
$run = [ordered]@{ runId = $runId; platform = 'linux'; host = [Environment]::MachineName; state = 'running'; reason = $null
                   pid = $PID; startedAt = $began.ToString('o'); endedAt = $null
                   commit = (& git -C $repo rev-parse --short HEAD 2>$null); dirty = [bool](& git -C $repo status --porcelain 2>$null)
                   batchSize = $null; specs = $specs; leftOut = $windowsOnly; fixtures = $null; ports = "$backendPort/$frontendPort"
                   buildMinutes = $null; setupMinutes = $null; waitMinutes = [math]::Round(((Get-Date) - $began).TotalMinutes, 1); notRun = @() }
function Write-Run { $run | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $runDir 'run.json') }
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
    try { $env:BEAGLETERM_INSTANCE = 'e2e'; $env:UID = 'beagle-e2e'; & dotnet $daemonDll --stop-local *> $null }
    finally { $env:BEAGLETERM_INSTANCE, $env:UID = $saved }
}
function Restart-Backend {
    Stop-Group 'backend'
    Stop-LocalDaemon
    $log = Join-Path $root 'backend.log'
    $started = Get-Date
    [void](Start-Group 'backend' $log @('pwsh', '-NoProfile', '-File', (Join-Path $PSScriptRoot 'start-backend-e2e.ps1'),
        '-Port', "$backendPort", '-FrontendPort', "$frontendPort", '-NoBuild'))
    if (Wait-Url "http://127.0.0.1:$backendPort/health" 300) {
        Say ("backend (:{0}) healthy after {1:n0}s" -f $backendPort, ((Get-Date) - $started).TotalSeconds) DarkGray; return $true
    }
    Say "backend (:$backendPort) did not come up in 5 min; last lines of $log :" Red
    Get-Content $log, "$log.err" -Tail 20 -ErrorAction SilentlyContinue | ForEach-Object { "    $_" }
    $false
}

$script:fixturesUp = $false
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
        Say $run.reason Red; $script:result = 2; return
    }
    if ($dl.ExitCode -ne 0) {
        # Both: Playwright writes "Failed to install browsers" and its cause to standard output, not to standard error.
        Get-Content $dlLog, "$dlLog.err" -Tail 20 -ErrorAction SilentlyContinue | ForEach-Object { "    $_" }
        $run.reason = "playwright install chromium-headless-shell failed (exit $($dl.ExitCode))"
        Say $run.reason Red; $script:result = 2; return
    }

    # ── Fixtures, once, when a selected spec drives them ──────────────────────────────────
    $fixtureSpecs = @($specs | Where-Object { Test-E2eUsesFixtures (Join-Path $playwrightDir "tests/$_") })
    $env:BEAGLE_SKIP_FIXTURE_SETUP = 'true'
    if ($fixtureSpecs) {
        & docker info *> $null
        if ($LASTEXITCODE -ne 0) { $run.reason = "docker does not answer, and $($fixtureSpecs.Count) selected spec(s) need its fixtures"; Say $run.reason Red; $script:result = 2; return }
        $script:fixturesUp = $true   # from the first on: a setup that fails half way leaves containers too
        New-Item -ItemType File -Force -Path (Join-Path $runDir 'fixtures-up') | Out-Null   # for whoever cleans up after a killed run
        foreach ($f in 'ssh', 'docker') {
            Say "setting up the $f fixture (once for this run)" Cyan
            & bash (Join-Path $playwrightDir "fixtures/$f/setup.sh") 2>&1 | Select-Object -Last 4 | ForEach-Object { "    $_" }
            if ($LASTEXITCODE -ne 0) { $run.reason = "$f fixture setup failed (exit $LASTEXITCODE)"; Say $run.reason Red; $script:result = 2; return }
        }
        $run.fixtures = 'up'
    } else { $run.fixtures = 'not needed' }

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
    $total = [math]::Ceiling($specs.Count / $batchSize)
    Say "run $runId on $([Environment]::MachineName): $($specs.Count) spec file(s), $total batch(es) of $batchSize, backend :$backendPort frontend :$frontendPort, fixtures $($run.fixtures); journal $runDir" Cyan
    Write-Run
    $sum = @{ passed = 0; failed = 0; skipped = 0 }; $failedBatches = 0
    Set-Location $playwrightDir
    $stopAfter = if ($env:BEAGLE_E2E_STOP_AFTER_MIN) { [double]$env:BEAGLE_E2E_STOP_AFTER_MIN } else { 0 }
    for ($n = 1; $n -le $total; $n++) {
        # Under a minute is no time for a batch: its backend has to start first.
        $leftSeconds = if ($stopAfter) { [int]($stopAfter * 60 - ((Get-Date) - $worksSince).TotalSeconds) } else { 0 }
        if ($stopAfter -and $leftSeconds -lt 60) { $run.notRun = @($specs[(($n - 1) * $batchSize)..($specs.Count - 1)]); break }
        $batch = @($specs[(($n - 1) * $batchSize)..([Math]::Min($n * $batchSize, $specs.Count) - 1)] | ForEach-Object { "tests/$_" })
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
        if ($cutOff) { $run.notRun = @($specs[(($n - 1) * $batchSize)..($specs.Count - 1)]); break }
    }
    if ($run.notRun) {
        $run.reason = "out of time after $stopAfter min; not run, or not to the end: $($run.notRun -join ' ')"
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
} finally {
    Set-Location $repo
    Stop-Group 'backend'
    Stop-LocalDaemon
    Stop-Group 'frontend'
    if ($script:fixturesUp) {
        foreach ($f in 'ssh', 'docker') { & bash (Join-Path $playwrightDir "fixtures/$f/teardown.sh") *> $null }
        Remove-Item (Join-Path $runDir 'fixtures-up') -ErrorAction SilentlyContinue
    }
    if ($run.state -eq 'running') { $run.state = 'aborted' }
    if ($run.state -eq 'aborted') { Say "RUN STOPPED: $($run.reason)" Red }
    $run.endedAt = (Get-Date).ToString('o')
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
    Remove-Item -Recurse -Force $root -ErrorAction SilentlyContinue
    Remove-Item "$lockPath.owner" -ErrorAction SilentlyContinue
    if ($lock) { $lock.Dispose() }
}
exit $script:result
