# run-temp.ps1 - one temp root per test/E2E run, removed when the run ends, swept when its owner is gone.
#
# Dot-sourced by run-tests.ps1 and run-e2e.ps1.
#
# Why: the suites wrote straight into %TEMP% and never cleaned up after themselves. One Windows E2E
# box held 1046 `beagle-test-*.db` files from two days of unit runs, 175 `beagle-checks-probe-*`
# dirs and dozens of `beagle-interview-e2e-*` dirs; a killed run's leftovers were never collected
# by anything, because Windows does not empty %TEMP% on its own.
#
# The shape:
#   <temp>\beagle-run-<runId>\owner.json     pid, process start time, machine, runId, kind
#   <temp>\beagle-run-<runId>\...            everything the run's tests put there
#
# The run points its creators at the root through a variable they already read
# (BEAGLE_TEST_TEMP_ROOT for the .NET test host, BEAGLE_E2E_TEMP_ROOT for the Playwright specs).
# TEMP/TMP themselves are deliberately NOT redirected for those processes: the daemon, beaglectl and
# LocalServerDiscovery derive the session server's socket directory from TEMP, so a spec's beaglectl
# would look for the E2E daemon inside the run root and not find it, and a daemon a test started
# would bind (and outlive the run) in a directory about to be deleted.
#
# Removal never forces anything: a file still open is skipped and logged, and the root is tried
# again by the next run's sweep once its owner is gone.
#
# Ownership is decided as DeployLockOwner decides a deploy lock's: the owner is a pid AND its start
# time on this machine. A pid that is gone, or that now belongs to a different process (start time
# differs), is a dead owner and its root is removed. Anything uncertain - another machine's root on
# a shared TEMP, a root with no readable owner.json - is left alone unless it is older than
# $RunTempUnownedMaxAgeHours.

$script:RunTempPrefix = 'beagle-run-'
$script:RunTempUnownedMaxAgeHours = 24

function Get-RunTempBase { [IO.Path]::GetTempPath() }

function Get-ProcessStartUtc([int]$ProcessId) {
    try { return (Get-Process -Id $ProcessId -ErrorAction Stop).StartTime.ToUniversalTime() } catch { return $null }
}

# Creates the root and its owner record. Returns the full path, or $null when it could not be made
# (the run then goes on without one: a temp root is housekeeping, never a reason to fail a run).
function New-RunTempRoot([string]$RunId, [string]$Kind) {
    $safe = ($RunId -replace '[^A-Za-z0-9._-]', '-')
    $root = Join-Path (Get-RunTempBase) "$($script:RunTempPrefix)$safe"
    try {
        if (Test-Path -LiteralPath $root) { $root = "$root-$((Get-Random -Maximum 0xFFFF).ToString('x4'))" }
        New-Item -ItemType Directory -Path $root -Force -ErrorAction Stop | Out-Null
        $started = Get-ProcessStartUtc $PID
        [ordered]@{
            pid       = $PID
            # Ticks, not only an ISO string: ConvertFrom-Json turns an ISO string back into a DateTime
            # in local time, which then never compares equal to the process's start.
            startTicks = if ($started) { $started.Ticks } else { $null }
            start     = if ($started) { $started.ToString('o') } else { $null }
            machine   = [Environment]::MachineName
            runId     = $RunId
            kind      = $Kind
            createdAt = (Get-Date).ToUniversalTime().ToString('o')
        } | ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $root 'owner.json') -Encoding utf8 -ErrorAction Stop
        Write-Host "run-temp: $root" -ForegroundColor DarkGray
        return $root
    } catch {
        Write-Host "run-temp: could not create a temp root ($($_.Exception.Message)); the run writes to the plain temp directory" -ForegroundColor Yellow
        return $null
    }
}

# Deletes a root, skipping whatever is still in use. Returns the bytes freed (best effort).
function Remove-RunTempRoot([string]$Root, [string]$Why = 'run ended') {
    if (-not $Root -or -not (Test-Path -LiteralPath $Root)) { return 0 }
    $before = 0
    try { $before = [long](Get-ChildItem -LiteralPath $Root -Recurse -Force -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum } catch { }
    $errs = $null
    # -Force removes read-only and hidden files; it does not close anyone's handles. An item in use
    # fails, is reported below, and stays for the next sweep.
    Remove-Item -LiteralPath $Root -Recurse -Force -ErrorAction SilentlyContinue -ErrorVariable errs
    $left = 0; $after = 0
    if (Test-Path -LiteralPath $Root) {
        $rest = @(Get-ChildItem -LiteralPath $Root -Recurse -Force -ErrorAction SilentlyContinue)
        $left = $rest.Count
        $after = [long]($rest | Where-Object { -not $_.PSIsContainer } | Measure-Object Length -Sum).Sum
    }
    $freed = [math]::Max(0, $before - $after)
    if ($left -gt 0) {
        $first = @($errs | Select-Object -First 3 | ForEach-Object { $_.Exception.Message }) -join ' | '
        Write-Host ("run-temp: removed {0} ({1}), {2:N1} MB freed; {3} item(s) still in use were left for a later sweep: {4}" -f $Root, $Why, ($freed / 1MB), $left, $first) -ForegroundColor Yellow
    } else {
        Write-Host ("run-temp: removed {0} ({1}), {2:N1} MB freed" -f $Root, $Why, ($freed / 1MB)) -ForegroundColor DarkGray
    }
    return $freed
}

# 'alive' | 'dead' | 'unknown' for a root's owner.
function Get-RunTempOwnerState([string]$Root) {
    $ownerFile = Join-Path $Root 'owner.json'
    try { $o = Get-Content -LiteralPath $ownerFile -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop } catch { return 'unknown' }
    if (-not $o.pid -or -not $o.machine) { return 'unknown' }
    if ([string]$o.machine -ne [Environment]::MachineName) { return 'unknown' }
    $start = Get-ProcessStartUtc ([int]$o.pid)
    if ($null -eq $start) { return 'dead' }                 # no such process
    if (-not $o.startTicks) { return 'unknown' }             # alive pid, nothing to compare it with
    # Whole seconds of slack: some platforms report the start time rounded.
    if ([math]::Abs(($start.Ticks - [long]$o.startTicks) / 1e7) -le 2) { return 'alive' }
    return 'dead'                                            # the pid was reused by another process
}

# Removes the roots earlier runs left behind when their owner is provably gone.
function Clear-StaleRunTempRoots([string]$Except) {
    $base = Get-RunTempBase
    $roots = @(Get-ChildItem -LiteralPath $base -Directory -Force -Filter "$($script:RunTempPrefix)*" -ErrorAction SilentlyContinue)
    $total = 0
    foreach ($r in $roots) {
        if ($Except -and $r.FullName -eq $Except) { continue }
        $state = Get-RunTempOwnerState $r.FullName
        $why = $null
        if ($state -eq 'dead') { $why = 'its run is gone' }
        elseif ($state -eq 'unknown' -and $r.LastWriteTime -lt (Get-Date).AddHours(-$script:RunTempUnownedMaxAgeHours)) {
            $why = "no verifiable owner, older than $($script:RunTempUnownedMaxAgeHours)h"
        }
        if ($why) { $total += Remove-RunTempRoot $r.FullName $why }
    }
    return $total
}
