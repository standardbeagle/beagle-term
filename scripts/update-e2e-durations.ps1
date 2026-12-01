<#
  Regenerates tests/playwright/e2e-durations.json, the per-spec duration table that
  BEAGLE_E2E_SHARD=i/n partitions the full E2E run by (scripts/run-e2e.ps1).

  The table is checked in rather than read from each box's own journal on purpose: the boxes'
  histories differ, and two shards that computed their partitions from different numbers would
  each run a split the other did not — some specs twice, some never. Everyone partitions from
  the same committed file, so a given spec list always yields the same shards everywhere.

  Usage:
    pwsh scripts/update-e2e-durations.ps1                       # this checkout's test-results/e2e
    pwsh scripts/update-e2e-durations.ps1 -Journal <dir> [-Out <file>]

  Source: <journal>/timings.jsonl (one line per test, green batches included). For each spec file
  the most recent run that recorded it wins (its tests' durations summed, last attempt per title),
  so a spec that got faster or slower is measured as it is now, not averaged with what it was.
  Specs that no longer exist are dropped; a spec with no history is left out and gets the table's
  defaultMs at partition time.
#>
param(
  [string]$Journal = (Join-Path (Split-Path $PSScriptRoot -Parent) 'test-results\e2e'),
  [string]$Out = (Join-Path (Split-Path $PSScriptRoot -Parent) 'tests\playwright\e2e-durations.json')
)
$ErrorActionPreference = 'Stop'
$timings = Join-Path $Journal 'timings.jsonl'
if (-not (Test-Path $timings)) { throw "no timings at $timings (a full run writes it: tman e2e)" }

$specDir = Join-Path (Split-Path $PSScriptRoot -Parent) 'tests\playwright\tests'
$present = @{}
if (Test-Path $specDir) {
  Get-ChildItem $specDir -Filter '*.spec.ts' | ForEach-Object { $present["tests/$($_.Name)"] = $true }
}

# file -> runId -> title -> durationMs (a later line for the same title is a later attempt)
$byFile = @{}
foreach ($line in Get-Content $timings) {
  if (-not $line.Trim()) { continue }
  try { $t = $line | ConvertFrom-Json } catch { continue }
  if (-not $t.file -or -not $t.runId) { continue }
  $file = 'tests/' + (Split-Path ($t.file -replace '\\', '/') -Leaf)
  if (-not $byFile.ContainsKey($file)) { $byFile[$file] = @{} }
  if (-not $byFile[$file].ContainsKey($t.runId)) { $byFile[$file][$t.runId] = @{} }
  $byFile[$file][$t.runId][[string]$t.title] = [int]$t.durationMs
}

$specs = [ordered]@{}
foreach ($file in ($byFile.Keys | Sort-Object)) {
  if ($present.Count -gt 0 -and -not $present.ContainsKey($file)) { continue }
  # runIds are yyyyMMdd-HHmmss, so the lexically last is the latest.
  $latest = $byFile[$file].Keys | Sort-Object | Select-Object -Last 1
  $specs[$file] = [int](($byFile[$file][$latest].Values | Measure-Object -Sum).Sum)
}
if ($specs.Count -eq 0) { throw "no spec durations found in $timings" }

$sorted = @($specs.Values | Sort-Object)
$median = $sorted[[int][Math]::Floor($sorted.Count / 2)]
[ordered]@{
  comment     = 'Per-spec wall time in ms from full E2E runs (scripts/update-e2e-durations.ps1). BEAGLE_E2E_SHARD partitions by it; specs missing here count as defaultMs.'
  generatedAt = (Get-Date).ToString('yyyy-MM-dd')
  defaultMs   = [int]$median
  specs       = $specs
} | ConvertTo-Json -Depth 4 | Set-Content -Path $Out -Encoding utf8
Write-Host "wrote $($specs.Count) spec durations (default $([int]($median/1000))s, total $([int](($sorted | Measure-Object -Sum).Sum/60000)) min) to $Out"
