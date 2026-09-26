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

New-Item -ItemType Directory -Force -Path $runsDir | Out-Null

$startedAt = Get-Date
# Sortable id with a short random suffix: two runs can start inside the same second (the gate and
# a focused run in parallel), and a collision would have one overwrite the other's evidence.
$runId = '{0}-{1}' -f $startedAt.ToString('yyyyMMdd-HHmmss'), (Get-Random -Maximum 0xFFFF).ToString('x4')

# Print it as the run starts. A green run deletes its TRX below, so its id was previously
# unobservable anywhere — the one case where a reader needs to cite "which run passed" had no
# id to cite. Failures keep theirs, but the passing half of a flake investigation is exactly the
# evidence that was missing.
Write-Host "runId: $runId" -ForegroundColor DarkGray

# --- run ---------------------------------------------------------------------------------

$artifacts = @()

if ($Runner -eq 'dotnet') {
    $trx = Join-Path $runsDir "$runId.trx"
    $artifacts += $trx
    # --results-directory is passed as well: without it the TRX lands next to the csproj even
    # when LogFileName is absolute on some SDK versions.
    $allArgs = @($RunnerArgs) + @(
        '--logger', "trx;LogFileName=$trx",
        '--results-directory', $runsDir
    )
    & dotnet @allArgs
    $exit = $LASTEXITCODE
} else {
    $json = Join-Path $runsDir "$runId.vitest.json"
    $artifacts += $json
    # default reporter keeps the console output humans read; the json reporter is the record.
    $allArgs = @($RunnerArgs) + @(
        '--reporter=default', '--reporter=json', "--outputFile.json=$json"
    )
    & pnpm @allArgs
    $exit = $LASTEXITCODE
}

$finishedAt = Get-Date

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
    if ($failures.Count -gt 0) { return $failures }
    foreach ($info in $doc.SelectNodes("//*[local-name()='RunInfos']/*[local-name()='RunInfo']")) {
        if ($info.outcome -ne 'Error') { continue }
        $text = $info.SelectSingleNode(".//*[local-name()='Text']")
        if ($text -and $text.InnerText -match '^\[xUnit\.net [0-9:.]+\]\s+\S+ \[(FAIL|SKIP)\]') { continue }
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

# --- record ------------------------------------------------------------------------------

if ($failures.Count -gt 0) {
    foreach ($f in $failures) {
        $record = [ordered]@{
            runId      = $runId
            at         = $startedAt.ToString('o')
            runner     = $Runner
            label      = $Label
            exitCode   = $exit
            test       = $f.test
            message    = $f.message
            stack      = $f.stack
            durationMs = $f.durationMs
            artifact   = (Resolve-Path $artifacts[0] -ErrorAction SilentlyContinue).Path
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
        test     = '(run failed without reporting individual test failures)'
        message  = if ($parseError) {
            "Runner exited $exit and its result file could not be parsed ($parseError) - truncated TRX/JSON from a crashed or killed host."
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

exit $exit
