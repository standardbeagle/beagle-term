# Test time budgets that were exceeded, from test-results/perf-budgets.jsonl.
#
# A budget reports and never fails a test (tests/BeagleTerm.Tests/Helpers/PerfBudget.cs,
# src/BeagleTerm.Frontend/src/test-setup/perf-budget.ts): one overrun is usually a loaded machine.
# What turns an overrun into an optimization target is repetition, on more than one run and
# machine, so this ranks budgets by how often and by how much they were exceeded.
#
#   pwsh scripts/perf-budgets.ps1                 # ranking over every recorded overrun
#   pwsh scripts/perf-budgets.ps1 -Days 7 -Top 20
#   pwsh scripts/perf-budgets.ps1 -Annotate       # CI: one GitHub ::warning:: per overrun, then the ranking
#
# Record schema (one flat JSON object per line):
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
param(
    [string]$Path,
    [int]$Days = 0,
    [int]$Top = 15,
    [switch]$Annotate
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
if (-not $Path) {
    $Path = if ($env:BEAGLE_PERF_BUDGET_FILE -and $env:BEAGLE_PERF_BUDGET_FILE -ne 'off') { $env:BEAGLE_PERF_BUDGET_FILE }
            else { Join-Path $repo 'test-results/perf-budgets.jsonl' }
}

if (-not (Test-Path $Path)) {
    Write-Host "perf budgets: no overruns recorded ($Path absent)" -ForegroundColor DarkGray
    exit 0
}

$rows = foreach ($line in Get-Content $Path) {
    if (-not $line.Trim()) { continue }
    try { $line | ConvertFrom-Json } catch { }
}
if ($Days -gt 0) {
    $since = (Get-Date).ToUniversalTime().AddDays(-$Days)
    $rows = @($rows | Where-Object { $_.at -and ([datetime]$_.at).ToUniversalTime() -ge $since })
}
$rows = @($rows)
if ($rows.Count -eq 0) {
    Write-Host "perf budgets: no overruns recorded" -ForegroundColor DarkGray
    exit 0
}

if ($Annotate) {
    foreach ($r in $rows) {
        # Never an ::error::. A budget does not fail the build; it is a lead to look at.
        $msg = "{0}: {1} took {2:n0}ms, budget {3:n0}ms (x{4}) on {5} ({6} cpus{7})" -f `
            $r.test, $r.budget, $r.measuredMs, $r.budgetMs, $r.ratio, $r.machine, $r.cpus,
            $(if ($null -ne $r.load1) { ", load $($r.load1)" } else { '' })
        Write-Host "::warning title=Perf budget exceeded::$msg"
    }
}

Write-Host ("`n== perf budgets over: {0} overrun(s) of {1} budget(s)" -f $rows.Count,
    @($rows | Group-Object test, budget).Count) -ForegroundColor Cyan
Write-Host "  runs/machines = how many distinct runs and machines saw it; one of each is usually load." -ForegroundColor DarkGray
$ranked = $rows | Group-Object test, budget | ForEach-Object {
    $g = $_.Group
    [pscustomobject]@{
        Count    = $g.Count
        Runs     = @($g | ForEach-Object { if ($_.runId) { $_.runId } else { $_.at } } | Sort-Object -Unique).Count
        Machines = @($g.machine | Sort-Object -Unique).Count
        Median   = ($g.ratio | Sort-Object)[[math]::Floor(($g.Count - 1) / 2)]
        Max      = ($g.ratio | Measure-Object -Maximum).Maximum
        Test     = $g[0].test
        Budget   = $g[0].budget
        BudgetMs = $g[0].budgetMs
    }
} | Sort-Object @{ e = { $_.Machines }; Descending = $true }, @{ e = { $_.Runs }; Descending = $true }, @{ e = { $_.Median }; Descending = $true }

foreach ($r in @($ranked | Select-Object -First $Top)) {
    Write-Host ("  {0,4}x {1,3} runs {2,2} machines  median x{3,-5} max x{4,-5}  {5}: {6} ({7:n0}ms)" -f `
        $r.Count, $r.Runs, $r.Machines, $r.Median, $r.Max, $r.Test, $r.Budget, $r.BudgetMs)
}
