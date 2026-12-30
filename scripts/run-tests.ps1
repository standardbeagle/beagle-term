# Test runner wrapper that leaves a PERSISTENT, DETAILED record of every failure.
#
# Why this exists: a single failing test in one `tman gate` run out of five could not be
# attributed afterwards, because the only record was console scrollback that had already been
# truncated. A flake you cannot name is a flake you cannot fix — and the run that produced it is
# gone by the time you know you needed it.
#
# Two artifacts, with different lifetimes:
#
#   test-results/failures.jsonl        append-only index, one JSON record per failed test, across
#                                      every run forever. Greppable: `Select-String Foo` answers
#                                      "has this ever failed, and how often".
#   test-results/runs/<runId>.*        the runner's own full output (TRX / vitest JSON) with
#                                      complete messages and stack traces.
#
# Retention is by OUTCOME, not by age: a run that passed has worthless artifacts and is deleted
# immediately, a run that failed keeps them indefinitely. Growth is therefore bounded by how many
# failures you actually have, so nothing has to be pruned on a timer and no failure detail is
# ever aged out from under an investigation.
#
# Exit code is the runner's own, unchanged — this must be transparent to callers or `tman gate`
# stops being a gate.

# Arguments are taken positionally from $args rather than through a param() block ON PURPOSE.
# The runner arguments contain tokens like `--filter` and `--dir`, and PowerShell's parameter
# binder tries to match anything leading with a dash against the script's own parameters —
# `--` alone is fatal ("the parameter name '' is ambiguous"). A script with no declared
# parameters puts every token in $args untouched, which is the only reliable way to forward an
# arbitrary command line through `pwsh -File`.
#
#   scripts/run-tests.ps1 <runner> <label> <runner args...>
#
#   runner  dotnet | vitest
#   label   recorded with each failure so the journal says which suite produced it
#           (gate vs test vs testf answer different questions about the same failing test)

if ($args.Count -lt 2) {
    Write-Error "usage: run-tests.ps1 <dotnet|vitest> <label> <runner args...>"
    exit 2
}

$Runner = [string]$args[0]
$Label = [string]$args[1]
$RunnerArgs = @($args[2..($args.Count - 1)])

if ($Runner -ne 'dotnet' -and $Runner -ne 'vitest') {
    Write-Error "unknown runner '$Runner' (expected dotnet or vitest)"
    exit 2
}

$ErrorActionPreference = 'Stop'

$repo = Split-Path $PSScriptRoot -Parent
$resultsDir = Join-Path $repo 'test-results'
$runsDir = Join-Path $resultsDir 'runs'
$journal = Join-Path $resultsDir 'failures.jsonl'
# One line per run, GREEN RUNS INCLUDED. failures.jsonl alone cannot prove a flake: a test that
# failed once might be broken or might be flaky, and the difference is a pass of the same commit,
# which used to leave no trace at all. scripts/flake-report.ps1 joins the two.
$runsJournal = Join-Path $resultsDir 'runs.jsonl'

New-Item -ItemType Directory -Force -Path $runsDir | Out-Null

# Which tree this run tested. A failure is only attributable to a commit when the tree was clean;
# on a dirty tree it may belong to the uncommitted edit, so the flake report ignores those.
$commit = $null
$dirty = $null
try {
    $commit = (& git -C $repo rev-parse HEAD 2>$null)
    $dirty = [bool](& git -C $repo status --porcelain --untracked-files=no 2>$null)
} catch { }

# --- runs that never finished ------------------------------------------------------------
#
# A run that is killed from OUTSIDE this script — tman's max-time, a closed terminal, a crashed
# session — dies with this process, so nothing after `dotnet` returns ever executes and the run
# used to vanish without a record. That is exactly how the full suite hung for 15 minutes at a
# time with nothing in failures.jsonl to show for it. Each run therefore leaves a sentinel for its
# whole duration; the next invocation finds any whose owner is gone and records them.
foreach ($stale in @(Get-ChildItem -Path $runsDir -Filter '*.running.json' -ErrorAction SilentlyContinue)) {
    try {
        $s = Get-Content $stale.FullName -Raw | ConvertFrom-Json
        if (Get-Process -Id ([int]$s.pid) -ErrorAction SilentlyContinue) { continue }  # still running
        $record = [ordered]@{
            runId    = $s.runId
            at       = $s.startedAt
            runner   = $s.runner
            label    = $s.label
            exitCode = $null
            commit   = $s.commit
            dirty    = $s.dirty
            test     = '(run killed before completion)'
            message  = "The run's wrapper (pid $($s.pid)) was killed before the runner returned - no result was ever written. Typically tman's max-time on a hung run; its console output is in .tman/$($s.label).log if tman started it."
            stack    = ''
            durationMs = $null
            artifact = $null
        }
        Add-Content -Path $journal -Value ($record | ConvertTo-Json -Compress -Depth 6)
        Write-Host "Recorded run $($s.runId) that was killed before completion -> $journal" -ForegroundColor Yellow
    } catch {
        Write-Host "Could not read stale run sentinel $($stale.Name): $($_.Exception.Message)" -ForegroundColor Yellow
    }
    Remove-Item $stale.FullName -Force -ErrorAction SilentlyContinue
}

$startedAt = Get-Date
# Sortable id with a short random suffix: two runs can start inside the same second (the gate and
# a focused run in parallel), and a collision would have one overwrite the other's evidence.
$runId = '{0}-{1}' -f $startedAt.ToString('yyyyMMdd-HHmmss'), (Get-Random -Maximum 0xFFFF).ToString('x4')

# Print it as the run starts. A green run deletes its TRX below, so its id was previously
# unobservable anywhere — the one case where a reader needs to cite "which run passed" had no
# id to cite. Failures keep theirs, but the passing half of a flake investigation is exactly the
# evidence that was missing.
Write-Host "runId: $runId" -ForegroundColor DarkGray
# Test-side records (perf budget overruns, test-results/perf-budgets.jsonl) carry it, so they join
# this run's record.
$env:BEAGLE_TEST_RUN_ID = $runId

$sentinel = Join-Path $runsDir "$runId.running.json"
[ordered]@{
    runId = $runId; pid = $PID; runner = $Runner; label = $Label
    startedAt = $startedAt.ToString('o'); commit = $commit; dirty = $dirty
} | ConvertTo-Json -Compress | Set-Content -Path $sentinel

# --- resources ---------------------------------------------------------------------------
# The machine's load for the length of the run (scripts/test-resources.ps1): CPU split into this
# run's process tree and everything else, memory, load, and what the scheduler (BeagleTerm fleet or
# tman) had booked beside it. scripts/perf-budgets.ps1 reads it to tell a slow test from a busy
# machine. A side process, never in the run's way: if it cannot start, the run goes on unsampled.
$resources = Join-Path $runsDir "$runId.resources.jsonl"
# This run's own folder for what the blame collector and vstest write. They used to go straight into
# runs/, told apart by creation time, so a green run that overlapped a hung one in the same checkout
# deleted the hung one's evidence and a failing run claimed it.
$blameRoot = Join-Path $runsDir "$runId.blame"
$sampler = $null
if ($env:BEAGLE_TEST_RESOURCES -ne 'off') {
    try {
        $samplerArgs = @('-NoProfile', '-File', (Join-Path $PSScriptRoot 'test-resources.ps1'),
            '-RunId', $runId, '-WatchPid', $PID, '-RootPid', $PID, '-Out', $resources)
        $hidden = if ($IsWindows) { @{ WindowStyle = 'Hidden' } } else { @{} }  # -WindowStyle is Windows-only
        $sampler = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList $samplerArgs -PassThru `
            -ErrorAction Stop @hidden
    } catch {
        Write-Host "run-tests: resource sampler did not start ($($_.Exception.Message)); the run is unsampled" -ForegroundColor DarkGray
    }
}

# --- temp root ---------------------------------------------------------------------------
# Everything the test host puts in temp goes under one root for this run (scripts/run-temp.ps1),
# removed in the `finally` at the end, pass or fail; roots of earlier runs that were killed are
# swept here once their owner is gone. The test host reads BEAGLE_TEST_TEMP_ROOT (TestTemp.Root);
# TEMP itself is left alone, because socket paths and daemon discovery are derived from it.
. (Join-Path $PSScriptRoot 'run-temp.ps1')
try { [void](Clear-StaleRunTempRoots) } catch { Write-Host "run-temp: sweep failed: $($_.Exception.Message)" -ForegroundColor Yellow }
$runTemp = New-RunTempRoot $runId "tests-$Label"
if ($runTemp) { $env:BEAGLE_TEST_TEMP_ROOT = $runTemp }

# From here to the end the run owns $runTemp (the body is left at this indentation).
try {

# --- run ---------------------------------------------------------------------------------

$artifacts = @()
$watchdogFired = $false

if ($Runner -eq 'dotnet') {
    $trx = Join-Path $runsDir "$runId.trx"
    $artifacts += $trx
    # Hang guard, innermost layer: vstest's blame collector kills a test host that has made no
    # progress for this long and reports the tests in flight, so a hang becomes a NAMED failure
    # instead of a silent run. The timer is inactivity, not duration — it restarts on every test
    # start/finish — so it only has to exceed the slowest single test (a cold WSL connect, 180s),
    # not the suite. It also catches "every test finished but the host never exits". Dump type
    # mini: thread stacks only, written only when a run hangs. It was none, on the grounds that a
    # stuck await shows no useful frame; then one test hung twice in a day with every await in it
    # bounded, and nothing was left to say which call had blocked. BEAGLE_TEST_HANG_DUMP=none|full.
    $hangTimeout = if ($env:BEAGLE_TEST_HANG_TIMEOUT) { $env:BEAGLE_TEST_HANG_TIMEOUT } else { '4m' }
    $hangDump = if ($env:BEAGLE_TEST_HANG_DUMP) { $env:BEAGLE_TEST_HANG_DUMP } else { 'mini' }
    # --results-directory is passed as well: without it the TRX lands next to the csproj even
    # when LogFileName is absolute on some SDK versions.
    # A unit-test build needs the test project and its project references, nothing else. Without
    # these the GUI project's BeforeBuild targets ran for every gate: two linux `dotnet publish`
    # runs of the session-server payload after any server-side edit (121s measured of a 155s
    # build), `pnpm install` + `vite build` after any frontend edit (~45s), and the local-daemon
    # build of the SessionServer (now the same project instance as the test project's own
    # reference — it used to be a second, concurrent build of that subtree). No unit test
    # reads a fresh payload or the real wwwroot (the payload-packaging tests read whatever is
    # already there and skip without it). The dev backend and E2E build without these flags, and
    # the fixture setup refuses a stale payload, so nothing that deploys can go stale silently.
    # BEAGLE_TEST_FULL_BUILD=1 restores the old behaviour.
    $buildArgs = if ($env:BEAGLE_TEST_FULL_BUILD -eq '1') { @() } else { @('-p:SkipSessionServer=true', '-p:SkipFrontend=true') }

    # Skip restore + build when no input changed since the last run that got as far as running
    # tests. A rerun after reading a failure, or a second filter against the same tree, is the
    # common case in the edit loop, and `dotnet test` otherwise pays restore and an incremental
    # build across six projects (~8-15s) to discover there is nothing to do. The stamp holds the
    # newest input mtime seen BEFORE that build, so an edit made while it ran still rebuilds next
    # time; git checkouts and stash pops write fresh mtimes, so they rebuild too. Anything outside
    # the scanned roots that a build reads (a NuGet cache change, an SDK update) is not seen —
    # BEAGLE_TEST_FORCE_BUILD=1 is the escape.
    $buildStamp = Join-Path $resultsDir 'last-build.json'
    $buildKey = ($buildArgs -join ' ')
    $newestInput = $null
    try {
        $skipDirs = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        # wwwroot is the frontend build's output; with SkipFrontend no unit test build reads it.
        foreach ($d in 'bin', 'obj', 'node_modules', '.git', 'BeagleTerm.Frontend', 'wwwroot', 'TestResults') { [void]$skipDirs.Add($d) }
        $max = [datetime]::MinValue
        $stack = [Collections.Generic.Stack[string]]::new()
        foreach ($root in 'src', 'tests/BeagleTerm.Tests', 'third_party') {
            $p = Join-Path $repo $root
            if (Test-Path $p) { $stack.Push($p) }
        }
        foreach ($f in @(Get-ChildItem -Path (Join-Path $repo '*') -File -Include '*.props', '*.targets', '*.sln', 'global.json', 'NuGet.config' -ErrorAction SilentlyContinue)) {
            if ($f.LastWriteTimeUtc -gt $max) { $max = $f.LastWriteTimeUtc }
        }
        while ($stack.Count -gt 0) {
            $dir = $stack.Pop()
            foreach ($f in [IO.Directory]::EnumerateFiles($dir)) {
                $t = [IO.File]::GetLastWriteTimeUtc($f)
                if ($t -gt $max) { $max = $t }
            }
            foreach ($s in [IO.Directory]::EnumerateDirectories($dir)) {
                if (-not $skipDirs.Contains([IO.Path]::GetFileName($s))) { $stack.Push($s) }
            }
        }
        # Ticks, not an ISO string: ConvertFrom-Json turns an ISO string back into a DateTime,
        # which then never compares equal to the string.
        $newestInput = [string]$max.Ticks
    } catch {
        Write-Host "run-tests: could not scan build inputs ($($_.Exception.Message)) - building" -ForegroundColor DarkGray
    }
    $noBuild = $false
    if ($newestInput -and $env:BEAGLE_TEST_FORCE_BUILD -ne '1' -and (Test-Path $buildStamp)) {
        try {
            $stamp = Get-Content $buildStamp -Raw | ConvertFrom-Json
            $noBuild = ([string]$stamp.newestInput -eq $newestInput) -and ($stamp.buildKey -eq $buildKey)
        } catch { }
    }
    if ($noBuild) {
        Write-Host "run-tests: no input changed since the last build - --no-build (BEAGLE_TEST_FORCE_BUILD=1 to override)" -ForegroundColor DarkGray
        $buildArgs = @('--no-build', '--no-restore')
    }

    # The booking, when a fleet runner gave one (scripts/fleet-cores.ps1): -m:N holds the build's MSBuild
    # nodes to it, xUnit runs two tests per core (up to 8), and every .NET process below sees N processors.
    # Nothing when unset: a developer's machine runs exactly as before.
    . (Join-Path $PSScriptRoot 'fleet-cores.ps1')

    # Parallelism: xunit.runner.json pins maxParallelThreads (0.5x) for everyone. A fleet booking replaces
    # it with a count of its own; BEAGLE_TEST_THREADS (same forms: "6", "0.75x") is the measurement override
    # and wins over both, through runsettings.
    $runSettings = @(Get-FleetXunitSettings)
    if ($env:BEAGLE_TEST_THREADS) { $runSettings = @("xUnit.MaxParallelThreads=$($env:BEAGLE_TEST_THREADS)") }
    if ($runSettings.Count -gt 0) { $runSettings = @('--') + $runSettings }

    $allArgs = @($RunnerArgs) + $buildArgs + @(Get-FleetMsBuildArgs) + @(
        '--logger', "trx;LogFileName=$trx",
        '--results-directory', $blameRoot,
        '--blame-hang', '--blame-hang-timeout', $hangTimeout, '--blame-hang-dump-type', $hangDump
    ) + $runSettings

    # Hang guard, second layer: our own deadline, set BELOW tman's max-time so that this script is
    # the one that stops the run and therefore still gets to record it. tman kills only its direct
    # child; dotnet -> vstest.console -> testhost then survive as orphans, which is why this kills
    # the whole tree itself. ArgumentList (not a joined string) because the filter carries & ! ~.
    # 25m: the suite ends with the tests that run alone, which a larger booking does not shorten. On
    # the 6-core machine that part took about 8 of a finished run's 13-14 minutes, so a busy first
    # part alone passed 17m: four runs with no failed test were stopped there in one day. A stall is
    # not what this waits for: blame ends the run after $hangTimeout without progress.
    $watchdog = if ($env:BEAGLE_TEST_WATCHDOG) { [TimeSpan]::Parse($env:BEAGLE_TEST_WATCHDOG) } else { [TimeSpan]::FromMinutes(25) }
    $psi = [System.Diagnostics.ProcessStartInfo]::new('dotnet')
    foreach ($a in $allArgs) { $psi.ArgumentList.Add([string]$a) }
    $psi.UseShellExecute = $false
    $psi.WorkingDirectory = (Get-Location).Path
    $proc = [System.Diagnostics.Process]::Start($psi)
    if ($proc.WaitForExit([int]$watchdog.TotalMilliseconds)) {
        $proc.WaitForExit()  # the parameterless overload also drains redirected/inherited output
        $exit = $proc.ExitCode
    } else {
        $watchdogFired = $true
        Write-Host "run-tests: no result after $watchdog - killing the runner's process tree" -ForegroundColor Red
        try { $proc.Kill($true) } catch { }
        $exit = 124
    }
    # A TRX means the build succeeded and tests ran (pass or fail) — the outputs match the inputs
    # scanned above. No TRX (build error, killed) leaves the old stamp, so the next run builds.
    if ($newestInput -and -not $noBuild -and (Test-Path $trx)) {
        [ordered]@{ newestInput = $newestInput; buildKey = $buildKey; at = (Get-Date).ToString('o') } |
            ConvertTo-Json -Compress | Set-Content -Path $buildStamp
    }
} else {
    $json = Join-Path $runsDir "$runId.vitest.json"
    $artifacts += $json
    # default reporter keeps the console output humans read; the json reporter is the record.
    $allArgs = @($RunnerArgs) + @(
        '--reporter=default', '--reporter=json', "--outputFile.json=$json"
    )
    # The console is kept too: vitest exits 1 for an unhandled error or rejection raised outside
    # any test, and the json reporter has no field for one — it says success:true, every test
    # passed. Those runs were recorded as "exited 1 with no failed test results parsed" with
    # nothing to say what had been thrown (deleted on a green run like every other artifact).
    $consoleLog = Join-Path $runsDir "$runId.vitest.log"
    $artifacts += $consoleLog
    & pnpm @allArgs 2>&1 | Tee-Object -FilePath $consoleLog | Out-Host
    $exit = $LASTEXITCODE
}

$finishedAt = Get-Date

if ($sampler -and -not $sampler.HasExited) { try { $sampler.Kill() } catch { } }
# Kept while something needs it: a perf budget overrun of this run (perf-budgets.ps1 classifies it
# from these samples) or a failure. A green run with no overrun has nothing to explain.
$overranHere = $false
$budgetFile = if ($env:BEAGLE_PERF_BUDGET_FILE -and $env:BEAGLE_PERF_BUDGET_FILE -ne 'off') { $env:BEAGLE_PERF_BUDGET_FILE }
              else { Join-Path $resultsDir 'perf-budgets.jsonl' }
if (Test-Path $budgetFile) { $overranHere = [bool](Select-String -Path $budgetFile -SimpleMatch "`"runId`":`"$runId`"" -Quiet) }
if (-not $overranHere -and $Label -ne 'budget-check' -and (Test-Path $resources)) { $artifacts += $resources }

# The blame collector writes Sequence_*.xml (the tests in the order they STARTED, each marked
# Completed or not) into a GUID directory under this run's own $blameRoot. When the host is killed for
# hanging, the ones not completed are what was in flight — the name the hang record needs. The last
# entries are not: a test that hangs early is thousands of lines above the end of a parallel run,
# and the record then named five tests that had passed.
$blameDirs = @(Get-ChildItem -Path $blameRoot -Directory -ErrorAction SilentlyContinue)
if ($blameDirs.Count -gt 0 -and -not (Get-ChildItem -Path $blameRoot -Recurse -File -ErrorAction SilentlyContinue)) {
    # A run that ended by itself leaves only empty folders here.
    Remove-Item $blameRoot -Recurse -Force -ErrorAction SilentlyContinue
    $blameDirs = @()
}
$sequenceFiles = @($blameDirs | ForEach-Object { Get-ChildItem -Path $_.FullName -Filter 'Sequence_*.xml' -ErrorAction SilentlyContinue })
$dumpFiles = @($blameDirs | ForEach-Object { Get-ChildItem -Path $_.FullName -Filter '*.dmp' -ErrorAction SilentlyContinue })
if ($dumpFiles.Count -gt 0) {
    # The TRX logger copies every attachment to <user>_<host>_<time>/In beside the TRX as well (no
    # <user> where the runner has none, so the name starts with _); a dump is 100 MB and up, so the
    # copy goes. Matched by name, which holds the process id and the time and so is this run's alone;
    # the copy is sometimes called <name>[1].dmp. Dumps are the one artifact kept by count, not for
    # ever: the newest $keepDumps hung runs keep theirs, and an older run keeps its record, its TRX
    # and its sequence file.
    $keepDumps = 3
    $dumpNames = @($dumpFiles.Name)
    foreach ($copies in @(Get-ChildItem -Path $runsDir -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike '*.blame' })) {
        Get-ChildItem -Path $copies.FullName -Filter '*.dmp' -Recurse -ErrorAction SilentlyContinue |
            Where-Object { ($_.Name -replace '\[\d+\]\.dmp$', '.dmp') -in $dumpNames } |
            ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue }
    }
    $oldDumps = @(Get-ChildItem -Path $runsDir -Directory -Filter '*.blame' -ErrorAction SilentlyContinue |
        ForEach-Object { Get-ChildItem -Path $_.FullName -Filter '*.dmp' -Recurse -ErrorAction SilentlyContinue } |
        Group-Object DirectoryName | Sort-Object { ($_.Group | Measure-Object LastWriteTimeUtc -Maximum).Maximum } -Descending |
        Select-Object -Skip $keepDumps | ForEach-Object { $_.Group })
    foreach ($o in $oldDumps) {
        Write-Host "run-tests: removed the dump of an older hung run (the newest $keepDumps are kept): $($o.FullName)" -ForegroundColor DarkGray
        Remove-Item -LiteralPath $o.FullName -Force -ErrorAction SilentlyContinue
    }
    foreach ($f in $dumpFiles) {
        Write-Host "Stacks of the hung run: dotnet-dump analyze '$($f.FullName)' -c 'clrstack -all' -c exit" -ForegroundColor Yellow
    }
}

function Get-InFlightTests {
    $names = @()
    foreach ($f in $sequenceFiles) {
        try {
            [xml]$seq = Get-Content $f.FullName -Raw
            $tests = @($seq.SelectNodes("//*[local-name()='Test']"))
            $open = @($tests | Where-Object { $_.GetAttribute('Completed') -eq 'False' })
            # No mark at all (another collector version): the last started is the best guess left.
            if ($open.Count -eq 0 -and -not ($tests | Where-Object { $_.HasAttribute('Completed') })) {
                $open = @($tests | Select-Object -Last 5)
            }
            # Start order, so the first are the ones that have been open longest.
            $names += @($open | Select-Object -First 20 | ForEach-Object { $_.GetAttribute('Name') })
        } catch { }
    }
    return $names
}

# --- extract failures --------------------------------------------------------------------

function Get-TrxFailures {
    param([string]$Path)
    if (-not (Test-Path $Path)) { return @() }

    # Selected by local-name so the TRX namespace cannot break parsing when the SDK changes it.
    [xml]$doc = Get-Content $Path -Raw
    $results = $doc.SelectNodes("//*[local-name()='UnitTestResult']")
    if (-not $results) { return @() }

    $failures = @()
    foreach ($r in $results) {
        if ($r.outcome -ne 'Failed') { continue }
        $msg = $r.SelectSingleNode(".//*[local-name()='Message']")
        $trace = $r.SelectSingleNode(".//*[local-name()='StackTrace']")
        $failures += [pscustomobject]@{
            test    = $r.testName
            message = if ($msg) { $msg.InnerText } else { '' }
            stack   = if ($trace) { $trace.InnerText } else { '' }
            durationMs = $null
        }
    }

    # A crashed test host never produces a Failed UnitTestResult for the test that killed it —
    # the whole run just stops. vstest records what happened in ResultSummary/RunInfos instead
    # ("The active test run was aborted. Reason: Test host process crashed ..."), which is the
    # only place the crash text exists once the console scrollback is gone.
    # Only when NO individual failure was parsed: xUnit also mirrors every [FAIL] and [SKIP]
    # console line into RunInfos (as Error / Warning), which would otherwise duplicate each
    # failure and record every skipped test as one. The crash case is the one with nothing else.
    # The exception is an ABORT (a blame-hang kill, a host crash): it can land in a run that also
    # has ordinary failures, and it is the only record of which test hung, so it is always kept.
    $hadTestFailures = $failures.Count -gt 0
    foreach ($info in $doc.SelectNodes("//*[local-name()='RunInfos']/*[local-name()='RunInfo']")) {
        if ($info.outcome -ne 'Error') { continue }
        $text = $info.SelectSingleNode(".//*[local-name()='Text']")
        if ($text -and $text.InnerText -match '^\[xUnit\.net [0-9:.]+\]\s+\S+ \[(FAIL|SKIP)\]') { continue }
        if ($hadTestFailures -and -not ($text -and $text.InnerText -match '(?i)abort|hang|crash')) { continue }
        $failures += [pscustomobject]@{
            test    = "(run info: $($info.outcome))"
            message = if ($text) { $text.InnerText } else { '' }
            stack   = ''
            durationMs = $null
        }
    }
    return $failures
}

function Get-VitestFailures {
    param([string]$Path)
    if (-not (Test-Path $Path)) { return @() }

    $report = Get-Content $Path -Raw | ConvertFrom-Json
    $failures = @()
    foreach ($suite in @($report.testResults)) {
        # A suite that failed to LOAD (import error, syntax error, a hung collect) has no
        # assertionResults at all — its only evidence is the suite-level message. Without this
        # branch such a run recorded "no parsed failures" and the reason was lost.
        if ($suite.status -eq 'failed' -and @($suite.assertionResults).Count -eq 0) {
            $failures += [pscustomobject]@{
                test       = "(suite failed without running tests) $($suite.name)"
                message    = [string]$suite.message
                stack      = $suite.name
                durationMs = $null
            }
            continue
        }
        foreach ($t in @($suite.assertionResults)) {
            if ($t.status -ne 'failed') { continue }
            $failures += [pscustomobject]@{
                test       = if ($t.fullName) { $t.fullName } else { $t.title }
                message    = (@($t.failureMessages) -join "`n")
                stack      = $suite.name
                durationMs = $t.duration
            }
        }
    }
    return $failures
}

# A crashed or killed host leaves a truncated TRX (or an empty JSON), and under
# $ErrorActionPreference = 'Stop' the [xml] cast / ConvertFrom-Json throws — which used to abort
# this script right here, before the run-level record below was written, and replaced the
# runner's exit code with pwsh's 1. That is precisely the case the record exists for, so a
# parse failure is itself recorded (as "no parsed failures") and never fatal.
$failures = @()
$parseError = $null
try {
    $failures = @(if ($Runner -eq 'dotnet') { Get-TrxFailures $artifacts[0] } else { Get-VitestFailures $artifacts[0] })
} catch {
    $parseError = $_.Exception.Message
    Write-Host "Could not parse $($artifacts[0]): $parseError" -ForegroundColor Yellow
    if ($exit -eq 0) { $exit = 1 }  # a run whose evidence is unreadable is not a green run
}

# --- unused code ---------------------------------------------------------------------------
#
# The gate also looks for code nobody uses (tools/lint/check-unused.mjs; hygiene.yml runs the same one). After the tests, so
# that its findings are the last thing on the screen, and as a failure of its own, so that the journal names it.
if ($Label -eq 'gate') {
    $frontend = Join-Path $repo 'src/BeagleTerm.Frontend'
    try {
        # Only when it is missing: a unit test build does not install the frontend's packages.
        if (-not (Test-Path (Join-Path $frontend 'node_modules/knip'))) { & pnpm --dir $frontend install --frozen-lockfile | Out-Host }
        $said = @(& node (Join-Path $repo 'tools/lint/check-unused.mjs') 2>&1 | ForEach-Object { [string]$_ })
        $unusedExit = $LASTEXITCODE
    } catch {
        $said = @("The check could not run: $($_.Exception.Message)")
        $unusedExit = 2
    }
    Write-Host ($said -join "`n") -ForegroundColor ($unusedExit -eq 0 ? 'DarkGray' : 'Red')
    if ($unusedExit -ne 0) {
        $failures += [pscustomobject]@{
            test = '(unused code check)'; message = ($said -join "`n"); stack = 'tools/lint/check-unused.mjs'; durationMs = $null
        }
        if ($exit -eq 0) { $exit = 1 }
    }
}

# --- timings -------------------------------------------------------------------------------
#
# Where the time goes, kept for EVERY run. The artifacts that hold per-test durations are deleted
# when a run is green (above), and a green run is exactly the one whose timings are worth
# trending, so the slowest tests and slowest classes/files are summarised into one compact line
# per run before that happens: test-results/timings.jsonl. `scripts/test-timings.ps1` reads it.
# Never fatal — timing is evidence, not a verdict.
function Get-RunTimings {
    param([string]$Path)
    if (-not (Test-Path $Path)) { return $null }
    $tests = @()
    if ($Runner -eq 'dotnet') {
        [xml]$doc = Get-Content $Path -Raw
        foreach ($r in $doc.SelectNodes("//*[local-name()='UnitTestResult']")) {
            if (-not $r.duration) { continue }
            $name = [string]$r.testName
            # Class = the name up to the method: strip a theory's "(args)" first, then the method.
            $bare = ($name -split '\(', 2)[0]
            # vstest stamps startTime/endTime when it RECORDS the result (they differ by ticks), so
            # the real start is endTime - duration.
            $duration = [TimeSpan]::Parse($r.duration)
            $start = $null; $end = $null
            if ($r.endTime) {
                $end = [DateTimeOffset]::Parse($r.endTime); $start = $end - $duration
            }
            $tests += [pscustomobject]@{
                test  = $name
                group = $bare.Substring(0, [Math]::Max(0, $bare.LastIndexOf('.')))
                ms    = [int]$duration.TotalMilliseconds
                start = $start
                end   = $end
            }
        }
    } else {
        $report = Get-Content $Path -Raw | ConvertFrom-Json
        foreach ($suite in @($report.testResults)) {
            $file = ([string]$suite.name) -replace '^.*?[\\/]src[\\/]', 'src/'
            foreach ($t in @($suite.assertionResults)) {
                $tests += [pscustomobject]@{
                    test  = "$file > $(if ($t.fullName) { $t.fullName } else { $t.title })"
                    group = $file
                    ms    = [int]$t.duration
                }
            }
        }
    }
    if ($tests.Count -eq 0) { return $null }
    $groups = $tests | Group-Object group | ForEach-Object {
        [ordered]@{ name = $_.Name; ms = [int](($_.Group | Measure-Object ms -Sum).Sum); count = $_.Count }
    } | Sort-Object { $_.ms } -Descending
    # The test phase alone (first test start -> last test end), so build time and test time can be
    # told apart in wallMs, and the SERIAL TAIL: how long the run spent with at most one test in
    # flight at its end — xUnit runs DisableParallelization collections after every parallel one,
    # one at a time, so this is the part of the run no core count shortens.
    $testWallMs = $null; $serialTailMs = $null; $tail = @()
    $timed = @($tests | Where-Object { $_.start -and $_.end })
    if ($timed.Count -gt 0) {
        $t0 = ($timed | Measure-Object { $_.start.UtcTicks } -Minimum).Minimum
        $t1 = ($timed | Measure-Object { $_.end.UtcTicks } -Maximum).Maximum
        $testWallMs = [int](($t1 - $t0) / 10000)
        # The tail begins where two tests last overlapped for a meaningful stretch (50ms): a start
        # reconstructed as endTime - duration can graze its neighbour by a few ms in a serial run.
        $lastOverlap = $t0
        $events = foreach ($x in $timed) { [pscustomobject]@{ t = $x.start.UtcTicks; d = 1 }; [pscustomobject]@{ t = $x.end.UtcTicks; d = -1 } }
        $live = 0; $since = $null
        foreach ($e in ($events | Sort-Object t, d)) {
            $live += $e.d
            if ($live -ge 2) { if ($null -eq $since) { $since = $e.t } }
            elseif ($null -ne $since) {
                if (($e.t - $since) -ge 500000) { $lastOverlap = $e.t }
                $since = $null
            }
        }
        $serialTailMs = [int](($t1 - $lastOverlap) / 10000)
        $tail = @($timed | Where-Object { $_.start.UtcTicks -ge $lastOverlap } | Group-Object group | ForEach-Object {
            [ordered]@{ name = $_.Name; ms = [int](($_.Group | Measure-Object ms -Sum).Sum); count = $_.Count }
        } | Sort-Object { $_.ms } -Descending | Select-Object -First 15)
    }
    return [ordered]@{
        runId     = $runId
        at        = $startedAt.ToString('o')
        runner    = $Runner
        label     = $Label
        commit    = $commit
        dirty     = $dirty
        exitCode  = $exit
        wallMs    = [int]($finishedAt - $startedAt).TotalMilliseconds
        testCount = $tests.Count
        sumMs     = [int](($tests | Measure-Object ms -Sum).Sum)
        testWallMs   = $testWallMs
        serialTailMs = $serialTailMs
        tail      = $tail
        slowest   = @($tests | Sort-Object ms -Descending | Select-Object -First 40 | ForEach-Object { [ordered]@{ test = $_.test; ms = $_.ms } })
        groups    = @($groups | Select-Object -First 40)
    }
}
try {
    $timings = Get-RunTimings $artifacts[0]
    if ($timings) {
        Add-Content -Path (Join-Path $resultsDir 'timings.jsonl') -Value ($timings | ConvertTo-Json -Compress -Depth 5)
    }
} catch {
    Write-Host "Could not record timings: $($_.Exception.Message)" -ForegroundColor DarkGray
}

$inFlight = @(Get-InFlightTests)
if ($watchdogFired) {
    $failures += [pscustomobject]@{
        test       = '(run killed by the run-tests watchdog)'
        message    = "No result after $watchdog; the runner's process tree was killed. Tests not finished (blame sequence): $(if ($inFlight) { $inFlight -join ', ' } else { 'unknown' })"
        stack      = ''
        durationMs = [int]($finishedAt - $startedAt).TotalMilliseconds
    }
} elseif ($exit -ne 0 -and $inFlight) {
    # An abort the TRX described only as "test host crashed": name what was running.
    $failures += [pscustomobject]@{
        test       = '(test host aborted - tests in flight)'
        message    = "Tests not finished when the host was killed or crashed (blame sequence): $($inFlight -join ', ')"
        stack      = ''
        durationMs = $null
    }
}

# --- record ------------------------------------------------------------------------------

$artifactPaths = @($artifacts + ($sequenceFiles | ForEach-Object { $_.FullName }) + ($dumpFiles | ForEach-Object { $_.FullName }))

if ($failures.Count -gt 0) {
    foreach ($f in $failures) {
        $record = [ordered]@{
            runId      = $runId
            at         = $startedAt.ToString('o')
            runner     = $Runner
            label      = $Label
            exitCode   = $exit
            commit     = $commit
            dirty      = $dirty
            test       = $f.test
            message    = $f.message
            stack      = $f.stack
            durationMs = $f.durationMs
            artifact   = (@($artifactPaths | Where-Object { Test-Path $_ }) -join ';')
        }
        # -Compress keeps one record per line so the file stays append-only and greppable.
        Add-Content -Path $journal -Value ($record | ConvertTo-Json -Compress -Depth 6)
    }

    Write-Host ""
    Write-Host "Recorded $($failures.Count) failure(s) -> $journal" -ForegroundColor Yellow
    foreach ($f in $failures) { Write-Host "  $($f.test)" -ForegroundColor Yellow }
    Write-Host "  full detail: $($artifacts[0])" -ForegroundColor DarkGray
} elseif ($exit -eq 0) {
    # A green run's artifacts are worthless, and keeping them is what would force a retention
    # policy that eventually deletes a failure someone still needs. Retention is keyed on the
    # EXIT CODE, not on whether failures parsed: a nonzero exit with nothing parsed is the run
    # that died outside the tests, and its artifact is the only evidence of how.
    foreach ($a in $artifacts) {
        if (Test-Path $a) { Remove-Item $a -Force -ErrorAction SilentlyContinue }
    }
    if (Test-Path $blameRoot) { Remove-Item $blameRoot -Recurse -Force -ErrorAction SilentlyContinue }
}

# A nonzero exit with NO parsed failures means the run died before/outside the tests (build
# error, crashed host, bad filter). That is worth a record too — it is exactly the case where
# console scrollback is all anyone has, and it is why an investigation comes up empty later.
if ($exit -ne 0 -and $failures.Count -eq 0) {
    $kept = $artifacts | Where-Object { Test-Path $_ } | ForEach-Object { (Resolve-Path $_).Path }
    $record = [ordered]@{
        runId    = $runId
        at       = $startedAt.ToString('o')
        runner   = $Runner
        label    = $Label
        exitCode = $exit
        commit   = $commit
        dirty    = $dirty
        test     = '(run failed without reporting individual test failures)'
        message  = if ($parseError) {
            "Runner exited $exit and its result file could not be parsed ($parseError) - truncated TRX/JSON from a crashed or killed host."
        } elseif ($consoleLog -and (Test-Path $consoleLog) -and
                  ($unhandled = Select-String -Path $consoleLog -Pattern 'Unhandled (Errors?|Rejection)' -Context 0, 30 |
                    Select-Object -First 1)) {
            # Strip ANSI so the record reads as text.
            $text = (@($unhandled.Line) + @($unhandled.Context.PostContext)) -join "`n" -replace "\x1b\[[0-9;]*m", ''
            "Runner exited $exit with every test passing - an error was thrown outside any test:`n$text"
        } else {
            "Runner exited $exit with no failed test results parsed - build failure, crash, or an empty/invalid filter."
        }
        stack    = ''
        durationMs = [int]($finishedAt - $startedAt).TotalMilliseconds
        artifact = (@($kept) -join ';')
    }
    Add-Content -Path $journal -Value ($record | ConvertTo-Json -Compress -Depth 6)
    Write-Host "Recorded run-level failure (exit $exit) -> $journal" -ForegroundColor Yellow
    if ($kept) { Write-Host "  kept artifact(s): $(@($kept) -join '; ')" -ForegroundColor DarkGray }
}

# The run's own record, pass or fail — the half of a flake investigation failures.jsonl lacks.
# The filter is kept so the report only counts a pass as evidence for tests it actually ran.
$filterIdx = [array]::IndexOf([string[]]$RunnerArgs, '--filter')
$runRecord = [ordered]@{
    runId      = $runId
    at         = $startedAt.ToString('o')
    runner     = $Runner
    label      = $Label
    filter     = if ($filterIdx -ge 0 -and $filterIdx + 1 -lt $RunnerArgs.Count) { [string]$RunnerArgs[$filterIdx + 1] } else { $null }
    exitCode   = $exit
    commit     = $commit
    dirty      = $dirty
    failed     = @($failures | ForEach-Object { $_.test })
    durationMs = [int]($finishedAt - $startedAt).TotalMilliseconds
}
Add-Content -Path $runsJournal -Value ($runRecord | ConvertTo-Json -Compress -Depth 4)
Remove-Item $sentinel -Force -ErrorAction SilentlyContinue

exit $exit
} finally {
    if ($runTemp) { [void](Remove-RunTempRoot $runTemp) }
}
