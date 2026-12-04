# The scheduler side of test resource sampling (scripts/test-resources.ps1), kept apart because the
# fleet is an optional plugin: core never depends on it (CoreFleetBoundaryInvariantTests), and
# nothing here is required. Dot-sourced; defines Get-FleetLoad.
#
# What it answers: at this moment, is anything else booked on this host besides the test run?
# Two sources, in order:
#   beaglectl  the BeagleTerm fleet scheduler's allocation view (`beaglectl fleet top --json`), when a
#              beaglectl in reach answers and lists this machine. Allocations of `tman` source carry
#              the tman run id, so the run's own booking ($env:TMAN_RUN_ID) is told apart.
#   tman       the host's own admission view (`tman queue --json`): what each queue admitted, what
#              it booked, and the load no admitted run accounts for (unattributed).
# Neither -> source "none", every other field null. The caller then cannot call a moment "clean".
#
# Returned hashtable (flat, merged into each sample):
#   source             "beaglectl" | "tman" | "none"
#   budgetCores        core budget of the host's queues
#   otherAdmitted      admitted runs/holds on this host that are not this run
#   otherBookedCores   cores those book
#   unattributedCores  host load no admitted run accounts for (tman only; null from beaglectl)
#   exclusive          this run holds its queue exclusively (`tman run --exclusive`)

function Invoke-FleetJson([string]$exe, [string[]]$argv, [int]$timeoutMs = 5000) {
    $cmd = Get-Command $exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $cmd) { return $null }
    try {
        $psi = [System.Diagnostics.ProcessStartInfo]::new($cmd.Source)
        foreach ($a in $argv) { $psi.ArgumentList.Add($a) }
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.UseShellExecute = $false
        $p = [System.Diagnostics.Process]::Start($psi)
        $out = $p.StandardOutput.ReadToEndAsync()
        if (-not $p.WaitForExit($timeoutMs)) { try { $p.Kill($true) } catch { }; return $null }
        if ($p.ExitCode -ne 0) { return $null }
        return $out.Result | ConvertFrom-Json -Depth 20
    } catch {
        return $null
    }
}

function Test-OwnEntry($id, $entryPids, $ownPids) {
    if ($env:TMAN_RUN_ID -and $id -eq $env:TMAN_RUN_ID) { return $true }
    foreach ($p in $entryPids) { if ($p -and $ownPids -and $ownPids.Contains([int]$p)) { return $true } }
    $false
}

function Get-FleetLoad {
    param([System.Collections.Generic.HashSet[int]]$OwnPids)

    $none = @{ source = 'none'; budgetCores = $null; otherAdmitted = $null; otherBookedCores = $null; unattributedCores = $null; exclusive = $null }
    if ($env:BEAGLE_TEST_FLEET -eq 'off') { return $none }

    # BeagleTerm's scheduler: the fleet-wide picture, filtered to this machine.
    $snap = Invoke-FleetJson 'beaglectl' @('fleet', 'top', '--json')
    if ($snap -and $snap.machines) {
        $me = [Environment]::MachineName
        $m = $snap.machines | Where-Object { $_.name -ieq $me -or $_.host -ieq $me -or ($_.host -split '\.')[0] -ieq $me } | Select-Object -First 1
        if ($m) {
            $mine = @($snap.allocations | Where-Object { $_.machine -eq $m.name -and $_.state -in @('admitted', 'running', 'held') })
            $others = @($mine | Where-Object { -not (Test-OwnEntry $_.id @() $OwnPids) })
            $ownExclusive = @($mine | Where-Object { (Test-OwnEntry $_.id @() $OwnPids) -and $_.exclusive }).Count -gt 0
            return @{
                source = 'beaglectl'
                budgetCores = ($m.queues | ForEach-Object { $_.budget.cores } | Measure-Object -Sum).Sum
                otherAdmitted = $others.Count
                otherBookedCores = [math]::Round((($others | ForEach-Object { if ($_.cores) { $_.cores } else { 0 } }) | Measure-Object -Sum).Sum, 2)
                unattributedCores = $null
                exclusive = $ownExclusive
            }
        }
    }

    # The host's tman: exact for this machine, and it measures unattributed load.
    $q = Invoke-FleetJson 'tman' @('queue', '--json')
    if ($q -and $q.queues) {
        $admitted = @($q.queues | ForEach-Object { $_.admitted } | Where-Object { $_ })
        $others = @($admitted | Where-Object { -not (Test-OwnEntry $_.id @($_.pid, $_.runnerPid) $OwnPids) })
        $own = @($admitted | Where-Object { Test-OwnEntry $_.id @($_.pid, $_.runnerPid) $OwnPids })
        return @{
            source = 'tman'
            budgetCores = ($q.queues | ForEach-Object { $_.budget.cores } | Measure-Object -Sum).Sum
            otherAdmitted = $others.Count
            otherBookedCores = [math]::Round((($others | ForEach-Object { if ($_.cores) { $_.cores } else { 0 } }) | Measure-Object -Sum).Sum, 2)
            unattributedCores = [math]::Round((($q.queues | ForEach-Object { if ($_.unattributed) { $_.unattributed.cores } else { 0 } }) | Measure-Object -Sum).Sum, 2)
            exclusive = @($own | Where-Object { $_.exclusive }).Count -gt 0
        }
    }

    $none
}
