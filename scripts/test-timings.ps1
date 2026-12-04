# Where test time goes, from the records the runners leave behind:
#   test-results/timings.jsonl       one line per gate/test/testf/vitest run (scripts/run-tests.ps1)
#   test-results/e2e/timings.jsonl   one line per E2E test (scripts/run-e2e.ps1)
#
#   pwsh scripts/test-timings.ps1                 # latest gate + latest vitest + E2E by spec
#   pwsh scripts/test-timings.ps1 -Label testf    # latest run with that label
#   pwsh scripts/test-timings.ps1 -Top 25
#
# It ends with the perf budgets that were exceeded (scripts/perf-budgets.ps1).
param(
    [string]$Label,
    [int]$Top = 15
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$unit = Join-Path $repo 'test-results/timings.jsonl'
$e2e = Join-Path $repo 'test-results/e2e/timings.jsonl'

function Show-Run($r) {
    $par = if ($r.wallMs -gt 0) { [math]::Round($r.sumMs / $r.wallMs, 1) } else { 0 }
    Write-Host ("`n== {0} {1}  {2}  wall {3:n1}s  {4} tests  sum {5:n1}s  (x{6} parallel)  exit {7}" -f `
        $r.label, $r.runId, ($r.commit ?? '').Substring(0, [Math]::Min(7, ($r.commit ?? '').Length)),
        ($r.wallMs / 1000), $r.testCount, ($r.sumMs / 1000), $par, $r.exitCode) -ForegroundColor Cyan
    if ($null -ne $r.testWallMs) {
        Write-Host ("  test phase {0:n1}s (so ~{1:n1}s build/startup)  serial tail {2:n1}s" -f `
            ($r.testWallMs / 1000), (($r.wallMs - $r.testWallMs) / 1000), ($r.serialTailMs / 1000)) -ForegroundColor Cyan
        if (@($r.tail).Count -gt 0) {
            Write-Host "  serial tail by class:" -ForegroundColor DarkGray
            foreach ($g in @($r.tail)) { Write-Host ("    {0,8:n1}s {1,5}  {2}" -f ($g.ms / 1000), $g.count, $g.name) }
        }
    }
    Write-Host "  slowest groups:" -ForegroundColor DarkGray
    foreach ($g in @($r.groups | Select-Object -First $Top)) {
        Write-Host ("    {0,8:n1}s {1,5}  {2}" -f ($g.ms / 1000), $g.count, $g.name)
    }
    Write-Host "  slowest tests:" -ForegroundColor DarkGray
    foreach ($t in @($r.slowest | Select-Object -First $Top)) {
        Write-Host ("    {0,8:n1}s  {1}" -f ($t.ms / 1000), $t.test)
    }
}

if (Test-Path $unit) {
    $runs = @(Get-Content $unit | Where-Object { $_ } | ForEach-Object { $_ | ConvertFrom-Json })
    $labels = if ($Label) { @($Label) } else { @('gate', 'vitest') }
    foreach ($l in $labels) {
        $latest = $runs | Where-Object { $_.label -eq $l } | Select-Object -Last 1
        if ($latest) { Show-Run $latest } else { Write-Host "`n(no $l run recorded yet)" -ForegroundColor DarkGray }
    }
} else {
    Write-Host '(no unit timings recorded yet - run tman gate / tman vitest)' -ForegroundColor DarkGray
}

if (-not $Label -and (Test-Path $e2e)) {
    $rows = @(Get-Content $e2e | Where-Object { $_ } | ForEach-Object { $_ | ConvertFrom-Json })
    $lastRun = ($rows | Select-Object -Last 1).runId
    $mine = @($rows | Where-Object { $_.runId -eq $lastRun })
    $total = ($mine | Measure-Object durationMs -Sum).Sum
    Write-Host ("`n== e2e {0}  {1} tests  sum {2:n1} min" -f $lastRun, $mine.Count, ($total / 60000)) -ForegroundColor Cyan
    Write-Host "  slowest specs:" -ForegroundColor DarkGray
    $mine | Group-Object file | ForEach-Object {
        [pscustomobject]@{ file = $_.Name; ms = ($_.Group | Measure-Object durationMs -Sum).Sum; n = $_.Count }
    } | Sort-Object ms -Descending | Select-Object -First $Top | ForEach-Object {
        Write-Host ("    {0,8:n1}s {1,4}  {2}" -f ($_.ms / 1000), $_.n, $_.file)
    }
    Write-Host "  slowest tests:" -ForegroundColor DarkGray
    $mine | Sort-Object durationMs -Descending | Select-Object -First $Top | ForEach-Object {
        Write-Host ("    {0,8:n1}s  {1} > {2} [{3}]" -f ($_.durationMs / 1000), $_.file, $_.title, $_.status)
    }
}

# Budgets the tests report instead of failing on (scripts/perf-budgets.ps1): which ones keep being
# exceeded, on how many runs and machines.
if (-not $Label) { & (Join-Path $PSScriptRoot 'perf-budgets.ps1') -Top $Top }
