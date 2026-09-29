#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Which tests are flaky? Joins test-results/runs.jsonl with test-results/failures.jsonl.

.DESCRIPTION
    Both files are written by scripts/run-tests.ps1 (every `tman gate` / `test` / `testf` /
    `vitest`). failures.jsonl alone cannot prove a flake — a test that failed once is broken or
    flaky, and the difference is a PASS of the same code — so runs.jsonl records every run, green
    included, with its commit, dirty flag and filter.

    FLAKY    A test failed on a clean (dirty=false) commit C, and another clean run of C whose
             filter would have included it passed without it. "Would have included" is an
             approximation of the vstest filter: FullyQualifiedName/Name ~ = !~ != clauses are
             evaluated against the test name, Category/Trait clauses are ignored. Evidence is
             "same-filter" when the passing run used the failing run's exact filter (strong), else
             "approx".
    SUSPECT  A test that failed in >= 2 distinct runs across >= 2 distinct days, commit or not —
             older failure records carry no commit, so this is the only signal they can give.

    Old records lacking fields (commit, dirty, filter, failed) are tolerated, never an error.

.EXAMPLE
    tman flakes
    pwsh -NoProfile -File scripts/flake-report.ps1 -Top 50
#>
[CmdletBinding()]
param(
    [string]$ResultsDir,
    [int]$Top = 30
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (-not $ResultsDir) { $ResultsDir = Join-Path $repo 'test-results' }

function Read-Jsonl([string]$path) {
    if (-not (Test-Path $path)) { return @() }
    $rows = [System.Collections.Generic.List[object]]::new()
    foreach ($line in [System.IO.File]::ReadLines($path)) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        try { $rows.Add(($line | ConvertFrom-Json -DateKind String)) } catch { }  # a torn line is skipped, not fatal
    }
    return $rows
}

function Get-Prop($obj, [string]$name) {
    $p = $obj.PSObject.Properties[$name]
    if ($p) { return $p.Value } else { return $null }
}

function Get-Day($at) {
    if ($null -eq $at) { return $null }
    if ($at -is [datetime]) { return $at.ToString('yyyy-MM-dd') }
    $d = [datetimeoffset]::MinValue
    if ([datetimeoffset]::TryParse([string]$at, [ref]$d)) { return $d.ToString('yyyy-MM-dd') }
    return $null
}

# Pseudo-tests are run-level records ("(run killed before completion)", ...), not tests.
function Test-IsRealTest([string]$name) { return $name -and -not $name.StartsWith('(') }

# Approximate vstest filter: would this filter have selected $test? Category/Trait clauses are
# unknowable from a name and are treated as neutral; & and | are not distinguished.
function Test-FilterIncludes([string]$filter, [string]$test) {
    if ([string]::IsNullOrWhiteSpace($filter)) { return $true }
    $positives = 0; $hit = $false
    foreach ($raw in ($filter -split '[&|]')) {
        $clause = $raw.Trim().Trim('(', ')').Trim()
        if (-not $clause) { continue }
        $m = [regex]::Match($clause, '^(?:(?<prop>\w+)\s*)?(?<op>!~|~|!=|=)\s*(?<val>.+)$')
        if (-not $m.Success) {
            # A bare value is FullyQualifiedName~value in vstest.
            $m = [regex]::Match("FullyQualifiedName~$clause", '^(?<prop>\w+)(?<op>~)(?<val>.+)$')
        }
        $prop = $m.Groups['prop'].Value; if (-not $prop) { $prop = 'FullyQualifiedName' }
        if ($prop -notin 'FullyQualifiedName', 'Name', 'ClassName', 'DisplayName') { continue }
        $val = $m.Groups['val'].Value.Trim()
        $subject = if ($prop -eq 'Name') { ($test -split '\(')[0].Split('.')[-1] } else { $test }
        $matched = switch ($m.Groups['op'].Value) {
            { $_ -in '~', '!~' } { $subject.IndexOf($val, [StringComparison]::OrdinalIgnoreCase) -ge 0 }
            default { [string]::Equals($subject, $val, [StringComparison]::OrdinalIgnoreCase) -or $subject.StartsWith("$val(", [StringComparison]::OrdinalIgnoreCase) }
        }
        if ($m.Groups['op'].Value.StartsWith('!')) {
            if ($matched) { return $false }
        } else {
            $positives++
            if ($matched) { $hit = $true }
        }
    }
    return ($positives -eq 0) -or $hit
}

function Short([string]$s, [int]$n) { if ($s.Length -le $n) { $s } else { '…' + $s.Substring($s.Length - $n + 1) } }

$runs = @(Read-Jsonl (Join-Path $ResultsDir 'runs.jsonl'))
$failures = @(Read-Jsonl (Join-Path $ResultsDir 'failures.jsonl') | Where-Object { Test-IsRealTest ([string](Get-Prop $_ 'test')) })

$cleanRuns = @($runs | Where-Object { (Get-Prop $_ 'commit') -and (Get-Prop $_ 'dirty') -eq $false })
Write-Host ("runs.jsonl: {0} run(s), {1} on a clean commit   failures.jsonl: {2} test failure(s)" -f `
    $runs.Count, $cleanRuns.Count, $failures.Count) -ForegroundColor DarkGray
if ($runs.Count -eq 0) {
    Write-Host "No runs.jsonl yet - FLAKY needs passing runs, which only newer run-tests.ps1 records. Suspects below use failures alone." -ForegroundColor Yellow
}

# Filter of each run, so a failure can be compared against runs that used the same filter.
$runFilter = @{}
foreach ($r in $runs) { $id = Get-Prop $r 'runId'; if ($id) { $runFilter[$id] = [string](Get-Prop $r 'filter') } }

# --- FLAKY ---------------------------------------------------------------------------------

$flaky = [System.Collections.Generic.List[object]]::new()
$cleanFailures = @($failures | Where-Object { (Get-Prop $_ 'commit') -and (Get-Prop $_ 'dirty') -eq $false })
foreach ($g in ($cleanFailures | Group-Object { '{0}|{1}' -f $_.test, $_.commit })) {
    $test = [string]$g.Group[0].test
    $commit = [string]$g.Group[0].commit
    $runner = [string](Get-Prop $g.Group[0] 'runner'); if (-not $runner) { $runner = 'dotnet' }
    $failedRunIds = @($g.Group | ForEach-Object { Get-Prop $_ 'runId' } | Select-Object -Unique)
    $failedFilters = @($failedRunIds | ForEach-Object { $runFilter[$_] } | Select-Object -Unique)

    $passes = @($cleanRuns | Where-Object {
            $_.commit -eq $commit -and
            (Get-Prop $_ 'runId') -notin $failedRunIds -and
            ([string](Get-Prop $_ 'runner') -eq $runner -or -not (Get-Prop $_ 'runner')) -and
            # A run that died outside the tests (pseudo failures, watchdog 124) proves nothing.
            (Get-Prop $_ 'exitCode') -ne 124 -and
            -not (@(Get-Prop $_ 'failed') | Where-Object { $_ -and -not (Test-IsRealTest $_) }) -and
            $test -notin @(Get-Prop $_ 'failed') -and
            (Test-FilterIncludes ([string](Get-Prop $_ 'filter')) $test)
        })
    if ($passes.Count -eq 0) { continue }

    $strong = @($passes | Where-Object { [string](Get-Prop $_ 'filter') -in $failedFilters })
    $flaky.Add([pscustomobject]@{
            Test     = $test
            Commit   = $commit.Substring(0, [Math]::Min(8, $commit.Length))
            Fails    = $failedRunIds.Count
            Passes   = $passes.Count
            Evidence = if ($strong.Count -gt 0) { 'same-filter' } else { 'approx' }
            Last     = Get-Day (@($g.Group | ForEach-Object { [string](Get-Prop $_ 'at') } | Sort-Object)[-1])
        })
}

Write-Host ""
Write-Host "FLAKY - failed and passed on the same clean commit ($($flaky.Count))" -ForegroundColor Cyan
if ($flaky.Count -eq 0) {
    Write-Host "  none (needs a clean-commit failure plus a clean pass of that commit)" -ForegroundColor DarkGray
} else {
    $flaky | Sort-Object @{ e = { $_.Evidence -eq 'same-filter' }; Descending = $true }, @{ e = 'Fails'; Descending = $true }, Test |
        Select-Object -First $Top |
        Format-Table @{ n = 'Test'; e = { Short $_.Test 70 } }, Commit, Fails, Passes, Evidence, Last -AutoSize |
        Out-String -Width 200 | Write-Host
}

# --- SUSPECTS ------------------------------------------------------------------------------

$flakyNames = [System.Collections.Generic.HashSet[string]]::new([string[]]@($flaky | ForEach-Object Test))
$suspects = foreach ($g in ($failures | Group-Object test)) {
    $runIds = @($g.Group | ForEach-Object { Get-Prop $_ 'runId' } | Where-Object { $_ } | Select-Object -Unique)
    $days = @($g.Group | ForEach-Object { Get-Day (Get-Prop $_ 'at') } | Where-Object { $_ } | Sort-Object -Unique)
    if ($runIds.Count -lt 2 -or $days.Count -lt 2) { continue }
    $last = $g.Group | Sort-Object { [string](Get-Prop $_ 'at') } | Select-Object -Last 1
    $msg = ([string](Get-Prop $last 'message')) -replace '\s+', ' '
    [pscustomobject]@{
        Test    = [string]$g.Name
        Runs    = $runIds.Count
        Days    = $days.Count
        First   = $days[0]
        Last    = $days[-1]
        Flaky   = if ($flakyNames.Contains([string]$g.Name)) { 'yes' } else { '' }
        Message = $msg.Substring(0, [Math]::Min(60, $msg.Length))
    }
}
$suspects = @($suspects)

Write-Host "SUSPECTS - failed in >= 2 runs on >= 2 days ($($suspects.Count))" -ForegroundColor Cyan
if ($suspects.Count -eq 0) {
    Write-Host "  none" -ForegroundColor DarkGray
} else {
    $suspects | Sort-Object @{ e = 'Runs'; Descending = $true }, @{ e = 'Last'; Descending = $true } |
        Select-Object -First $Top |
        Format-Table @{ n = 'Test'; e = { Short $_.Test 60 } }, Runs, Days, First, Last, Flaky, Message -AutoSize |
        Out-String -Width 220 | Write-Host
}
