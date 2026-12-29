# Playwright E2E against the ALREADY-RUNNING dev servers.
#
# Usage (prefer via tman, which also sweeps orphaned daemons):
#   tman e2e                                  # full suite, supervised and journaled
#   tman e2e resume                           # carry on the last unfinished full run
#   tman e2e status                           # what the last full run did, batch by batch
#   tman e2e detach [resume]                  # start the full run detached and return at once
#   BEAGLE_E2E_SHARD=1/2 tman e2e             # this box's half of a split run (Select-Shard)
#   pwsh scripts/run-e2e.ps1 shard-plan 2     # print the split, run nothing
#   BEAGLE_E2E_WORKERS=3 tman e2e             # three app stacks, one playwright worker each (Lanes)
#   tman e2e1 tests/pty.spec.ts               # one spec
#   tman e2e1 --grep "keeps its cwd"          # filtered
#
# Anything that is not one of the leading words above is forwarded verbatim to
# `playwright test`.
#
# BEAGLE_SKIP_SESSION_SERVER_BUILD bypasses the pre-existing global-setup NU1403 —
# the backend is already built from current source. BASE_URL pins IPv4 so `localhost`
# does not resolve to ::1 (Vite binds IPv6 too, and the mismatch shows up as a
# connection refused that looks like a dead frontend).
#
# No param() block on purpose: with `-File`, PowerShell would try to bind leading
# `--flag` arguments as parameter names ("A positional parameter cannot be found..."),
# which breaks forwarding things like `--grep "..."`. With no param block every
# argument lands in $args untouched.

# Off Windows, the specs that can run here are the linux tier (a spec's first line, "// e2e: linux"), and
# scripts/run-e2e-linux.ps1 runs them on a stack of its own; this script drives WSL, Docker-in-WSL and the
# Windows process table throughout. Windows runs every spec.
if (-not $IsWindows) {
    & (Join-Path $PSScriptRoot 'run-e2e-linux.ps1') @args
    exit $LASTEXITCODE
}

$env:BEAGLE_SKIP_SESSION_SERVER_BUILD = 'true'
# BEAGLE_FRONTEND_PORT moves this run's frontend off 5273 when another checkout's dev server holds
# it on a shared box (that server is not ours to stop). The `frontend` alias reads the same
# variable, and so does the backend started from here, which then accepts that port's origin.
$frontendPort = if ($env:BEAGLE_FRONTEND_PORT) { [int]$env:BEAGLE_FRONTEND_PORT } else { 5273 }
$env:BASE_URL = "http://127.0.0.1:$frontendPort"

$repo = Split-Path $PSScriptRoot -Parent

# The Docker fixtures belong to this run: labelled tman.run=$TMAN_RUN_ID, removed when it ends (the
# full run's finally below; a targeted run's playwright global teardown), and reaped by tman if it
# is killed first. WSLENV carries the id to every wsl.exe this run and its playwright processes start.
. (Join-Path $PSScriptRoot 'docker-fixtures.ps1')
Enable-TmanRunIdInWsl

# What the specs put in temp goes under one root per run (scripts/run-temp.ps1): created just
# before playwright starts, handed to it as BEAGLE_E2E_TEMP_ROOT (fixtures/temp.ts), and removed in
# a `finally` however the run ends. Roots left by earlier runs that were killed are swept first,
# once their owner is provably gone. TEMP itself is never redirected: bctl and the daemon find
# each other through it.
. (Join-Path $PSScriptRoot 'run-temp.ps1')
. (Join-Path $PSScriptRoot 'e2e-platforms.ps1')
function Enter-RunTemp([string]$RunId) {
    try { [void](Clear-StaleRunTempRoots) } catch { Write-Host "[e2e] run-temp sweep failed: $($_.Exception.Message)" -ForegroundColor Yellow }
    $script:runTemp = New-RunTempRoot $RunId 'e2e'
    if ($script:runTemp) { $env:BEAGLE_E2E_TEMP_ROOT = $script:runTemp }
}
function Exit-RunTemp {
    if ($script:runTemp) { [void](Remove-RunTempRoot $script:runTemp) }
    $script:runTemp = $null
    Remove-Item Env:BEAGLE_E2E_TEMP_ROOT -ErrorAction SilentlyContinue
}

# Leading bare words are this script's own; the first argument that is not one starts what
# playwright gets. They are words rather than switches for the reason given above.
$modes = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$forward = @($args)
while ($forward.Count -gt 0 -and $forward[0] -in @('resume', 'status', 'detach')) {
    [void]$modes.Add([string]$forward[0])
    $forward = @($forward | Select-Object -Skip 1)
}

# The Claude specs gate on BEAGLE_CLAUDE_PATH — it is how they know a deterministic CLI is
# in place rather than a real, possibly unauthenticated, `claude`. The value must match what
# `backend-e2e` was started with; the backend is what actually spawns the mock, this only
# tells the test process that it did. Set it here (not exported by the user) so the specs
# run by default instead of quietly skipping.
if (-not $env:BEAGLE_CLAUDE_PATH) {
    $mock = [IO.Path]::GetFullPath((Join-Path $repo 'tests\playwright\fixtures\mock-claude.js'))
    $env:BEAGLE_CLAUDE_PATH = "node $mock"
}

# Same contract for /acp: the specs gate on BEAGLE_ACP_COMMAND to know a deterministic agent
# is on the other end of the pipe. Must match what `backend-e2e` was started with.
if (-not $env:BEAGLE_ACP_COMMAND) {
    $acpMock = [IO.Path]::GetFullPath((Join-Path $repo 'tests\BeagleTerm.Tests\Fixtures\mock-acp.js'))
    $env:BEAGLE_ACP_COMMAND = "node $acpMock"
}

# ── Which WSL distro the suite drives ────────────────────────────────────────────────────
#
# The dedicated one, whenever scripts/setup-e2e-wsl-distro.ps1 has created it. The specs read
# BEAGLE_E2E_WSL_DISTRO for every probe and every connect, and the tests that kill the
# distro's session daemons (@destructive) run only when it is set — so with the distro in
# place the whole suite runs unattended, and without it those tests skip, visibly, instead of
# taking a developer's live terminals with them. Nothing here makes the backend choose a
# distro: a spec asks for `wsl://<name>` by URI.
# BEAGLE_E2E_WSL_DISTRO=default opts out: the machine's default distro, as before.
$e2eDistroName = 'beagle-e2e'
if ($env:BEAGLE_E2E_WSL_DISTRO -eq 'default') {
    Remove-Item Env:BEAGLE_E2E_WSL_DISTRO
} elseif (-not $env:BEAGLE_E2E_WSL_DISTRO) {
    # wsl.exe prints UTF-16 unless asked not to. Asked only for this one call: left set, it
    # changes the encoding every child process sees, and a consumer decoding the other one
    # reads distro names that match nothing.
    $env:WSL_UTF8 = '1'
    $registered = @(& wsl.exe -l -q 2>$null | ForEach-Object { ($_ -replace "`0", '').Trim() } | Where-Object { $_ })
    Remove-Item Env:WSL_UTF8
    if ($registered -contains $e2eDistroName) { $env:BEAGLE_E2E_WSL_DISTRO = $e2eDistroName }
}
function Write-DistroNotice {
    if ($env:BEAGLE_E2E_WSL_DISTRO) {
        Write-Host "[e2e] WSL specs run against the dedicated distro '$($env:BEAGLE_E2E_WSL_DISTRO)' (daemon-killing tests included)" -ForegroundColor Cyan
    } elseif ($env:BEAGLE_E2E_DESTRUCTIVE -eq '1') {
        Write-Host '[e2e] BEAGLE_E2E_DESTRUCTIVE=1: daemon-killing tests WILL run against the default WSL distro' -ForegroundColor Yellow
    } else {
        Write-Host '[e2e] WSL specs run against the DEFAULT distro; the @destructive (daemon-killing) tests will skip. `tman e2e-distro` creates a dedicated one.' -ForegroundColor Yellow
    }
}

$playwrightDir = Join-Path $repo 'tests\playwright'
# The agent-CLI stand-ins backend-e2e puts first on its PATH (start-backend.ps1 -AcpMock). The specs read the
# same variable to know they are there (acp-builtin-agents.spec.ts skips without it).
$env:BEAGLE_E2E_AGENT_SHIMS = Join-Path $playwrightDir 'fixtures\agent-shims'
$pnpm = (Get-Command pnpm -ErrorAction SilentlyContinue)?.Source
if (-not $pnpm) { $pnpm = 'C:\Program Files\nodejs\pnpm.cmd' }

# ── Health ───────────────────────────────────────────────────────────────────────────────

$backendHealth  = 'http://127.0.0.1:5280/health'
$capacityUrl    = 'http://127.0.0.1:5280/health/session-capacity'
$frontendUrl    = "http://127.0.0.1:$frontendPort/"
$backendCommand = "Start-Process tman -ArgumentList 'run','--name','backend','--replace','--alias','backend-e2e' -WindowStyle Hidden"
$frontendCommand = "Start-Process tman -ArgumentList 'run','--name','frontend','--replace','--alias','frontend' -WindowStyle Hidden"

function Test-Url([string]$Url) {
    try { return (Invoke-WebRequest $Url -TimeoutSec 5 -UseBasicParsing -ErrorAction Stop).StatusCode -eq 200 }
    catch { return $false }
}

# The pid /health names (WebSocketTransport): 0 when nothing answers, -1 when a backend answers
# without one (a build from before it said).
function Get-BackendPid([string]$Url = $backendHealth) {
    try {
        $r = Invoke-WebRequest $Url -TimeoutSec 5 -UseBasicParsing -ErrorAction Stop
        if ($r.StatusCode -ne 200) { return 0 }
        $p = ($r.Content | ConvertFrom-Json -ErrorAction Stop).pid
        if ($p) { return [int]$p } else { return -1 }
    } catch { return 0 }
}

function Get-FreeGb {
    [math]::Round((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB, 1)
}

# How busy the box is, recorded at both ends of every batch. A batch's minutes are only comparable
# across runs and boxes next to this: a box can look slow because its WSL VM runs other work, which
# no booking of the box shows. The WSL load is the whole VM's, whichever distro answers; the end
# sample's 5- and 15-minute averages cover most batches. Windows' CPU is the one-instant reading the
# counter gives. Bounded: a sample that does not answer in 10s is recorded as null, never waited on.
function Get-HostLoad {
    $load = [ordered]@{ wslLoadAvg = $null; wslCores = $null; windowsCpuPct = $null }
    # wsl.exe as a bare process, not Start-Job: a job is a fresh pwsh, which on a box at full
    # load took longer to start than the whole bound. Started first so it runs while the CPU
    # counter (itself a ~1s sample) is read.
    $p = $null; $read = $null
    if (Get-Command wsl.exe -ErrorAction SilentlyContinue) {
        try {
            $psi = [Diagnostics.ProcessStartInfo]::new('wsl.exe', '-e sh -c "cat /proc/loadavg; nproc"')
            $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
            $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
            $p = [Diagnostics.Process]::Start($psi)
            $read = $p.StandardOutput.ReadToEndAsync()
        } catch { $p = $null }
    }
    try {
        $load.windowsCpuPct = [math]::Round((Get-CimInstance Win32_Processor -ErrorAction Stop |
            Measure-Object LoadPercentage -Average).Average, 0)
    } catch { }
    if ($p) {
        try {
            if ($p.WaitForExit(10000) -and $read.Wait(1000)) {
                $out = @($read.Result -split "`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ })
                if ($out.Count -ge 2) {
                    $f = $out[0] -split '\s+'
                    $load.wslLoadAvg = @($f[0..2] | ForEach-Object { [double]::Parse($_, [Globalization.CultureInfo]::InvariantCulture) })
                    $load.wslCores = [int]$out[1]
                }
            } else { try { $p.Kill() } catch { } }
        } catch { } finally { $p.Dispose() }
    }
    return $load
}

function Format-HostLoad($l) {
    $parts = @()
    if ($l.wslLoadAvg) { $parts += "wsl load $($l.wslLoadAvg -join ' ')$(if ($l.wslCores) { " on $($l.wslCores) cores" })" }
    if ($null -ne $l.windowsCpuPct) { $parts += "windows cpu $($l.windowsCpuPct)%" }
    if ($parts) { $parts -join ', ' } else { 'load unknown' }
}

function Get-BackendCapacity {
    try {
        $r = Invoke-WebRequest $capacityUrl -TimeoutSec 5 -UseBasicParsing -ErrorAction Stop
        return ($r.Content | ConvertFrom-Json)
    } catch {
        # A 503 carries the same JSON body and is exactly the 'degraded' case we act on.
        try { return ($_.Exception.Response | ForEach-Object { (New-Object IO.StreamReader($_.GetResponseStream())).ReadToEnd() } | ConvertFrom-Json) }
        catch { return $null }
    }
}

# ── Lanes: one app stack per Playwright worker (BEAGLE_E2E_WORKERS) ─────────────────────
#
# Every spec resets the backend it drives (closeAllSessions, resetAppState), so two workers on ONE
# stack reset each other's sessions — which is why the suite has always run one worker. A lane is a
# whole stack: lane 0 is the one a single-worker run uses (backend-e2e on 5280 as instance `e2e`,
# frontend on 5273); lane N is backend-e2e-wN on 5280+N as instance `e2e-wN` (its own sessions.db,
# local daemon, socket namespace, debug logs, and on every WSL/SSH host its own ~/.beagle-term-e2e-wN,
# socket directory, deploy lock and daemon) plus frontend-wN on 5273+N, a Vite server proxying to
# that backend (vite.config.ts reads BACKEND_PORT; one Vite cannot serve two backends, because the
# page's WebSocket is its own origin's /ws). playwright.config.ts gives worker N lane N through
# TEST_PARALLEL_INDEX (tests/playwright/fixtures/lanes.ts holds the same mapping — keep the two in
# step).
#
# BEAGLE_E2E_WORKERS unset or 1 is the single-stack run, unchanged: same batches, same journal.
# With more lanes only the specs Get-SerialReason clears run N-wide; the rest run afterwards, one
# worker on lane 0, exactly as before.
$lanes = 1
if ($env:BEAGLE_E2E_WORKERS) {
    if ($env:BEAGLE_E2E_WORKERS -notmatch '^\s*[1-4]\s*$') {
        Write-Host "[e2e] BEAGLE_E2E_WORKERS='$($env:BEAGLE_E2E_WORKERS)' must be a whole number from 1 to 4" -ForegroundColor Red
        exit 1
    }
    $lanes = [int]$env:BEAGLE_E2E_WORKERS
}

function Get-E2eLane([int]$Index) {
    [pscustomobject]@{
        Index = $Index; BackendPort = 5280 + $Index; FrontendPort = 5273 + $Index; Instance = "e2e-w$Index"
        BackendName = "backend-w$Index"; BackendAlias = "backend-e2e-w$Index"
        FrontendName = "frontend-w$Index"; FrontendAlias = "frontend-w$Index"
    }
}
# Lanes 1..N-1 (lane 0 is the ordinary stack, handled where it always was).
function Get-ExtraLanes([int]$Count = $script:lanes) {
    if ($Count -le 1) { return @() }
    @(1..($Count - 1) | ForEach-Object { Get-E2eLane $_ })
}

# Lane N's frontend is 5273+N, so a run whose lane 0 was moved off 5273 (BEAGLE_FRONTEND_PORT, a box
# whose 5273 is another checkout's) has nowhere to put the others without guessing. Say so.
function Assert-LanePorts {
    if ($script:lanes -gt 1 -and $frontendPort -ne 5273) {
        Write-Host "[e2e] $($script:lanes) lanes need frontends on 5273-$(5272 + $script:lanes), but BEAGLE_FRONTEND_PORT moved this run to $frontendPort. Run one worker, or free 5273." -ForegroundColor Red
        exit 1
    }
}

# Restarts lanes 1..N-1's backends, all at once, on the build lane 0's restart just made or found
# (-NoBuild: N watchers building one project would fight over its bin/obj). $true when all answer.
function Restart-LaneBackends {
    $extra = @(Get-ExtraLanes)
    if (-not $extra) { return $true }
    $started = Get-Date
    $wasUp = @($extra | Where-Object { Test-Url "http://127.0.0.1:$($_.BackendPort)/health" })
    foreach ($l in $extra) {
        Start-Process tman -ArgumentList @('run', '--name', $l.BackendName, '--replace', '--alias', $l.BackendAlias, '-NoBuild') `
            -WindowStyle Hidden -WorkingDirectory $repo
    }
    # Down first, then up, as Restart-Backend does: an old backend answers /health until --replace
    # has ended it. Only for lanes that were up; a lane that was down has nothing to wait out.
    $goneBy = $started.AddSeconds(60)
    $pending = [System.Collections.Generic.List[object]]::new(); $wasUp | ForEach-Object { $pending.Add($_) }
    while ($pending.Count -gt 0 -and (Get-Date) -lt $goneBy) {
        foreach ($l in @($pending)) { if (-not (Test-Url "http://127.0.0.1:$($l.BackendPort)/health")) { [void]$pending.Remove($l) } }
        if ($pending.Count -gt 0) { Start-Sleep -Seconds 1 }
    }
    $deadline = $started.AddSeconds(300)
    $down = @($extra)
    while ($down.Count -gt 0 -and (Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 1
        $down = @($down | Where-Object { -not (Test-Url "http://127.0.0.1:$($_.BackendPort)/health") })
    }
    if ($down.Count -gt 0) {
        Write-Host "[e2e] lane backend(s) did not come up: $(($down | ForEach-Object { "$($_.BackendName) (:$($_.BackendPort))" }) -join ', ')" -ForegroundColor Red
        foreach ($l in $down) { [void](Get-BackendFailure $l.Instance) }
        return $false
    }
    Write-Host ("[e2e] {0} lane backend(s) healthy after {1:n0}s" -f $extra.Count, ((Get-Date) - $started).TotalSeconds) -ForegroundColor DarkGray
    return $true
}

# Ends lanes 1..3's stacks of THIS checkout: backend, frontend and the lane instance's local daemon
# (a lane daemon outlives its backend like any other, and three of them hold ~1 GB between runs).
# Lane 0 is left exactly as a single-worker run leaves it.
function Stop-LaneStacks {
    $dll = Join-Path $repo 'src\BeagleTerm.SessionServer\bin\Debug\net10.0\BeagleTerm.SessionServer.dll'
    foreach ($l in @(1..3 | ForEach-Object { Get-E2eLane $_ })) {
        Stop-OwnTmanRun $l.BackendName
        Stop-OwnTmanRun $l.FrontendName
        # As in Confirm-Frontend: killing the runner leaves vite's node holding the port (measured:
        # every lane frontend outlived its run until this).
        $left = Get-FrontendListener $l.FrontendPort
        if ($left -and $left.CommandLine -like "*$frontendDir*") { Stop-Process -Id $left.Pid -Force -ErrorAction SilentlyContinue }
        if (Test-Path $dll) {
            $saved = $env:BEAGLETERM_INSTANCE, $env:UID
            try {
                $env:BEAGLETERM_INSTANCE = $l.Instance; $env:UID = 'beagle-e2e'
                & dotnet $dll --stop-local *> $null
            } catch { } finally { $env:BEAGLETERM_INSTANCE, $env:UID = $saved }
        }
    }
}

# Why a spec must not share the machine with other lanes, or $null when it may.
#
# Lanes isolate everything that is the app's: databases, daemons, sockets, remote install
# directories and deploy locks are per instance. What they cannot isolate is the machine:
#   * specs that kill daemons or processes by pattern, or reset a WSL distro (@destructive,
#     pkill/taskkill/Stop-Process), and the chaos scenarios that kill or fail what siblings use;
#   * specs that read the OS clipboard (one per machine);
#   * specs that measure time or throughput, or wait for a deadline to pass, which a loaded
#     machine turns into failures (perf-*, connection-timeout, stalled-requests);
#   * specs that drive remote hosts. Each lane deploys into its own ~/.beagle-term-e2e-wN, so this
#     is caution rather than a known conflict: N lanes cold-deploying and starting daemons on the
#     same eight containers and one distro is a load nothing has measured, and the fixtures are
#     seeded for lane 0 only. BEAGLE_E2E_PARALLEL_REMOTE=1 lets the remote specs that pass the
#     other checks run N-wide.
# Matching on the spec's text means a NEW spec that touches any of this is serial by default.
$serialSpecs = @{
    'tests/connect-restore-robustness.spec.ts' = 'chaos: kills or fails what sibling specs depend on'
    'tests/daemon-restart-recovery.spec.ts'    = 'chaos: restarts the session daemon'
    'tests/detached-shell-retention.spec.ts'   = 'restarts the backend it runs on'
    'tests/local-session-reattach.spec.ts'     = 'kills and reattaches the local daemon'
    'tests/perf-connections.spec.ts'           = 'measures time'
    'tests/perf-pty-throughput.spec.ts'        = 'measures throughput'
    'tests/connection-timeout.spec.ts'         = 'waits out deadlines'
    'tests/stalled-requests.spec.ts'           = 'waits out deadlines'
    # Measured, not inferred: both passed on one lane and failed at 2 and at 3 on basebox-win.
    'tests/filetree.spec.ts'                   = 'waits on debounced file-watcher events (failed under lanes)'
    'tests/pty-resize.spec.ts'                 = 'pwsh PTY prompt within 15s (failed under lanes)'
}
$serialPatterns = [ordered]@{
    'kills processes or resets a distro' = '@destructive|\bpkill\b|\btaskkill\b|Stop-Process|BEAGLE_E2E_DAEMON_RESTART|BEAGLE_E2E_FAIL_RESTORE'
    'reads the OS clipboard'             = '(?i)clipboard'
}
$remotePattern = 'wsl://|workspace://|ssh://|docker://|checkSshFixture|checkWslFixture|checkDockerFixture|checkNoDotnetFixture|checkWslSessionServer|wslCommand'
function Get-SerialReason([string]$Spec) {
    if ($serialSpecs.ContainsKey($Spec)) { return $serialSpecs[$Spec] }
    $text = Get-Content (Join-Path $playwrightDir $Spec) -Raw -ErrorAction SilentlyContinue
    if (-not $text) { return 'unreadable' }
    foreach ($k in $serialPatterns.Keys) { if ($text -match $serialPatterns[$k]) { return $k } }
    if ($env:BEAGLE_E2E_PARALLEL_REMOTE -ne '1' -and $text -match $remotePattern) { return 'drives a remote host' }
    return $null
}

# The batches of a run: with one lane, consecutive groups of $Size exactly as always. With N lanes,
# the specs that may run together go first in batches N times as large (each runs N-wide, so a
# batch takes about as long as a single-lane one), then the serial ones in ordinary batches.
function New-BatchPlan([string[]]$Specs, [int]$Size, [int]$Lanes) {
    $chunk = { param($list, $n, $workers)
        for ($i = 0; $i -lt $list.Count; $i += $n) {
            [pscustomobject]@{ workers = $workers; specs = @($list[$i..([Math]::Min($i + $n - 1, $list.Count - 1))]) }
        } }
    if ($Lanes -le 1) { return @(& $chunk $Specs $Size 1) }
    $parallel = [System.Collections.Generic.List[string]]::new()
    $serial = [System.Collections.Generic.List[string]]::new()
    foreach ($spec in $Specs) { if (Get-SerialReason $spec) { $serial.Add($spec) } else { $parallel.Add($spec) } }
    @(& $chunk @($parallel) ($Size * $Lanes) $Lanes) + @(& $chunk @($serial) $Size 1)
}

# ── Restarting the backend between batches ───────────────────────────────────────────────
#
# The dev backend degrades as a run proceeds: PowerShell runspaces accumulate and session
# construction eventually stops working, while /health still answers 200. Past ~70 tests that
# produces failures that have nothing to do with the code under test — a full suite ended with
# smoke, theme and viewer failing at 1-2ms each, all of which pass on a fresh backend.
#
# The restart happens BETWEEN playwright processes, never inside one. Many specs hold a
# worker-scoped page with a live remote session in beforeAll; restarting under them would break
# tests for the very reason this exists to prevent. Batching by file gives a safe seam: each
# process re-establishes its own state from scratch.
#
# It is done between EVERY batch, not only when a health signal fires. Gating on
# /health/session-capacity was tried: measured against the real suite the gate never fired and
# the backend degraded anyway — batch wall time grew 3.9min -> 7.5min -> 9.6min across the
# first three batches while status stayed "ok" and the session count stayed well under the cap,
# and specs began failing in 1.2-1.4s with "wsl session manager was not available". The
# endpoint reports liveness, not capacity to do more work. A restart costs ~20-30s against
# batches that take minutes, so it is cheaper to pay it every time than to guess. The capacity
# probe is still consulted, purely to say WHY in the log.
#
# Only the first restart of a run builds. The sources do not change under a run, and a restart
# through the alias as-is paid a `dotnet restore` plus a `dotnet watch` build every time — 25-46s
# of each restart, most of the "~20-30s" above. Once a built backend has come up healthy, the
# rest start that same build (-NoBuild), and health is polled every second, not every five.
#
# BEAGLE_E2E_PREBUILT=1 says the caller has just built this tree (`tman build-e2e`, the E2E runner on
# the Windows boxes), so even the first start is -NoBuild: a second build of the same tree found
# nothing to do and still cost a restore and an MSBuild pass. A start that finds no build on disk
# fails rather than builds, and the run stops on it, as for any backend that will not come up.
$script:backendBuilt = $env:BEAGLE_E2E_PREBUILT -eq '1'
# Where a backend that did not come up says why: the instance's own debug log, found by asking the
# code that decides it (`SessionServer --paths`, BeagleTermPaths) rather than spelling the path here.
# Prints the newest log's last FATAL / exception lines and returns "<log> - <first such line>" for the
# run's stop reason. The message used to name `.tman\backend.log`, which bt-e2e runs never write, and on
# a shared box the newest file of that name was another checkout's from weeks before - the cause it
# hid was a SessionStoreSchemaTooNewException on the first line of the real log.
function Get-BackendFailure([string]$Instance) {
    $dir = $env:BEAGLE_DEBUG_LOG_DIR
    if (-not $dir) {
        $dll = Join-Path $repo 'src\BeagleTerm.SessionServer\bin\Debug\net10.0\BeagleTerm.SessionServer.dll'
        if (Test-Path $dll) {
            $saved = $env:BEAGLETERM_INSTANCE
            try {
                $env:BEAGLETERM_INSTANCE = $Instance
                $line = @(& dotnet $dll --paths 2>$null) | Where-Object { $_ -match '^logs\s' } | Select-Object -First 1
                if ($line -match '^logs\s+(.+?)\s+\[') { $dir = $Matches[1] }
            } catch { } finally { $env:BEAGLETERM_INSTANCE = $saved }
        }
    }
    if (-not $dir) { return "instance $Instance's debug log (its directory could not be resolved: no built SessionServer to ask)" }
    $log = Get-ChildItem -LiteralPath $dir -Filter 'debug-*.log' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $log) { return "no debug log in $dir (the backend never started far enough to write one)" }
    $hits = @(Select-String -LiteralPath $log.FullName -Pattern 'FATAL|Unhandled|Exception' -ErrorAction SilentlyContinue |
        Select-Object -Last 8 | ForEach-Object { $_.Line })
    Write-Host "[e2e] backend log $($log.FullName) ($($log.LastWriteTime.ToString('HH:mm:ss')))" -ForegroundColor Red
    if ($hits.Count -eq 0) {
        Write-Host '[e2e]   no FATAL or exception in it; its last lines:' -ForegroundColor Red
        Get-Content -LiteralPath $log.FullName -Tail 5 -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "[e2e]   $_" -ForegroundColor Red }
        return "$($log.FullName) (no FATAL or exception in it)"
    }
    $hits | ForEach-Object { Write-Host "[e2e]   $($_.Substring(0, [math]::Min(400, $_.Length)))" -ForegroundColor Red }
    $first = $hits | Where-Object { $_ -match 'FATAL' } | Select-Object -First 1
    if (-not $first) { $first = $hits[-1] }
    return "$($log.FullName) - $($first.Trim().Substring(0, [math]::Min(300, $first.Trim().Length)))"
}

function Restart-Backend {
    param([string]$Why)
    $runArgs = @('run', '--name', 'backend', '--replace', '--alias', 'backend-e2e')
    if ($script:backendBuilt) { $runArgs += '-NoBuild' }
    # The first restart builds; a lane backend still up from an earlier run holds the DLLs it would
    # write (MSB3021). The lanes restart below, on what this one built.
    elseif ($script:lanes -gt 1) { foreach ($l in Get-ExtraLanes) { Stop-OwnTmanRun $l.BackendName } }
    Write-Host "[e2e] restarting backend$(if ($script:backendBuilt) { ' (no build)' }): $Why" -ForegroundColor Yellow
    $oldPid = Get-BackendPid
    $started = Get-Date
    Start-Process tman -ArgumentList $runArgs -WindowStyle Hidden
    $deadline = $started.AddSeconds(300)
    if ($oldPid -gt 0) {
        # The old backend answers /health until --replace has ended it, and that answer must not
        # be read as the new one's. /health names its pid, so wait for a different one. This
        # replaced "wait for /health to go down (up to 60s), then for it to come up", which on
        # basebox2-win never saw the down and paid the full 60s on every restart of every run
        # (healthy after 61-62s x7, against 10-12s on basebox-win).
        $ok = $false; $oldSeen = $started
        do {
            $answer = Get-BackendPid
            if ($answer -eq $oldPid) { $oldSeen = Get-Date }
            elseif ($answer -gt 0) { $ok = $true; break }
            Start-Sleep -Milliseconds 500
        } while ((Get-Date) -lt $deadline)
        $lingered = ($oldSeen - $started).TotalSeconds
        if ($lingered -ge 5) {
            Write-Host ("[e2e] the old backend (pid {0}) still answered /health {1:n0}s after the replace" -f $oldPid, $lingered) -ForegroundColor DarkGray
        }
    } else {
        # No backend up, or one from a build whose /health names no pid: down first, then up, as
        # before (polled every second; HttpListener's port is owned by System, so the listener's
        # pid cannot tell the two apart).
        $goneBy = $started.AddSeconds(60)
        while ((Test-Url $backendHealth) -and (Get-Date) -lt $goneBy) { Start-Sleep -Seconds 1 }
        do {
            Start-Sleep -Seconds 1
            $ok = Test-Url $backendHealth
        } while (-not $ok -and (Get-Date) -lt $deadline)
    }
    if ($ok) {
        $script:backendBuilt = $true
        Write-Host ("[e2e] backend healthy after {0:n0}s" -f ((Get-Date) - $started).TotalSeconds) -ForegroundColor DarkGray
        if ($script:lanes -gt 1) { $ok = Restart-LaneBackends }
    }
    return $ok
}

# A backend killed mid-deploy leaves the host's deploy lock held: nothing but its own `finally`
# releases it, and a kill runs no `finally`. The lock then ages out after 300s
# (RemoteConnectionBase.DeployLockStaleSeconds), and for those five minutes every connect to that
# host either fails ("Another deploy is in progress ... no session server is running yet") or,
# when a daemon is up, attaches WITHOUT the deploy it needed. This runner is what does the
# killing, at exactly the wrong moment: fixture setup restarts the SSH containers under the old
# backend, its reconnect loop starts a deploy, and the restart below ends it seconds later.
# Measured: lock taken 20s after the no-dotnet container came up, backend replaced 25s after
# that, and `sc-deployment` failed two tests three minutes on. So once the new backend is up
# (the old one is gone, and the new one connects to nothing until a page asks), the locks its
# predecessor could have left are removed. Only on hosts this run owns: the fixture containers
# and the dedicated distro, never a developer's default one.
#
# The lock is per INSTANCE (RemoteHostLayout): the E2E backend runs as `e2e` (backend-e2e's
# -IsolatedRuntime), so its deployer takes ~/.beagle-term-e2e.deploy.lock and deploys into
# ~/.beagle-term-e2e. That is the only lock cleared here — the default instance's
# ~/.beagle-term.deploy.lock belongs to whatever else uses the host.
# A parallel run's lanes are instances too (`e2e-wN`), each with its own lock, and each is cleared.
$E2eInstance = 'e2e'
function Clear-OrphanedDeployLocks {
    $lockNames = @(@($E2eInstance) + @(Get-ExtraLanes | ForEach-Object { $_.Instance }) | ForEach-Object { ".beagle-term-$_.deploy.lock" })
    & wsl.exe docker info *> $null
    if ($LASTEXITCODE -eq 0) {
        $names = @(& wsl.exe docker ps --filter 'name=beagleterm-ssh' --format '{{.Names}}' 2>$null) |
            ForEach-Object { "$_".Trim() } | Where-Object { $_ }
        foreach ($name in $names) {
            & wsl.exe docker exec $name rm -rf @($lockNames | ForEach-Object { "/home/testuser/$_" }) *> $null
        }
    }
    $distro = $env:BEAGLE_E2E_WSL_DISTRO
    if ($distro -and $distro -ne 'default') {
        $paths = ($lockNames | ForEach-Object { "`"`$HOME/$_`"" }) -join ' '
        & wsl.exe -d $distro -- sh -c "rm -rf $paths" *> $null
    }
}

# The dedicated distro's session daemon keeps its databases (desktops.db and the rest) and transcripts in its
# data directory, and that used to outlive the run: every commit any agent tested on the box migrated the same
# ~/.config/beagleterm/instances/e2e/desktops.db. A build whose migrations were numbered differently (a branch)
# left it with a column its version number says it lacks, and from then on every daemon start on that box died in
# the migration (`SQLite Error 1: 'duplicate column name: always_show'`), so every WSL spec failed as "active tab
# never bound to wsl://beagle-e2e" (one Windows box, 2026-12-19). The Windows side already gets a fresh data
# directory per run (bt-e2e); this gives the distro's daemon the same: `data` in the distro's paths.conf names a
# directory of this run, the e2e instances' daemons are stopped so the next connect starts one that reads it, and
# all but the newest few run directories are removed. Only the dedicated distro, which this runner owns (never a
# default one): paths.conf there is the e2e user's, and only e2e instances run in it.
function Reset-DistroDaemonData([string]$RunId) {
    $distro = $env:BEAGLE_E2E_WSL_DISTRO
    if (-not $distro -or $distro -eq 'default') { return }
    $keep = if ($env:BEAGLE_E2E_DISTRO_DATA_KEEP) { [int]$env:BEAGLE_E2E_DISTRO_DATA_KEEP } else { 5 }
    # Sent base64-encoded through --exec: `wsl.exe -- <args>` runs them through the distro's login shell, which
    # re-parsed this script's quotes and $ before sh saw them (`mkdir: cannot create directory ''`), and a script
    # piped to wsl.exe from PowerShell arrives with CRLF line ends.
    $sh = 'set -e; root="$HOME/.local/share/bt-e2e-runs"; dir="$root/' + $RunId + '"; ' +
        'conf="$HOME/.config/beagleterm/paths.conf"; mkdir -p "$dir" "$(dirname "$conf")"; ' +
        '{ grep -v "^[[:space:]]*data[[:space:]]*=" "$conf" 2>/dev/null || true; printf "data = %s
" "$dir"; } > "$conf.tmp"; mv "$conf.tmp" "$conf"; ' +
        "pkill -f '[.]beagle-term-e2e[^/]*/workspace-server --daemon' 2>/dev/null || true; " +
        "pkill -f '[.]beagle-term-e2e[^/]*/BeagleTerm[.]SessionServer[.]dll --daemon' 2>/dev/null || true; " +
        'ls -1dt "$root"/*/ 2>/dev/null | tail -n +' + ($keep + 1) + ' | while read -r old; do rm -rf "$old"; done; echo "$dir"'
    $b64 = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($sh))
    $out = (& wsl.exe -d $distro --exec sh -c "echo $b64 | base64 -d | sh" 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -eq 0) {
        Write-Host "[e2e] the '$distro' daemon's data for this run: $out (paths.conf data; older runs kept: $keep)" -ForegroundColor DarkGray
    } else {
        Write-Host "[e2e] could not give the '$distro' daemon fresh data for this run (exit $LASTEXITCODE): $out" -ForegroundColor Yellow
    }
}

function Get-RestartReason($Cap) {
    if ($null -eq $Cap) { return 'health endpoint unreachable' }
    if ($Cap.status -ne 'ok') { return "status=$($Cap.status)" }
    $d = if ($Cap.daemon) { " daemon managers=$($Cap.daemon.sessionManagers) detached=$($Cap.daemon.detachedSessionManagers) hosts=$($Cap.daemon.liveHosts) ws=$($Cap.daemon.workingSetMb)MB" } else { ' daemon=?' }
    return "sessions=$($Cap.sessions) handles=$($Cap.processHandleCount)$d"
}

# BEAGLE_E2E_RESTART=auto (opt-in; `always` is the default) restarts only when the numbers say the
# backend has accumulated something: GUI sessions, or daemon session managers, above what they
# were after the last restart by more than BEAGLE_E2E_RESTART_SLACK (4). The counts are what the
# closeAllSessions fix was meant to hold flat; every batch records them (`capacityAfter` in
# batches.jsonl) whichever mode runs, so the evidence for retiring the unconditional restart
# accumulates on ordinary runs. Anything unknown — health unreachable, not ok, no daemon
# counts — restarts, as before.
$restartMode = if ($env:BEAGLE_E2E_RESTART -eq 'auto') { 'auto' } else { 'always' }
$restartSlack = if ($env:BEAGLE_E2E_RESTART_SLACK) { [int]$env:BEAGLE_E2E_RESTART_SLACK } else { 4 }
$script:capacityAtRestart = $null
function Test-RestartNeeded($Cap) {
    if ($restartMode -ne 'auto') { return $true }
    $base = $script:capacityAtRestart
    if ($null -eq $Cap -or $Cap.status -ne 'ok' -or $null -eq $Cap.daemon -or $null -eq $base -or $null -eq $base.daemon) { return $true }
    if ([int]$Cap.sessions -gt [int]$base.sessions + $restartSlack) { return $true }
    if ([int]$Cap.daemon.sessionManagers -gt [int]$base.daemon.sessionManagers + $restartSlack) { return $true }
    # Runspaces are what accumulated when this restart was introduced, and a manager count read
    # after a batch is only its last spec's leftovers (every spec's closeAllSessions disconnects
    # all of them). A daemon too old to report liveHosts falls back to the manager count above.
    if ($null -ne $Cap.daemon.liveHosts -and $null -ne $base.daemon.liveHosts -and
        [int]$Cap.daemon.liveHosts -gt [int]$base.daemon.liveHosts + $restartSlack) { return $true }
    return $false
}

# The frontend is restarted when it is DOWN or STALE, never on a schedule. It holds no session
# state, so it does not degrade the way the backend does — but:
#
#   * It disappears: a dev server whose tman runner is gone is an orphan, and the next tman call
#     of any kind reaps it. That took the frontend out from under a batch in the middle of a run,
#     and every later spec skipped or failed on ERR_CONNECTION_REFUSED. Started here under its
#     tman name, it is owned by a live runner.
#   * It goes stale. Vite takes edits into the module graph it already has, and after a store
#     changes, the instance the page loaded and the one a spec imports by URL
#     (`import('/src/lib/stores/…')` — dialog-a11y's replace prompt, stalled-requests' session
#     probe) can be two different modules. The spec then drives or reads a store the app never
#     sees, and fails the same way on every run until someone restarts the server by hand: two
#     full runs failed exactly those two tests, both green on a fresh frontend. So a server
#     started before the newest script module under src/ (a merge, a checkout, an edit) is
#     restarted (Get-FrontendSourceTime says which files count).
#   * It may not be THIS tree's. Another checkout's dev server on :5273 answers 200 and serves
#     that checkout's code; the run would test the wrong tree. That server is someone else's, so
#     the run stops and says so rather than killing it.
$frontendDir = Join-Path $repo 'src\BeagleTerm.Frontend'

# `tman kill <name>` kills a run of that name WHEREVER it is, not just this checkout's — on a box
# with another checkout's dev servers up, that is someone else's frontend. Kill by id, only the
# runs whose project root is this tree.
function Stop-OwnTmanRun([string]$Name) {
    $root = [IO.Path]::GetFullPath($repo).TrimEnd('\', '/')
    $ids = @()
    try {
        $ids = @((& tman ls --json 2>$null | Out-String | ConvertFrom-Json).runs |
            Where-Object { $_.name -eq $Name -and $_.projectRoot -and
                [IO.Path]::GetFullPath([string]$_.projectRoot).TrimEnd('\', '/') -eq $root } |
            ForEach-Object { $_.id })
    } catch { }
    foreach ($id in $ids) { & tman kill $id --reason "run-e2e: restarting this checkout's $Name" 2>&1 | Out-Null }
}

function Get-FrontendListener([int]$Port = $frontendPort) {
    $conn = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $conn) { return $null }
    $proc = Get-CimInstance Win32_Process -Filter "ProcessId=$($conn.OwningProcess)" -ErrorAction SilentlyContinue
    if (-not $proc) { return $null }
    [pscustomobject]@{ Pid = [int]$conn.OwningProcess; CommandLine = "$($proc.CommandLine)"; Started = $proc.CreationDate }
}

# Only script modules count. A .svelte component accepts its own hot update, so an edit to one
# stops there and never re-instantiates a store; a .ts/.js edit propagates up through its
# importers to the stores, which is what splits the page's instance from a spec's import. Unit
# tests are never loaded by the dev server. Restarting on every component or CSS edit cost a
# targeted rerun ~10s for nothing.
function Get-FrontendSourceTime {
    (Get-ChildItem (Join-Path $frontendDir 'src') -Recurse -File -Include '*.ts', '*.js', '*.mjs' -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -notmatch '\.(test|spec)\.[mc]?[jt]s$' } |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1)?.LastWriteTime
}

# $null when the frontend is up and serving this tree's current source; otherwise why it is not.
# Lane 0 by default; a lane's port, tman name and alias otherwise.
function Confirm-Frontend([int]$Port = $frontendPort, [string]$Name = 'frontend', [string]$Alias = 'frontend') {
    $url = "http://127.0.0.1:$Port/"
    $command = "Start-Process tman -ArgumentList 'run','--name','$Name','--replace','--alias','$Alias' -WindowStyle Hidden"
    $listener = Get-FrontendListener $Port
    if ($listener -and $listener.CommandLine -notlike "*$frontendDir*") {
        return "port $Port is held by something other than this tree's dev server (pid $($listener.Pid): $($listener.CommandLine)). Stop it, or move this run with BEAGLE_FRONTEND_PORT, then: $command"
    }
    $source = Get-FrontendSourceTime
    $stale = $listener -and $source -and $source -gt $listener.Started
    if ($listener -and -not $stale -and (Test-Url $url)) { return $null }

    if ($stale) {
        Write-Host "[e2e] frontend (:$Port) started $($listener.Started.ToString('HH:mm:ss')), before the newest source change ($($source.ToString('HH:mm:ss'))); restarting it for a fresh module graph" -ForegroundColor Yellow
    } else {
        Write-Host "[e2e] frontend (:$Port) is not answering; starting it" -ForegroundColor Yellow
    }
    if ($listener) {
        Stop-OwnTmanRun $Name
        # Killing the runner does not always end vite: its node process can keep the port.
        $left = Get-FrontendListener $Port
        if ($left -and $left.CommandLine -like "*$frontendDir*") { Stop-Process -Id $left.Pid -Force -ErrorAction SilentlyContinue }
    }
    Start-Process tman -ArgumentList 'run','--name',$Name,'--replace','--alias',$Alias -WindowStyle Hidden -WorkingDirectory $repo
    $deadline = (Get-Date).AddSeconds(120)
    do {
        Start-Sleep -Seconds 1
        $ok = Test-Url $url
    } while (-not $ok -and (Get-Date) -lt $deadline)
    if ($ok) {
        # A fresh Vite transforms the whole app on its first page load, which on a busy box takes longer
        # than a test's 30 s. global-setup.ts loads the page once, on its own budget, when this is set.
        $env:BEAGLE_E2E_COLD_FRONTEND = '1'
        return $null
    }
    return "frontend (:$Port) could not be started (2 min). Log: .tman\$Alias.log. By hand: $command"
}

# Every lane's frontend: lane 0 as always, then lanes 1..N-1. The first problem found, or $null.
function Confirm-Frontends {
    if ($why = Confirm-Frontend) { return $why }
    foreach ($l in Get-ExtraLanes) {
        if ($why = Confirm-Frontend -Port $l.FrontendPort -Name $l.FrontendName -Alias $l.FrontendAlias) { return "lane $($l.Index): $why" }
    }
    return $null
}

# WSL shuts a distro down once no Windows process holds it open, and systemd stops Docker with it:
# every fixture container exits at once (0, and 255 for the PTY one). The specs reach the
# containers through forwarded ports, which do not count as holding the distro, and the runner's
# own wsl.exe calls end between batches — so on a machine with nothing else open in the Docker
# distro, the fixtures died a few seconds into every batch and each SSH/PTY spec after that
# skipped. One idle process in the distro for the life of the run keeps it, and Docker, up.
#
# The dedicated E2E distro gets the same hold, for its session daemon rather than Docker. It has no
# systemd, so nothing keeps it running but a client: the GUI's `--attach` relay is one, and a
# backend restart ends it. Measured: 15 of 17 WSL connects in a run found no daemon
# (needsDaemonStart with a matching version), the daemon reappearing as pid 78 after every restart
# — a rebooted distro. Each of those connects paid a cold daemon start (~5.5s against ~1.2s), and
# the specs never exercised what a user gets: a daemon that outlives the GUI.
function Start-DockerDistroKeepAlive {
    if (-not ($script:dockerKeepAlive -and -not $script:dockerKeepAlive.HasExited)) {
        # The default distro: the one `wsl.exe docker ...` and the fixture setup run in.
        $script:dockerKeepAlive = Start-Process wsl.exe -ArgumentList '--', 'sleep', 'infinity' `
            -WindowStyle Hidden -PassThru
    }
    $distro = $env:BEAGLE_E2E_WSL_DISTRO
    if ($distro -and $distro -ne 'default' -and
        -not ($script:distroKeepAlive -and -not $script:distroKeepAlive.HasExited)) {
        $script:distroKeepAlive = Start-Process wsl.exe -ArgumentList '-d', $distro, '--', 'sleep', 'infinity' `
            -WindowStyle Hidden -PassThru
    }
    if (-not $script:keepAliveExitHooked) {
        $null = Register-EngineEvent -SourceIdentifier PowerShell.Exiting -Action { Stop-DockerDistroKeepAlive }
        $script:keepAliveExitHooked = $true
    }
}

function Stop-DockerDistroKeepAlive {
    foreach ($name in 'dockerKeepAlive', 'distroKeepAlive') {
        $p = Get-Variable -Scope Script -Name $name -ValueOnly -ErrorAction SilentlyContinue
        Set-Variable -Scope Script -Name $name -Value $null
        if ($p -and -not $p.HasExited) { try { $p.Kill() } catch { } }
    }
}

# ── Targeted run ─────────────────────────────────────────────────────────────────────────

if ($forward.Count -gt 0 -and $forward[0] -ne 'shard-plan') {
    # A targeted run is short and its results are read directly; batching would only obscure
    # them. What it does get is the one check that saves the most time: a dead server makes
    # every test fail in a way that reads as a product bug, so say so before running any.
    $down = @()
    # The specs need the E2E backend, not just A backend: the plain dev one answers /health the
    # same, but has no mock agents (the agent-chat specs then talked to a real agent and timed out on
    # its answer), runs the `dev` instance's database, and cannot approve a server replacement
    # headless. Both are named `backend` and the port's owner is System, so ask the processes.
    $e2eBackend = @(Get-CimInstance Win32_Process -Filter "Name='pwsh.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -like '*start-backend-e2e.ps1*' }).Count -gt 0
    if (-not $e2eBackend -or -not (Test-Url $backendHealth)) {
        $why = if (Test-Url $backendHealth) { 'the backend on :5280 is the dev one, not backend-e2e' } else { 'backend (:5280) is not answering' }
        if (Restart-Backend $why) {
            Clear-OrphanedDeployLocks
        } else {
            $down += "backend-e2e did not come up healthy ($(Get-BackendFailure $E2eInstance)). Start it with:`n    $backendCommand"
        }
    }
    # Started or restarted here when down or stale (Confirm-Frontend): a stale module graph fails
    # the same specs on every targeted rerun, which is exactly when nobody suspects the server.
    if ($lanes -gt 1) {
        # Lanes for a targeted run: whatever is up is used; a lane that is down gets every extra
        # lane restarted. Every spec forwarded here runs N-wide — Get-SerialReason is not consulted.
        Assert-LanePorts
        Write-Host "[e2e] BEAGLE_E2E_WORKERS=$($lanes): every forwarded spec runs $lanes-wide; the serial ones (Get-SerialReason) are not held back in a targeted run" -ForegroundColor Yellow
        if (@(Get-ExtraLanes | Where-Object { -not (Test-Url "http://127.0.0.1:$($_.BackendPort)/health") }).Count -gt 0) {
            if (-not (Restart-LaneBackends)) { $down += 'lane backend(s) did not come up healthy' }
            else { Clear-OrphanedDeployLocks }
        }
    }
    if ($why = Confirm-Frontends)       { $down += $why }
    if ($down) {
        $down | ForEach-Object { Write-Host "[e2e] $_" -ForegroundColor Red }
        exit 2
    }
    Write-DistroNotice
    # Held for the run only.
    Start-DockerDistroKeepAlive
    Enter-RunTemp ('e2e1-{0}-{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), (Get-Random -Maximum 0xFFFF).ToString('x4'))
    try {
        Set-Location $playwrightDir
        & $pnpm exec playwright test '--reporter=./fixtures/agent-refusals-reporter.ts,list' @forward
        $exit = $LASTEXITCODE
    } finally {
        Exit-RunTemp
    }
    Stop-DockerDistroKeepAlive
    exit $exit
}

# ── Full run: supervised ─────────────────────────────────────────────────────────────────
#
# A full run is an hour or more of work spread across five process trees — frontend, backend,
# the local daemon, playwright's browsers, and a WSL VM holding eight SSH containers — and it
# used to have no owner. Each of the following cost a run before it was written down here:
#
#   * The backend failed to come back after a between-batch restart; the result was discarded
#     and the next batch ran anyway, reporting every test as failed in 0-2ms.
#   * Each playwright process re-ran the Docker fixture setup (global-setup runs per process),
#     so a ten-batch run rebuilt and restarted the eight containers ten times.
#   * The machine ran out of memory mid-batch and whatever was supervising the run killed it.
#   * A killed run left only scrollback: no record of which specs had run, nothing to resume.
#   * tman's 30m cap on the alias was shorter than the suite.
#
#   * The frontend dev server vanished mid-batch (an orphan, reaped by an unrelated tman call)
#     and the rest of the run failed or skipped on a refused connection.
#
# So: preflight before every batch (memory, both servers), fixtures set up ONCE and loudly,
# an infrastructure failure STOPS the run instead of manufacturing test failures, and every
# batch is journaled under test-results/e2e/<runId>/ as it finishes — which is what makes
# `resume` possible and makes a killed run a fact rather than a mystery.
#
# Exit code: 0 green, 1 tests failed, 2 the run was stopped by its infrastructure (resumable).

$batchSize   = if ($env:BEAGLE_E2E_BATCH)         { [int]$env:BEAGLE_E2E_BATCH }            else { 8 }
# Free physical memory required before a batch starts. A batch that begins below this is the
# one that gets the whole run killed; waiting costs minutes, a killed run costs the hour.
$minFreeGb   = if ($env:BEAGLE_E2E_MIN_FREE_GB)   { [double]$env:BEAGLE_E2E_MIN_FREE_GB }   else { 5 }
$memWaitMin  = if ($env:BEAGLE_E2E_MEM_WAIT_MIN)  { [int]$env:BEAGLE_E2E_MEM_WAIT_MIN }     else { 15 }

$e2eRoot = Join-Path $repo 'test-results\e2e'

function Get-RunDirs {
    if (-not (Test-Path $e2eRoot)) { return @() }
    @(Get-ChildItem $e2eRoot -Directory | Where-Object { Test-Path (Join-Path $_.FullName 'run.json') } | Sort-Object Name)
}
function Read-Run([string]$Dir) { Get-Content (Join-Path $Dir 'run.json') -Raw | ConvertFrom-Json }
function Write-Run([string]$Dir, $Run) {
    # Sibling temp + rename: a kill mid-write must not leave a run.json nobody can parse.
    $target = Join-Path $Dir 'run.json'
    $temp = "$target.$PID.tmp"
    $Run | ConvertTo-Json -Depth 6 | Set-Content -Path $temp -Encoding utf8
    Move-Item -Path $temp -Destination $target -Force
}
function Read-Batches([string]$Dir) {
    $file = Join-Path $Dir 'batches.jsonl'
    if (-not (Test-Path $file)) { return @() }
    @(Get-Content $file | Where-Object { $_.Trim() } | ForEach-Object { $_ | ConvertFrom-Json })
}

# ── Sharding: one full run split across boxes ───────────────────────────────────────────
#
# BEAGLE_E2E_SHARD=i/n keeps shard i of an n-way split of the spec list, balanced by measured
# duration: specs longest first (ties by name, ordinal), each to the shard with the least time so
# far (ties to the lowest index) — greedy longest-processing-time.
#
# Every box must compute the SAME split, or the union of the shards is not the suite: some specs
# run twice, others never. So the input is only (a) the spec list and (b) the duration table
# at tests/playwright/e2e-durations.json (not checked in: copy the same file to every box) — never
# this box's own journal, whose history differs from the other box's. Same commit, same env, same
# partition. With no table every spec counts as defaultMs. A spec the table does not
# know counts as its defaultMs (the median); regenerate the table with
# scripts/update-e2e-durations.ps1 after a full run when specs are added or their times move.
#
# An opt-in spec that will skip (its env var unset) costs nothing in this run, so it is weighed as
# a skip, not as its measured time: the throughput benchmark alone would otherwise count as 4.5
# minutes of one shard's work. The guards that make a spec run alone or not at all (@destructive
# WSL tests, the chaos scenarios) live in the specs and are unaffected: each box has its own
# fixtures and its own dedicated distro.
#
# BEAGLE_E2E_SHARD_SPEED='2.7,1.5' says how slowly each shard's box runs the table's times (one
# positive factor per shard, in shard order; bt-e2e measures them per box from its earlier runs).
# The greedy step then gives each spec to the shard that would FINISH it first — least
# (load + spec) x factor — instead of the least load, so a box twice as slow gets about a third of
# the suite and both end together. The string is part of the input every box must share: bt-e2e
# passes the same one to all of them. Missing, malformed or the wrong count: every factor is 1.
$optInSpecs = @{ 'tests/perf-pty-throughput.spec.ts' = 'BEAGLE_E2E_PERF' }
$skippedSpecMs = 1000

function Get-ShardSpeeds([int]$Count) {
    $ones = [double[]](@(1.0) * $Count)
    if (-not $env:BEAGLE_E2E_SHARD_SPEED) { return $ones }
    $parts = @($env:BEAGLE_E2E_SHARD_SPEED -split ',' | ForEach-Object { $_.Trim() })
    $speeds = [double[]]::new($Count)
    $ok = $parts.Count -eq $Count
    for ($k = 0; $ok -and $k -lt $Count; $k++) {
        $v = 0.0
        $ok = [double]::TryParse($parts[$k], [Globalization.NumberStyles]::Float, [Globalization.CultureInfo]::InvariantCulture, [ref]$v) -and $v -gt 0
        $speeds[$k] = $v
    }
    if (-not $ok) {
        Write-Host "[e2e] BEAGLE_E2E_SHARD_SPEED='$($env:BEAGLE_E2E_SHARD_SPEED)' is not $Count positive numbers; splitting as if every box were equal" -ForegroundColor Yellow
        return $ones
    }
    return $speeds
}

function Select-Shard([string[]]$Specs, [int]$Index, [int]$Count) {
    $tablePath = Join-Path $playwrightDir 'e2e-durations.json'
    $known = @{}; $defaultMs = 30000; $table = 'none: every spec weighed equally'
    if (Test-Path $tablePath) {
        $t = Get-Content $tablePath -Raw | ConvertFrom-Json
        if ($t.defaultMs) { $defaultMs = [int]$t.defaultMs }
        foreach ($p in $t.specs.PSObject.Properties) { $known[$p.Name] = [int]$p.Value }
        $table = "e2e-durations.json of $($t.generatedAt)"
    }
    $weighed = foreach ($spec in $Specs) {
        $ms = if ($known.ContainsKey($spec)) { $known[$spec] } else { $defaultMs }
        $var = $optInSpecs[$spec]
        if ($var -and [Environment]::GetEnvironmentVariable($var) -ne '1') { $ms = $skippedSpecMs }
        [pscustomobject]@{ spec = $spec; ms = [long]$ms }
    }
    # Ordinal tie-break: culture-aware sorting may differ between machines; this cannot.
    $ordered = [System.Collections.Generic.List[object]]::new()
    foreach ($w in @($weighed)) { $ordered.Add($w) }
    $ordered.Sort([Comparison[object]] { param($a, $b)
        if ($a.ms -ne $b.ms) { return $b.ms.CompareTo($a.ms) }
        return [string]::CompareOrdinal($a.spec, $b.spec) })
    $speeds = Get-ShardSpeeds $Count
    $loads = [long[]]::new($Count)
    $keep = [System.Collections.Generic.HashSet[string]]::new()
    foreach ($w in $ordered) {
        $target = 0
        for ($k = 1; $k -lt $Count; $k++) {
            if (($loads[$k] + $w.ms) * $speeds[$k] -lt ($loads[$target] + $w.ms) * $speeds[$target]) { $target = $k }
        }
        $loads[$target] += $w.ms
        if ($target -eq $Index - 1) { [void]$keep.Add($w.spec) }
    }
    # Run in the usual (alphabetical) order, so batches look like the unsharded run's.
    # estimateMs stays in the TABLE's time (bt-e2e divides a box's real minutes by it to measure
    # that box's speed); predictedMs is the same load at each box's speed.
    [pscustomobject]@{
        index = $Index; count = $Count; of = $Specs.Count; table = $table
        specs = @($Specs | Where-Object { $keep.Contains($_) })
        estimateMs = $loads[$Index - 1]; estimatesMs = @($loads)
        speeds = @($speeds)
        predictedMs = @(for ($k = 0; $k -lt $Count; $k++) { [long]($loads[$k] * $speeds[$k]) })
    }
}

# `pwsh scripts/run-e2e.ps1 shard-plan 2` prints the split without running anything.
if ($forward.Count -ge 1 -and $forward[0] -eq 'shard-plan') {
    $n = if ($forward.Count -ge 2) { [int]$forward[1] } else { 2 }
    $all = @(Get-ChildItem (Join-Path $playwrightDir 'tests') -Filter '*.spec.ts' | Sort-Object Name | ForEach-Object { "tests/$($_.Name)" })
    for ($i = 1; $i -le $n; $i++) {
        $s = Select-Shard -Specs $all -Index $i -Count $n
        Write-Host ("shard {0}/{1}: {2} specs, ~{3:n1} min (x{4} = ~{5:n1} min)" -f $i, $n, $s.specs.Count, ($s.estimateMs / 60000),
            $s.speeds[$i - 1], ($s.predictedMs[$i - 1] / 60000))
        $s.specs | ForEach-Object { "  $_" }
    }
    exit 0
}

function Show-Status {
    $last = Get-RunDirs | Select-Object -Last 1
    if (-not $last) { Write-Host '[e2e] no full run has been recorded yet'; return }
    $run = Read-Run $last.FullName
    $batches = Read-Batches $last.FullName
    $total = if ($run.plan) { @($run.plan).Count } else { [Math]::Ceiling($run.specs.Count / $run.batchSize) }
    $finished = @($batches | Where-Object { -not $_.infrastructure } | ForEach-Object { $_.batch } | Sort-Object -Unique).Count
    $state = $run.state
    if ($state -eq 'running' -and -not (Get-Process -Id $run.pid -ErrorAction SilentlyContinue)) {
        $state = 'killed (its process is gone and it never recorded an end)'
    }
    $shardNote = if ($run.shard) { "  shard: $($run.shard.index)/$($run.shard.count) ($($run.specs.Count) of $($run.shard.of) specs)" } else { '' }
    $laneNote = if ($run.lanes -gt 1) { "  lanes: $($run.lanes)" } else { '' }
    Write-Host "[e2e] run $($run.runId)  state: $state  commit: $($run.commit)$(if ($run.dirty) { ' (dirty)' })  batches: $finished/$total$shardNote$laneNote"
    if ($run.reason) { Write-Host "[e2e] stopped: $($run.reason)" -ForegroundColor Yellow }
    foreach ($b in $batches) {
        if ($b.infrastructure) {
            Write-Host ("  batch {0,2}  VOID: {1}; to be run again" -f $b.batch, $b.infrastructure) -ForegroundColor Yellow
            continue
        }
        $colour = if ($b.exitCode -eq 0) { 'Green' } else { 'Red' }
        Write-Host ("  batch {0,2}  exit {1}  passed {2,3}  failed {3,3}  skipped {4,3}  {5,5:N1} min  free {6} -> {7} GB{8}" -f `
            $b.batch, $b.exitCode, $b.passed, $b.failed, $b.skipped, $b.minutes, $b.freeGbStart, $b.freeGbEnd,
            $(if ($b.workers -gt 1) { "  x$($b.workers) workers" } else { '' })) -ForegroundColor $colour
        foreach ($f in @($b.failures)) { Write-Host "      x $($f.file) > $($f.title)" -ForegroundColor Red }
        if ($b.didNotRun -gt 0) {
            Write-Host "      $($b.didNotRun) of those failed in under 5ms: a failed beforeAll, not a test that ran" -ForegroundColor Yellow
        }
    }
    if ($state -ne 'done') { Write-Host '[e2e] `tman e2e resume` carries on from the first batch not listed above.' }
}

if ($modes.Contains('status')) { Show-Status; exit 0 }

if ($modes.Contains('detach')) {
    # The run's lifetime must not be its launcher's. Started as a child of an agent's
    # background shell or of a terminal that later closes, it dies with that parent, mid-batch
    # — the same reason the dev servers are started this way. Progress is in the journal.
    # Its own lock name: `tman e2e detach` is itself a run of the e2e alias and holds that
    # alias's lock until this script returns, so a child claiming the same name is refused.
    $runArgs = @('run', '--name', 'e2e-detached', '--alias', 'e2e')
    if ($modes.Contains('resume')) { $runArgs += 'resume' }
    Start-Process tman -ArgumentList $runArgs -WorkingDirectory $repo -WindowStyle Hidden
    Write-Host '[e2e] full run started detached. Follow it with:'
    Write-Host '    tman e2e status          # batches finished so far'
    Write-Host '    Get-Content .tman\e2e.log -Tail 30 -Wait'
    Write-Host '    tman kill e2e-detached   # stop it (takes the backend with it), then `tman e2e resume`'
    exit 0
}

if ($env:BEAGLE_E2E_NO_RESTART) {
    # The unbatched experiment AGENTS.md describes (confirming the accumulation is gone).
    Write-DistroNotice
    Enter-RunTemp ('e2e-{0}-{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), (Get-Random -Maximum 0xFFFF).ToString('x4'))
    try {
        Set-Location $playwrightDir
        & $pnpm test
        $exit = $LASTEXITCODE
    } finally {
        Exit-RunTemp
    }
    exit $exit
}

# ── Open or resume the journal ───────────────────────────────────────────────────────────

if ($modes.Contains('resume')) {
    $open = Get-RunDirs | Where-Object { (Read-Run $_.FullName).state -ne 'done' } | Select-Object -Last 1
    if (-not $open) { Write-Host '[e2e] nothing to resume: the last full run finished. `tman e2e` starts a new one.'; exit 0 }
    $runDir = $open.FullName
    $run = Read-Run $runDir
    # The spec list and batch size are the recorded ones, so batch N means what it meant.
    $specs = @($run.specs)
    $batchSize = [int]$run.batchSize
    # So are the lanes and the plan: batch N of a 3-lane run is not batch N of a 1-lane one.
    $lanes = if ($run.lanes) { [int]$run.lanes } else { 1 }
    $plan = if ($run.plan) { @($run.plan) } else { @(New-BatchPlan $specs $batchSize 1) }
    Write-Host "[e2e] resuming run $($run.runId) ($(@(Read-Batches $runDir | Where-Object { -not $_.infrastructure }).Count) batch(es) already finished)" -ForegroundColor Cyan
} else {
    $specs = @(Get-ChildItem (Join-Path $playwrightDir 'tests') -Filter '*.spec.ts' | Sort-Object Name | ForEach-Object { "tests/$($_.Name)" })
    # A supervised subset: BEAGLE_E2E_SPECS='wsl-*,stale-*' keeps the batching, the preflight
    # and the journal for a tier that is too long to read as one targeted run.
    if ($env:BEAGLE_E2E_SPECS) {
        $patterns = @($env:BEAGLE_E2E_SPECS -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
        $specs = @($specs | Where-Object { $name = Split-Path $_ -Leaf; @($patterns | Where-Object { $name -like $_ -or $name -like "$_.spec.ts" }).Count -gt 0 })
    }
    # BEAGLE_E2E_TIER=windows|linux keeps the specs whose first line puts them there (one that does not say
    # is windows, one that says both is in either). bt-e2e --where sends the Windows part this way: the tier's
    # ~120 spec names would not fit in a --specs list, and the box applies the same filter to the same list before any shard split.
    if ($env:BEAGLE_E2E_TIER) {
        if ($env:BEAGLE_E2E_TIER -notin 'windows', 'linux') { Write-Host "[e2e] BEAGLE_E2E_TIER='$($env:BEAGLE_E2E_TIER)' is not windows or linux" -ForegroundColor Red; exit 1 }
        $platforms = Read-E2ePlatforms $playwrightDir
        $before = $specs.Count
        $specs = @($specs | Where-Object { Test-E2eTier $platforms (Split-Path $_ -Leaf) $env:BEAGLE_E2E_TIER })
        Write-Host "[e2e] tier $($env:BEAGLE_E2E_TIER): $($specs.Count) of $before selected spec(s)" -ForegroundColor Cyan
    }
    if ($specs.Count -eq 0) { Write-Host '[e2e] no spec files found'; exit 1 }
    # BEAGLE_E2E_SHARD=i/n: this box runs shard i of n (see Select-Shard). After the subset filter,
    # so every box applies the same filter to the same list before splitting it.
    $shard = $null
    if ($env:BEAGLE_E2E_SHARD) {
        if ($env:BEAGLE_E2E_SHARD -notmatch '^\s*(\d+)\s*/\s*(\d+)\s*$' -or [int]$Matches[1] -lt 1 -or [int]$Matches[1] -gt [int]$Matches[2]) {
            Write-Host "[e2e] BEAGLE_E2E_SHARD='$($env:BEAGLE_E2E_SHARD)' is not i/n with 1 <= i <= n" -ForegroundColor Red
            exit 1
        }
        $shard = Select-Shard -Specs $specs -Index ([int]$Matches[1]) -Count ([int]$Matches[2])
        $specs = @($shard.specs)
        Write-Host ("[e2e] shard {0}/{1}: {2} of {3} specs, ~{4:n1} min of measured test time (shards: {5} min; table {6})" -f `
            $shard.index, $shard.count, $specs.Count, $shard.of, ($shard.estimateMs / 60000),
            (($shard.estimatesMs | ForEach-Object { '{0:n1}' -f ($_ / 60000) }) -join ' / '), $shard.table) -ForegroundColor Cyan
        if ($env:BEAGLE_E2E_SHARD_SPEED) {
            Write-Host ("[e2e] shard speeds {0}: predicted {1} min per box" -f ($shard.speeds -join ','),
                (($shard.predictedMs | ForEach-Object { '{0:n1}' -f ($_ / 60000) }) -join ' / ')) -ForegroundColor Cyan
        }
        if ($specs.Count -eq 0) { Write-Host "[e2e] shard $($shard.index)/$($shard.count) has no specs; nothing to run" -ForegroundColor Yellow; exit 0 }
    }
    $runId = Get-Date -Format 'yyyyMMdd-HHmmss'
    $runDir = Join-Path $e2eRoot $runId
    New-Item -ItemType Directory -Force -Path $runDir | Out-Null
    $run = [pscustomobject]@{
        runId     = $runId
        state     = 'running'
        reason    = $null
        pid       = $PID
        startedAt = (Get-Date).ToString('o')
        endedAt   = $null
        commit    = (& git -C $repo rev-parse --short HEAD 2>$null)
        dirty     = [bool](& git -C $repo status --porcelain 2>$null)
        wslDistro = $env:BEAGLE_E2E_WSL_DISTRO
        batchSize = $batchSize
        shard     = if ($shard) { [ordered]@{ index = $shard.index; count = $shard.count; of = $shard.of
                                             estimateMs = $shard.estimateMs; estimatesMs = $shard.estimatesMs; table = $shard.table } } else { $null }
        specs     = $specs
    }
    $plan = @(New-BatchPlan $specs $batchSize $lanes)
    # Recorded only for a multi-lane run, so a single-lane run.json is what it always was.
    if ($lanes -gt 1) {
        $run | Add-Member -NotePropertyName lanes -NotePropertyValue $lanes
        $run | Add-Member -NotePropertyName plan -NotePropertyValue $plan
        $run | Add-Member -NotePropertyName serial -NotePropertyValue @($specs | ForEach-Object {
            if ($r = Get-SerialReason $_) { [ordered]@{ spec = $_; reason = $r } } })
    }
}
Assert-LanePorts
$run.state = 'running'
$run.reason = $null
$run.pid = $PID
Write-Run $runDir $run

$totalBatches = $plan.Count

function Stop-Run([string]$Reason) {
    # Infrastructure, not a test result. Leaves the run resumable and says exactly why.
    $run.state = 'aborted'
    $run.reason = $Reason
    $run.endedAt = (Get-Date).ToString('o')
    Write-Run $runDir $run
    Write-Host "[e2e] RUN STOPPED: $Reason" -ForegroundColor Red
    Write-Host '[e2e] no further batches were run. Fix the cause, then `tman e2e resume`.' -ForegroundColor Red
    Stop-DockerDistroKeepAlive
    exit 2
}

function Wait-ForMemory {
    $free = Get-FreeGb
    if ($free -ge $minFreeGb) { return $free }
    $deadline = (Get-Date).AddMinutes($memWaitMin)
    while ($free -lt $minFreeGb -and (Get-Date) -lt $deadline) {
        # One line per poll: it is also what keeps a stall detector from reading the wait as a hang.
        Write-Host ("[e2e] {0} GB free, need {1} GB before the next batch; waiting (until {2:HH:mm:ss})" -f $free, $minFreeGb, $deadline) -ForegroundColor Yellow
        Start-Sleep -Seconds 20
        $free = Get-FreeGb
    }
    if ($free -lt $minFreeGb) {
        $top = Get-Process | Group-Object ProcessName |
            ForEach-Object { [pscustomobject]@{ Name = $_.Name; GB = [math]::Round(($_.Group | Measure-Object WorkingSet64 -Sum).Sum / 1GB, 1) } } |
            Sort-Object GB -Descending | Select-Object -First 5 | ForEach-Object { "$($_.Name) $($_.GB) GB" }
        Stop-Run "only $free GB of memory free after waiting $memWaitMin min (need $minFreeGb; BEAGLE_E2E_MIN_FREE_GB). Largest: $($top -join ', ')"
    }
    return $free
}

$script:fixtureState = 'not set up'
$script:dockerProbeSeconds = 30

# Whether `docker info` answers in the default WSL distro, bounded: a stuck WSL service
# (Wsl/Service/WSAETIMEDOUT) made the bare probe hang past 40s.
function Test-WslDocker {
    $out = [System.IO.Path]::GetTempFileName()
    try {
        $p = Start-Process -FilePath wsl.exe -ArgumentList 'docker', 'info' -NoNewWindow -PassThru `
            -RedirectStandardOutput $out -RedirectStandardError "$out.err"
        if (-not $p.WaitForExit($script:dockerProbeSeconds * 1000)) {
            try { $p.Kill($true) } catch { }
            return $false
        }
        return $p.ExitCode -eq 0
    } finally {
        Remove-Item -LiteralPath $out, "$out.err" -ErrorAction SilentlyContinue
    }
}

# What makes a spec need the Docker fixtures: a fixture helper from fixtures/index.ts (the SSH auth-matrix
# probes, the workspace/docker session helpers, the tarpit), a fixture host alias (beagle-test-ssh*), or a
# remote URI of a kind only the fixtures serve. Without them such a spec skips, and its batch still reads
# green. Over-matching costs a setup; missing one skips tests. scripts/e2e-platforms.ps1 keeps the same list.
$fixturePattern = 'checkSshFixture|checkDockerFixture|checkNoDotnetFixture|checkWorkspaceServer|setupSshWorkspaceSession|setupDockerSession|gotoWorkspaceApp|gotoDockerApp|startSshTarpit|beagle-test-ssh|workspace://|docker://|ssh://'
function Get-FixtureSpecs([string[]]$Specs) {
    @($Specs | Where-Object {
        $text = Get-Content (Join-Path $playwrightDir $_) -Raw -ErrorAction SilentlyContinue
        $text -and $text -match $fixturePattern
    })
}

# Fixtures are REQUIRED by default: a run whose specs need them (a full run always does) stops with
# exit 2 when Docker or the fixtures are not up, rather than finishing green with those specs skipped.
# BEAGLE_E2E_REQUIRE_FIXTURES=0 is the opt-out for a local run on a machine without Docker in WSL;
# =1 requires them even for a subset that does not need them.
function Get-FixturesRequired([string[]]$Specs) {
    switch ($env:BEAGLE_E2E_REQUIRE_FIXTURES) {
        '0' { return [pscustomobject]@{ Required = $false; Why = 'BEAGLE_E2E_REQUIRE_FIXTURES=0' } }
        '1' { return [pscustomobject]@{ Required = $true; Why = 'BEAGLE_E2E_REQUIRE_FIXTURES=1' } }
    }
    $need = @(Get-FixtureSpecs $Specs)
    if ($need.Count -eq 0) { return [pscustomobject]@{ Required = $false; Why = 'no spec in this run needs them' } }
    $names = @($need | Select-Object -First 3 | ForEach-Object { Split-Path $_ -Leaf })
    $more = if ($need.Count -gt 3) { " and $($need.Count - 3) more" } else { '' }
    [pscustomobject]@{ Required = $true; Why = "$($need.Count) spec(s) need them: $($names -join ', ')$more" }
}

function Initialize-Fixtures {
    # ONCE per run, here, instead of once per playwright process in global-setup. Setup
    # rebuilds and restarts the SSH containers and redeploys the workspace server into each,
    # so doing it per batch cost minutes and memory ten times over — and its failure was
    # non-blocking there, surfacing as skips and 0-2ms failures somewhere down the run.
    #
    # What it decided is recorded as run.fixtures and repeated in the run's last line. A run without
    # them still ends "finished" with the SSH and Docker-PTY specs skipped, and for three days of
    # 2026-12 every run on both Windows E2E boxes did exactly that: WSL's Docker had stopped
    # answering, the one yellow line saying so scrolled away, and the journal said nothing.
    # Required by default (Get-FixturesRequired): a missing Docker stops the run instead (exit 2).
    $req = Get-FixturesRequired $specs
    $optOut = 'BEAGLE_E2E_REQUIRE_FIXTURES=0 runs without them (their specs skip)'
    if ($env:BEAGLE_SKIP_FIXTURE_SETUP -eq 'true') {
        # Set up by someone else: fine when they are answering, a stop when they are required and not.
        Write-Host '[e2e] fixture setup skipped (BEAGLE_SKIP_FIXTURE_SETUP=true)' -ForegroundColor Yellow
        $script:fixtureState = 'skipped: BEAGLE_SKIP_FIXTURE_SETUP=true'
        if ($req.Required -and -not ((Test-WslDocker) -and (Test-FixturesUp))) {
            Stop-Run "fixtures are required ($($req.Why)) but BEAGLE_SKIP_FIXTURE_SETUP=true and they are not up. Run ``tman fixtures``, or $optOut"
        }
        return $false
    }
    $env:BEAGLE_SKIP_FIXTURE_SETUP = 'true'   # for every playwright process this run starts

    # Only when a spec of this run drives them. Setup rebuilds eight containers and deploys the session
    # server into six: most of a targeted run's setup minutes, paid by runs of `dock` or `split-panes`
    # that never open an SSH or Docker session. A spec that does names a fixture helper or a remote URI.
    # BEAGLE_E2E_REQUIRE_FIXTURES=1 sets them up regardless.
    if (-not $req.Required -and @(Get-FixtureSpecs $specs).Count -eq 0) {
        $script:fixtureState = 'not needed: no selected spec uses the SSH or Docker fixtures'
        Write-Host "[e2e] fixtures not set up: no selected spec uses them" -ForegroundColor DarkGray
        return $false
    }

    if (-not (Test-WslDocker)) {
        $script:fixtureState = "unavailable: Docker did not answer in the default WSL distro within $($script:dockerProbeSeconds)s"
        if ($req.Required) {
            Stop-Run "fixtures are required ($($req.Why)), and $($script:fixtureState). ``wsl.exe docker info`` must answer from this (non-elevated) session: start Docker in the default distro, or $optOut"
        }
        Write-Host "[e2e] Docker is not available in the default WSL distro: the SSH and Docker-PTY specs will skip (fixtures not required: $($req.Why))" -ForegroundColor Yellow
        return $false
    }
    $script:fixtureState = 'up'

    $script:fixturesManaged = $true
    Start-DockerDistroKeepAlive
    # A resume sets them up too: it is a new run, and containers still up from the run it resumes
    # belong to that run, which tman reaps under this one. setup.sh replaces them (or waits, while
    # their run is still live) and reuses only containers this run already owns.
    Invoke-FixtureSetup
    Confirm-FixturesReachableFromWindows
    # Setup restarted the containers under any connection the backend was holding.
    return $true
}

# Whether the fixtures' SSH servers answer where the APP connects from: an SSH banner read at 127.0.0.1:<port>
# from Windows. Setup and Test-FixturesUp ask inside WSL, which says yes whenever the containers run; the backend
# dials the Windows side, and a machine whose WSL does not carry Docker's published ports there (localhost
# forwarding / mirrored networking) failed every SSH connect spec opaquely after its connect budget (#463).
# Returns the ports that gave no banner.
function Get-FixturePortsUnreachableFromWindows {
    $missing = [System.Collections.Generic.List[int]]::new()
    foreach ($port in 2232, 2223, 2224, 2225, 2226, 2227, 2228, 2229, 2230, 2231, 2233) {
        $client = [System.Net.Sockets.TcpClient]::new()
        $ok = $false
        try {
            if ($client.ConnectAsync('127.0.0.1', $port).Wait(3000)) {
                $stream = $client.GetStream()
                $stream.ReadTimeout = 3000
                $buf = [byte[]]::new(4)
                $n = 0
                while ($n -lt 4) { $r = $stream.Read($buf, $n, 4 - $n); if ($r -le 0) { break }; $n += $r }
                $ok = $n -eq 4 -and [System.Text.Encoding]::ASCII.GetString($buf) -eq 'SSH-'
            }
        } catch { $ok = $false } finally { $client.Dispose() }
        if (-not $ok) { $missing.Add($port) }
    }
    return $missing.ToArray()
}

# Says, before any spec runs, that the SSH fixtures are up in WSL but out of the app's reach, and records it as the
# run's fixture state so the verdict says what it does not cover. The SSH specs skip on the same probe
# (fixtures/index.ts checkSshFixturePort) and name the reason.
function Confirm-FixturesReachableFromWindows {
    if (-not $IsWindows -and $env:OS -ne 'Windows_NT') { return }
    $missing = @(Get-FixturePortsUnreachableFromWindows)
    if ($missing.Count -eq 0) { return }
    $script:fixtureState = "unreachable from Windows: SSH fixture port(s) $($missing -join ', ') answer inside WSL but give no SSH banner at 127.0.0.1 on the Windows side, where the app connects (WSL localhost forwarding / mirrored networking)"
    Write-Host "[e2e] FIXTURES $($script:fixtureState); the SSH specs will skip naming it" -ForegroundColor Yellow
}

# Whether every fixture container is answering. Each SSH port, and the PTY container running.
function Test-FixturesUp {
    foreach ($port in 2232, 2223, 2224, 2225, 2226, 2227, 2228, 2229, 2230, 2231, 2233) {
        & wsl.exe bash -c "timeout 2 bash -c 'echo > /dev/tcp/localhost/$port' 2>/dev/null"
        if ($LASTEXITCODE -ne 0) { return $false }
    }
    return ((& wsl.exe docker inspect beagleterm-docker-fixture --format '{{.State.Running}}' 2>$null) -join '').Trim() -eq 'true'
}

# Checked before EVERY batch, not just once. A run whose fixtures went down between batches (the
# WSL VM had just booted and Docker restarted under the containers it had started) skipped every
# SSH and PTY spec after that point — visibly, but the run still ended "finished, 0 failed", with
# 34 tests it never ran. Down fixtures are set up again; a setup that fails stops the run.
function Repair-FixturesIfDown {
    if (-not $script:fixturesManaged) { return $false }
    if (Test-FixturesUp) { return $false }
    Write-Host '[e2e] fixtures are down before this batch; setting them up again' -ForegroundColor Yellow
    Invoke-FixtureSetup
    Confirm-FixturesReachableFromWindows
    return $true
}

function Invoke-FixtureSetup {
    foreach ($fixture in @(@{ Name = 'SSH Docker'; Dir = 'ssh' }, @{ Name = 'Docker PTY'; Dir = 'docker' })) {
        Write-Host "[e2e] setting up the $($fixture.Name) fixture (once for this run)" -ForegroundColor Cyan
        $code = Invoke-FixtureScript $fixture.Dir 'setup.sh'
        if ($code -ne 0) {
            if ($env:BEAGLE_E2E_ALLOW_FIXTURE_FAILURE -eq '1') {
                Write-Host "[e2e] $($fixture.Name) fixture setup failed (exit $code); continuing because BEAGLE_E2E_ALLOW_FIXTURE_FAILURE=1" -ForegroundColor Yellow
            } else {
                Stop-Run "$($fixture.Name) fixture setup failed (exit $code). Its specs would have skipped or failed for a reason that is not theirs. BEAGLE_E2E_ALLOW_FIXTURE_FAILURE=1 runs without it."
            }
        }
    }
}

function Get-FailedTests($Suite, [string]$File) {
    # Walks playwright's JSON report: suites nest (file > describe > ...), specs hold tests.
    # Absent arrays come back from ConvertFrom-Json as $null, and @($null) is ONE element:
    # unfiltered, a leaf suite recursed into "its" null child without end.
    if ($null -eq $Suite) { return }
    $file = if ($Suite.file) { $Suite.file } else { $File }
    foreach ($spec in @($Suite.specs | Where-Object { $null -ne $_ })) {
        if ($spec.ok) { continue }
        $result = @($spec.tests | ForEach-Object { $_.results } | Where-Object { $_ }) | Select-Object -Last 1
        $message = if ($result.error.message) { ($result.error.message -replace "`e\[[0-9;]*m", '' -split "`n")[0] } else { $null }
        [pscustomobject]@{
            file       = $file
            title      = $spec.title
            durationMs = [int]$result.duration
            error      = $message
        }
    }
    foreach ($child in @($Suite.suites | Where-Object { $null -ne $_ })) { Get-FailedTests $child $file }
}

function Get-TestTimings($Suite, [string]$File) {
    # Same walk as Get-FailedTests, every spec: the last attempt's duration and status.
    if ($null -eq $Suite) { return }
    $file = if ($Suite.file) { $Suite.file } else { $File }
    foreach ($spec in @($Suite.specs | Where-Object { $null -ne $_ })) {
        $result = @($spec.tests | ForEach-Object { $_.results } | Where-Object { $_ }) | Select-Object -Last 1
        if ($null -eq $result) { continue }
        [pscustomobject]@{ file = $file; title = $spec.title; status = $result.status; durationMs = [int]$result.duration }
    }
    foreach ($child in @($Suite.suites | Where-Object { $null -ne $_ })) { Get-TestTimings $child $file }
}

# ── Run ──────────────────────────────────────────────────────────────────────────────────

Write-DistroNotice
Reset-DistroDaemonData $run.runId
Write-Host "[e2e] run $($run.runId)$(if ($run.shard) { " (shard $($run.shard.index)/$($run.shard.count))" }): $($specs.Count) spec files, $totalBatches batches of $batchSize, backend restarted $(if ($restartMode -eq 'auto') { 'when its session counts grow (BEAGLE_E2E_RESTART=auto)' } else { 'between each' }); journal in $runDir" -ForegroundColor Cyan
if ($lanes -gt 1) {
    $parallelBatches = @($plan | Where-Object { $_.workers -gt 1 })
    $parallelSpecs = [int]($parallelBatches | ForEach-Object { @($_.specs).Count } | Measure-Object -Sum).Sum
    Write-Host "[e2e] $lanes lanes: $parallelSpecs spec(s) in $($parallelBatches.Count) batch(es) $lanes-wide, then $($specs.Count - $parallelSpecs) serial spec(s) on lane 0 (Get-SerialReason)" -ForegroundColor Cyan
}

# A batch voided by its infrastructure is in the journal as evidence, not as a result: it is
# not "done", so this run (or a resume) runs it again.
$done = @{}
foreach ($b in Read-Batches $runDir) { if (-not $b.infrastructure) { $done[[int]$b.batch] = $b } }

if ($why = Confirm-Frontends) { Stop-Run $why }

# Before anything slow. A checkout whose tests/playwright was never installed (any fresh
# worktree) spent ~20 minutes on fixture setup and then aborted batch 1 with "playwright exited
# 1 ... without writing a report" — the cause, "playwright is not recognized", was only on the
# console of a detached run.
$playwrightBin = Join-Path $playwrightDir 'node_modules/.bin/playwright'
if (-not ((Test-Path $playwrightBin) -or (Test-Path "$playwrightBin.cmd"))) {
    Stop-Run "playwright is not installed in $playwrightDir - install it once with: cd tests/playwright; pnpm install --frozen-lockfile"
}

# From here to the end the run owns its fixtures, and `finally` removes them on every way out:
# done, failed, Stop-Run's exit 2, an exception, Ctrl+C. (The body is left at this indentation.)
try {
# A resume is a new process with a new root: what the run it resumes left is swept as its own.
Enter-RunTemp "e2e-$($run.runId)"
$fixtureStart = Get-Date
[void](Initialize-Fixtures)
$run | Add-Member -NotePropertyName fixtures -NotePropertyValue $script:fixtureState -Force
# How long the fixtures took to set up (0 when no spec needed them): the journal's own measure of setup cost.
$run | Add-Member -NotePropertyName fixtureSeconds -NotePropertyValue ([math]::Round(((Get-Date) - $fixtureStart).TotalSeconds)) -Force
if ($run.fixtureSeconds -gt 0) { Write-Host ("[e2e] fixture setup took {0:n0}s" -f $run.fixtureSeconds) -ForegroundColor DarkGray }
Write-Run $runDir $run

Set-Location $playwrightDir
$firstBatch = $true
for ($n = 1; $n -le $totalBatches; $n++) {
    if ($done.ContainsKey($n)) { continue }
    $batch = @($plan[$n - 1].specs)
    $workers = [int]$plan[$n - 1].workers

    $freeStart = Wait-ForMemory
    if ($why = Confirm-Frontends) { Stop-Run "before batch ${n}: $why" }
    # Before the backend restart below: setup restarts the containers under any connection a
    # backend holds, and the backend this batch gets must come up against fixtures that are up.
    $fixturesRestarted = Repair-FixturesIfDown

    # Every batch starts on a fresh backend — the first one too: it follows fixture setup,
    # and whatever the backend was doing before this run is not this run's to inherit.
    # (Under BEAGLE_E2E_RESTART=auto, later batches only when the counts grew; see above.)
    $cap = if ($firstBatch) { $null } else { Get-BackendCapacity }
    if ($firstBatch -or $fixturesRestarted -or (Test-RestartNeeded $cap)) {
        $why = if ($firstBatch) { 'start of run' } elseif ($fixturesRestarted) { 'fixtures were set up again' } else { Get-RestartReason $cap }
        if (-not (Restart-Backend $why)) {
            # Once more before giving up: a restart can lose a race with the port's last holder.
            if (-not (Restart-Backend 'did not come back healthy; second attempt')) {
                Stop-Run "the backend did not come back healthy before batch $n (two attempts, 5 min each). Log: $(Get-BackendFailure $E2eInstance)"
            }
        }
        Clear-OrphanedDeployLocks
        $script:capacityAtRestart = Get-BackendCapacity
    } else {
        Write-Host "[e2e] backend kept (BEAGLE_E2E_RESTART=auto): $(Get-RestartReason $cap)" -ForegroundColor DarkGray
    }
    $firstBatch = $false

    $loadStart = Get-HostLoad
    Write-Host "[e2e] batch $n/$totalBatches ($freeStart GB free, $(Format-HostLoad $loadStart)$(if ($workers -gt 1) { ", $workers workers" })): $($batch -join ' ')" -ForegroundColor Cyan
    # playwright.config.ts reads it: the worker count, and each worker's lane.
    if ($workers -gt 1) { $env:BEAGLE_E2E_WORKERS = "$workers" } else { Remove-Item Env:BEAGLE_E2E_WORKERS -ErrorAction SilentlyContinue }
    $json = Join-Path $runDir "batch-$n.json"
    Remove-Item $json -ErrorAction SilentlyContinue
    $env:PLAYWRIGHT_JSON_OUTPUT_NAME = $json
    $began = Get-Date
    # A failure keeps its trace (page, console, WebSocket frames) beside its page snapshot: one that comes once in
    # 25 runs has to explain itself the time it does. A test that passes leaves none.
    & $pnpm exec playwright test '--reporter=./fixtures/agent-refusals-reporter.ts,list,json' '--trace=retain-on-failure' @batch
    $exit = $LASTEXITCODE
    Remove-Item Env:BEAGLE_E2E_COLD_FRONTEND -ErrorAction SilentlyContinue # warm from here on
    $minutes = [math]::Round(((Get-Date) - $began).TotalMinutes, 1)
    $loadEnd = Get-HostLoad
    Write-Host "[e2e] batch $n took $minutes min ($(Format-HostLoad $loadEnd))" -ForegroundColor DarkGray

    $record = [ordered]@{
        batch = $n; specs = $batch; workers = $workers; exitCode = $exit; minutes = $minutes
        passed = $null; failed = $null; skipped = $null; flaky = $null; didNotRun = 0
        freeGbStart = $freeStart; freeGbEnd = (Get-FreeGb); endedAt = (Get-Date).ToString('o'); failures = @()
        loadStart = $loadStart; loadEnd = $loadEnd
        infrastructure = $null; restartMode = $restartMode
        capacityAtRestart = $script:capacityAtRestart; capacityAfter = (Get-BackendCapacity)
    }
    # A server that is down at the end of a failing batch went down DURING it, and from that
    # point on the batch was measuring the outage. Its failures are not test results.
    if ($exit -ne 0) {
        $lost = @()
        if (-not (Test-Url $frontendUrl))   { $lost += "frontend (:$frontendPort)" }
        if (-not (Test-Url $backendHealth)) { $lost += 'backend (:5280)' }
        if ($workers -gt 1) {
            foreach ($l in Get-ExtraLanes $workers) {
                if (-not (Test-Url "http://127.0.0.1:$($l.FrontendPort)/")) { $lost += "lane $($l.Index) frontend (:$($l.FrontendPort))" }
                if (-not (Test-Url "http://127.0.0.1:$($l.BackendPort)/health")) { $lost += "lane $($l.Index) backend (:$($l.BackendPort))" }
            }
        }
        if ($lost) { $record.infrastructure = "$($lost -join ' and ') went down during the batch" }
    }
    if (Test-Path $json) {
        $report = Get-Content $json -Raw | ConvertFrom-Json
        $record.passed  = $report.stats.expected
        $record.failed  = $report.stats.unexpected
        $record.skipped = $report.stats.skipped
        $record.flaky   = $report.stats.flaky
        $failures = @($report.suites | Where-Object { $null -ne $_ } | ForEach-Object { Get-FailedTests $_ $null })
        $record.failures = $failures
        # A test that "failed" in a few milliseconds did not run: that is a failed beforeAll —
        # a cold fixture or a backend that can no longer build sessions — not the test's verdict.
        $record.didNotRun = @($failures | Where-Object { $_.durationMs -lt 5 }).Count
        foreach ($f in @($failures | Where-Object { -not $record.infrastructure })) {
            [ordered]@{ runId = $run.runId; commit = $run.commit; dirty = $run.dirty; batch = $n; at = $record.endedAt
                        file = $f.file; title = $f.title; durationMs = $f.durationMs; error = $f.error } |
                ConvertTo-Json -Compress | Add-Content -Path (Join-Path $e2eRoot 'failures.jsonl') -Encoding utf8
        }
        # Timings survive the report: one line per test into test-results/e2e/timings.jsonl, green
        # batches included — the green ones are the trend worth reading (scripts/test-timings.ps1).
        try {
            foreach ($t in @($report.suites | Where-Object { $null -ne $_ } | ForEach-Object { Get-TestTimings $_ $null })) {
                [ordered]@{ runId = $run.runId; commit = $run.commit; batch = $n; file = $t.file; title = $t.title
                            status = $t.status; durationMs = $t.durationMs } |
                    ConvertTo-Json -Compress | Add-Content -Path (Join-Path $e2eRoot 'timings.jsonl') -Encoding utf8
            }
        } catch { Write-Host "[e2e] could not record timings: $($_.Exception.Message)" -ForegroundColor DarkGray }
        # Retention by outcome, as for the unit tiers: a green batch's report is noise, a red
        # one's is the evidence.
        if ($exit -eq 0) { Remove-Item $json -ErrorAction SilentlyContinue }
        else {
            # The report names each failure's page snapshot (error-context.md) under playwright's
            # own output dir, which the NEXT playwright process empties, the following batch or any
            # rerun. A failure that would not reproduce alone (slash-commands-wsl's /edit, first
            # spec after a backend restart) had lost its snapshot by the time anyone looked.
            $artifacts = Join-Path $playwrightDir 'test-results'
            try { Save-E2eArtifacts $artifacts $runDir $n | ForEach-Object { Write-Host "[e2e] $_" -ForegroundColor DarkGray } }
            catch { Write-Host "[e2e] could not keep batch $n's failure artifacts: $($_.Exception.Message)" -ForegroundColor DarkGray }
        }
    } elseif ($exit -ne 0) {
        # No report at all: playwright itself did not get as far as running tests.
        Stop-Run "playwright exited $exit in batch $n without writing a report (config, global setup or a crash) - nothing in this batch ran"
    }
    ([pscustomobject]$record) | ConvertTo-Json -Compress -Depth 5 | Add-Content -Path (Join-Path $runDir 'batches.jsonl') -Encoding utf8
    if ($record.infrastructure) {
        Stop-Run "$($record.infrastructure) (batch $n, $($record.failed) failure(s) discarded as not test results). The batch will run again on resume."
    }
    $done[$n] = [pscustomobject]$record

    if ($record.didNotRun -gt 0) {
        Write-Host "[e2e] batch $n`: $($record.didNotRun) test(s) failed in under 5ms - a failed beforeAll, not tests that ran" -ForegroundColor Yellow
    }
    Write-Host "[e2e] batch $n/$totalBatches exit $exit in $minutes min: passed $($record.passed) failed $($record.failed) skipped $($record.skipped)" -ForegroundColor $(if ($exit -eq 0) { 'Green' } else { 'Red' })
}

Stop-DockerDistroKeepAlive
$failedBatches = @($done.Values | Where-Object { $_.exitCode -ne 0 })
$run.state = 'done'
$run.endedAt = (Get-Date).ToString('o')
Write-Run $runDir $run

$sum = { param($field) ($done.Values | ForEach-Object { [int]$_.$field } | Measure-Object -Sum).Sum }
Write-Host "[e2e] run $($run.runId) finished: passed $(& $sum 'passed') failed $(& $sum 'failed') skipped $(& $sum 'skipped') across $totalBatches batches" -ForegroundColor $(if ($failedBatches) { 'Red' } else { 'Green' })
# 'not needed' is no gap in the verdict: no selected spec drives the fixtures.
if ($script:fixtureState -ne 'up' -and $script:fixtureState -notlike 'not needed*') {
    $notRun = if ($script:fixtureState -like 'unreachable*') { 'the SSH specs skipped' } else { 'the SSH and Docker-PTY specs did not run' }
    Write-Host "[e2e] FIXTURES $($script:fixtureState): $notRun, so this verdict does not cover them" -ForegroundColor Yellow
}
if ($failedBatches) {
    foreach ($b in ($failedBatches | Sort-Object batch)) {
        foreach ($f in @($b.failures)) { Write-Host "  x batch $($b.batch): $($f.file) > $($f.title)" -ForegroundColor Red }
    }
    Write-Host "[e2e] $($failedBatches.Count) of $totalBatches batches failed; reports kept in $runDir" -ForegroundColor Red
    exit 1
}
exit 0
} finally {
    if ($script:fixturesManaged) { Remove-RunFixtures }
    if ($lanes -gt 1) { Stop-LaneStacks }
    Exit-RunTemp
}
