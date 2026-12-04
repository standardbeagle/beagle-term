# Test time budgets that were exceeded, from test-results/perf-budgets.jsonl.
#
# A budget reports and never fails a test (tests/BeagleTerm.Tests/Helpers/PerfBudget.cs,
# src/BeagleTerm.Frontend/src/test-setup/perf-budget.ts). An overrun alone says nothing: the code
# may be slow, or the machine may have been busy. So each overrun is classified from the run's
# resource samples (test-results/runs/<runId>.resources.jsonl, scripts/test-resources.ps1), taken at
# the sample nearest to it:
#   overloaded  something else was competing: foreign CPU >= 25% of the machine, available memory
#               under 10%, other runs admitted by the scheduler, or unattributed load >= 25% of the
#               cores
#   clean       none of that, AND a scheduler (BeagleTerm fleet or tman) vouched for the moment
#   unknown     no sample, or no scheduler to vouch (local sampling alone never says "clean")
# Only clean overruns count as optimization signals in the ranking. Overloaded and unknown ones are
# what `tman budget-check` (scripts/budget-check.ps1) reruns alone on an idle machine; its verdicts
# (test-results/perf-budget-checks.jsonl) settle them: "confirmed" counts as a signal, "cleared"
# retires the overruns it checked.
#
#   pwsh scripts/perf-budgets.ps1                 # ranking over every recorded overrun
#   pwsh scripts/perf-budgets.ps1 -Days 7 -Top 20
#   pwsh scripts/perf-budgets.ps1 -Annotate       # CI: one GitHub ::warning:: per overrun, then the ranking
#   pwsh scripts/perf-budgets.ps1 -PassThru       # the classified overruns as objects (budget-check reads these)
#
# Overrun record (perf-budgets.jsonl, one flat JSON object per line):
#   at          ISO-8601 UTC time of the overrun
#   runner      "dotnet" | "vitest"
#   test        Class.Method (dotnet) or "file > test name" (vitest)
#   budget      what was timed, as the test names it
#   budgetMs    the budget
#   measuredMs  what it took
#   ratio       measuredMs / budgetMs
#   commit      the commit under test (GITHUB_SHA in CI), or null
#   runId       scripts/run-tests.ps1's run id (BEAGLE_TEST_RUN_ID), or null outside it
#   machine     host name
#   cpus        logical processor count
#   load1       1-minute load average (Linux), else null
#   ci          true under GitHub Actions
# -PassThru adds: class ("overloaded" | "clean" | "unknown"), why (the signal that decided it),
# sampleAt (the sample used), checked (a budget-check verdict after this overrun: its verdict).
param(
    [string]$Path,
    [int]$Days = 0,
    [int]$Top = 15,
    [switch]$Annotate,
    [switch]$PassThru
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$results = Join-Path $repo 'test-results'
if (-not $Path) {
    $Path = if ($env:BEAGLE_PERF_BUDGET_FILE -and $env:BEAGLE_PERF_BUDGET_FILE -ne 'off') { $env:BEAGLE_PERF_BUDGET_FILE }
            else { Join-Path $results 'perf-budgets.jsonl' }
}

function Read-Jsonl([string]$file) {
    if (-not (Test-Path $file)) { return @() }
    @(foreach ($line in Get-Content $file) { if ($line.Trim()) { try { $line | ConvertFrom-Json } catch { } } })
}

$rows = Read-Jsonl $Path
if ($Days -gt 0) {
    $since = (Get-Date).ToUniversalTime().AddDays(-$Days)
    $rows = @($rows | Where-Object { $_.at -and ([datetime]$_.at).ToUniversalTime() -ge $since })
}
if ($rows.Count -eq 0) {
    if (-not $PassThru) { Write-Host "perf budgets: no overruns recorded" -ForegroundColor DarkGray }
    exit 0
}

# --- classification ------------------------------------------------------------------------

$samplesByRun = @{}
function Get-Samples([string]$runId) {
    if (-not $runId) { return @() }
    if (-not $samplesByRun.ContainsKey($runId)) {
        $samplesByRun[$runId] = Read-Jsonl (Join-Path $results "runs/$runId.resources.jsonl")
    }
    $samplesByRun[$runId]
}

function Get-Class($r) {
    $samples = Get-Samples $r.runId
    if ($samples.Count -eq 0) { return @{ class = 'unknown'; why = 'no resource samples for the run'; sampleAt = $null } }
    $at = ([datetime]$r.at).ToUniversalTime()
    $s = $samples | Sort-Object { [math]::Abs((([datetime]$_.at).ToUniversalTime() - $at).TotalSeconds) } | Select-Object -First 1
    $why = @()
    if ($s.foreignCpuPct -ge 25) { $why += "foreign CPU $($s.foreignCpuPct)% ($($s.topForeign))" }
    if ($s.memTotalMb -and $s.memAvailMb -lt 0.10 * $s.memTotalMb) { $why += "memory $($s.memAvailMb)/$($s.memTotalMb) MB available" }
    if ($s.fleetOtherAdmitted -gt 0) { $why += "$($s.fleetOtherAdmitted) other run(s) admitted ($($s.fleetOtherBookedCores) cores, $($s.fleetSource))" }
    if ($s.fleetUnattributedCores -and $s.fleetUnattributedCores -ge 0.25 * $s.cpus) { $why += "unattributed load $($s.fleetUnattributedCores) cores" }
    if ($why.Count -gt 0) { return @{ class = 'overloaded'; why = ($why -join '; '); sampleAt = $s.at } }
    if ($s.fleetSource -and $s.fleetSource -ne 'none') { return @{ class = 'clean'; why = "quiet, per $($s.fleetSource)"; sampleAt = $s.at } }
    @{ class = 'unknown'; why = 'quiet locally, but no scheduler to vouch for it'; sampleAt = $s.at }
}

$checks = Read-Jsonl (Join-Path $results 'perf-budget-checks.jsonl')
$classified = foreach ($r in $rows) {
    $c = Get-Class $r
    $verdict = $checks | Where-Object { $_.test -eq $r.test -and $_.budget -eq $r.budget -and
        ([datetime]$_.overrunAt).ToUniversalTime() -ge ([datetime]$r.at).ToUniversalTime() } |
        Sort-Object at | Select-Object -Last 1
    $o = [ordered]@{}
    foreach ($p in $r.PSObject.Properties) { $o[$p.Name] = $p.Value }
    $o.class = $c.class; $o.why = $c.why; $o.sampleAt = $c.sampleAt
    $o.checked = if ($verdict -and $verdict.verdict -ne 'inconclusive') { $verdict.verdict } else { $null }
    [pscustomobject]$o
}
$classified = @($classified)

if ($PassThru) { $classified; exit 0 }

if ($Annotate) {
    foreach ($r in $classified) {
        # Never an ::error::. A budget does not fail the build; it is a lead to look at.
        $msg = "{0}: {1} took {2:n0}ms, budget {3:n0}ms (x{4}) on {5} ({6} cpus) - {7}: {8}" -f `
            $r.test, $r.budget, $r.measuredMs, $r.budgetMs, $r.ratio, $r.machine, $r.cpus, $r.class, $r.why
        Write-Host "::warning title=Perf budget exceeded::$msg"
    }
}

$byClass = $classified | Group-Object class | ForEach-Object { "$($_.Count) $($_.Name)" }
Write-Host ("`n== perf budgets over: {0} overrun(s) of {1} budget(s): {2}" -f $classified.Count,
    @($classified | Group-Object test, budget).Count, ($byClass -join ', ')) -ForegroundColor Cyan
Write-Host "  signals = clean overruns + confirmed spot-checks; the rest is load until 'tman budget-check' says otherwise." -ForegroundColor DarkGray
$ranked = $classified | Group-Object test, budget | ForEach-Object {
    $g = $_.Group
    $signal = @($g | Where-Object { ($_.class -eq 'clean' -or $_.checked -eq 'confirmed') -and $_.checked -ne 'cleared' })
    [pscustomobject]@{
        Signals  = $signal.Count
        Count    = $g.Count
        Machines = @($signal.machine | Sort-Object -Unique).Count
        Median   = if ($signal.Count) { ($signal.ratio | Sort-Object)[[math]::Floor(($signal.Count - 1) / 2)] } else { $null }
        Pending  = @($g | Where-Object { $_.class -ne 'clean' -and -not $_.checked }).Count
        Test     = $g[0].test
        Budget   = $g[0].budget
        BudgetMs = $g[0].budgetMs
    }
} | Sort-Object @{ e = { $_.Signals }; Descending = $true }, @{ e = { $_.Machines }; Descending = $true }, @{ e = { $_.Median }; Descending = $true }

foreach ($r in @($ranked | Select-Object -First $Top)) {
    Write-Host ("  {0,3} signal(s) on {1} machine(s), median x{2,-5} of {3,3} overrun(s), {4,3} to spot-check  {5}: {6} ({7:n0}ms)" -f `
        $r.Signals, $r.Machines, $(if ($null -ne $r.Median) { $r.Median } else { '-' }), $r.Count, $r.Pending, $r.Test, $r.Budget, $r.BudgetMs)
}
