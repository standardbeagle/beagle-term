# Spot-checks perf budget overruns that happened on a busy (or unmeasured) machine: reruns those
# tests ALONE on this machine and records whether the overrun was the code or the load.
#
# A budget never fails a test (tests/BeagleTerm.Tests/Helpers/PerfBudget.cs); scripts/perf-budgets.ps1
# classifies each overrun from the run's resource samples as overloaded / clean / unknown, and only
# clean ones count as optimization signals. This turns the other two into a verdict. It is run by
# hand, never by CI on every overrun: a recheck books a whole machine.
#
#   tman budget-check                        # every unchecked overloaded/unknown overrun
#   tman budget-check -Filter Relay          # only tests whose name contains "Relay"
#   tman budget-check -All -Days 3           # clean ones too (re-measure a confirmed target)
#   tman budget-check -DryRun                # list what would be rerun
#
# From the hub, on a task runner: fleet-run --host buildhost3 -- 'tman budget-check'
#
# Clean means the scheduler guaranteed it: each rerun goes through `tman run --exclusive`, which waits
# for every admitted run in the queue to end and admits nothing else until it exits. Its resource
# samples (test-results/runs/<runId>.resources.jsonl, scripts/test-resources.ps1) are checked too: a
# rerun that still saw foreign load, or that tman started beside other work past its starvation
# bound, is "inconclusive", never a verdict. Without tman the rerun is not booked and every verdict
# is "inconclusive".
#
# Already inside a tman admission (TMAN_RUN_ID set, e.g. under fleet-run)? A nested --exclusive run
# would wait on its own parent, so the reruns run in place and the verdict relies on the samples.
#
# Verdicts are appended to test-results/perf-budget-checks.jsonl, one flat JSON object each:
#   at              ISO-8601 UTC time of the verdict
#   test, budget    as in perf-budgets.jsonl
#   verdict         "confirmed" (over budget again on a clean machine: slow code)
#                   | "cleared" (within budget on a clean machine: the overrun was load)
#                   | "inconclusive" (the rerun was not clean, or did not pass)
#   overrunAt       the overrun this checks (latest one checked)
#   overrunClass    its classification: "overloaded" | "unknown" | "clean"
#   budgetMs        the budget
#   measuredMs      the rerun's measurement when it overran again, else null
#   runId           the rerun's run id (its record and resource samples)
#   exclusive       the rerun held its queue exclusively
#   maxForeignCpuPct, maxOtherAdmitted   the busiest moment of the rerun, from its samples
#   machine, cpus, commit
param(
    [string]$Filter,
    [int]$Days = 14,
    [switch]$All,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$results = Join-Path $repo 'test-results'
$checks = Join-Path $results 'perf-budget-checks.jsonl'

$rows = @(& (Join-Path $PSScriptRoot 'perf-budgets.ps1') -Days $Days -PassThru)
$candidates = @($rows | Where-Object {
        ($All -or $_.class -ne 'clean') -and (-not $Filter -or $_.test -like "*$Filter*") -and -not $_.checked
    })
if ($candidates.Count -eq 0) {
    Write-Host 'budget-check: nothing to recheck' -ForegroundColor DarkGray
    exit 0
}

# One rerun per runner; the latest overrun of each (test, budget) is the one checked.
$latest = $candidates | Group-Object test, budget | ForEach-Object { $_.Group | Sort-Object at | Select-Object -Last 1 }
$dotnet = @($latest | Where-Object runner -eq 'dotnet')
$vitest = @($latest | Where-Object runner -eq 'vitest')

Write-Host "budget-check: rechecking $(@($latest).Count) budget(s)" -ForegroundColor Cyan
foreach ($r in $latest) { Write-Host ("  [{0}] {1}: {2} ({3:n0}ms budget, {4})" -f $r.runner, $r.test, $r.budget, $r.budgetMs, $r.class) }
if ($DryRun) { exit 0 }

$haveTman = [bool](Get-Command tman -CommandType Application -ErrorAction SilentlyContinue)
$nested = [bool]$env:TMAN_RUN_ID

function Invoke-Rerun([string]$label, [string[]]$runTestsArgs) {
    $started = (Get-Date).ToUniversalTime()
    $script = Join-Path $PSScriptRoot 'run-tests.ps1'
    if ($haveTman -and -not $nested) {
        & tman run --exclusive --name "budget-check-$label" -- pwsh -NoProfile -File $script @runTestsArgs
    } else {
        if (-not $haveTman) { Write-Host 'budget-check: no tman here, so the rerun is not booked: verdicts will be inconclusive' -ForegroundColor Yellow }
        else { Write-Host 'budget-check: already inside a tman run; rerunning in place (verdicts rely on the resource samples)' -ForegroundColor Yellow }
        & pwsh -NoProfile -File $script @runTestsArgs
    }
    $exit = $LASTEXITCODE
    # The rerun's record: run-tests.ps1 appends one line per run to runs.jsonl.
    $run = Get-Content (Join-Path $results 'runs.jsonl') -ErrorAction SilentlyContinue |
        ForEach-Object { try { $_ | ConvertFrom-Json } catch { } } |
        Where-Object { $_.label -eq 'budget-check' -and $_.at -and ([datetime]$_.at).ToUniversalTime() -ge $started.AddSeconds(-5) } |
        Select-Object -Last 1
    @{ exit = $exit; runId = $run.runId; started = $started }
}

function Get-RerunLoad([string]$runId) {
    $file = Join-Path $results "runs/$runId.resources.jsonl"
    $s = @(Get-Content $file -ErrorAction SilentlyContinue | ForEach-Object { try { $_ | ConvertFrom-Json } catch { } })
    @{
        samples = $s.Count
        maxForeign = ($s | ForEach-Object { $_.foreignCpuPct } | Measure-Object -Maximum).Maximum
        maxOther = ($s | ForEach-Object { if ($null -ne $_.fleetOtherAdmitted) { $_.fleetOtherAdmitted } else { 0 } } | Measure-Object -Maximum).Maximum
        exclusive = @($s | Where-Object { $_.fleetExclusive }).Count -gt 0
        booked = @($s | Where-Object { $_.fleetSource -ne 'none' }).Count -gt 0
    }
}

function Write-Verdicts($group, $rerun) {
    $load = if ($rerun.runId) { Get-RerunLoad $rerun.runId } else { @{ samples = 0 } }
    $overruns = @(& (Join-Path $PSScriptRoot 'perf-budgets.ps1') -Days 1 -PassThru | Where-Object { $_.runId -and $_.runId -eq $rerun.runId })
    # Clean: the scheduler booked it (exclusive, or nothing else admitted throughout) and the samples saw
    # no meaningful foreign load. The thresholds match perf-budgets.ps1's "overloaded".
    $clean = $load.samples -gt 0 -and $load.booked -and ($load.exclusive -or $nested) -and
        ($load.maxOther -eq 0 -or $load.exclusive) -and ($load.maxForeign -lt 25)
    foreach ($r in $group) {
        $again = $overruns | Where-Object { $_.test -eq $r.test -and $_.budget -eq $r.budget } | Sort-Object measuredMs | Select-Object -Last 1
        $verdict = if (-not $clean -or $rerun.exit -ne 0) { 'inconclusive' } elseif ($again) { 'confirmed' } else { 'cleared' }
        $line = [ordered]@{
            at = (Get-Date).ToUniversalTime().ToString('o'); test = $r.test; budget = $r.budget; verdict = $verdict
            overrunAt = $r.at; overrunClass = $r.class; budgetMs = $r.budgetMs
            measuredMs = if ($again) { $again.measuredMs } else { $null }
            runId = $rerun.runId; exclusive = [bool]$load.exclusive
            maxForeignCpuPct = $load.maxForeign; maxOtherAdmitted = $load.maxOther
            machine = [Environment]::MachineName; cpus = [Environment]::ProcessorCount
            commit = (git -C $repo rev-parse HEAD 2>$null)
        }
        New-Item -ItemType Directory -Force -Path $results | Out-Null
        Add-Content -Path $checks -Value ($line | ConvertTo-Json -Compress)
        $color = @{ confirmed = 'Red'; cleared = 'Green'; inconclusive = 'Yellow' }[$verdict]
        Write-Host ("  {0,-12} {1}: {2}" -f $verdict, $r.test, $r.budget) -ForegroundColor $color
    }
}

if ($dotnet.Count -gt 0) {
    # Class.Method -> a FullyQualifiedName filter; the method name alone would match overloads elsewhere.
    $filter = ($dotnet | ForEach-Object { "FullyQualifiedName~.$($_.test)" } | Sort-Object -Unique) -join '|'
    $rerun = Invoke-Rerun 'dotnet' @('dotnet', 'budget-check', 'test', 'tests/BeagleTerm.Tests/', '--filter', $filter)
    Write-Verdicts $dotnet $rerun
}
if ($vitest.Count -gt 0) {
    # "file > test name": rerun the files (vitest has no cheap exact-name filter across files).
    $files = $vitest | ForEach-Object { ($_.test -split ' > ')[0] } | Sort-Object -Unique
    $rerun = Invoke-Rerun 'vitest' (@('vitest', 'budget-check', '--dir', 'src/BeagleTerm.Frontend', 'exec', 'vitest', 'run') + $files)
    Write-Verdicts $vitest $rerun
}
