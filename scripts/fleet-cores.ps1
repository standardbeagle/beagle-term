# The booking a fleet runner gave this run, as MSBuild arguments.
#
# fleet-run books N cores and exports FLEET_RUN_CORES=N (and DOTNET_PROCESSOR_COUNT=N). A `dotnet
# build`/`test`/`publish` with no -m: starts one MSBuild node per logical CPU it believes it has, and each
# node's compiler fans out again, so a 4-core booking measured 8.2 cores on a build host during the build
# phase of `tman testf` (the fleet's over-use monitor flagged it). -m:N holds the node count to the booking.
# Unset (a developer's machine, Windows, CI) this adds nothing and every build is as it was.
#
# Dot-source it for the function:    . (Join-Path $PSScriptRoot 'fleet-cores.ps1')
#                                    & dotnet build x.sln @(Get-FleetMsBuildArgs)
# Or run it as dotnet with the cap:  pwsh -NoProfile -File scripts/fleet-cores.ps1 build BeagleTerm.sln
#
# No param() block: the forwarded dotnet arguments carry `--flags` pwsh would try to bind.

function Get-FleetMsBuildArgs {
    $n = 0
    if ([int]::TryParse("$env:FLEET_RUN_CORES", [ref]$n) -and $n -gt 0) { return @("-m:$n") }
    return @()
}

if ($MyInvocation.InvocationName -ne '.' -and $args.Count -gt 0) {
    # Before a bare `--`: what follows it is `dotnet test`'s runsettings, not MSBuild's.
    $all = @($args); $cut = [Array]::IndexOf($all, '--')
    $capped = if ($cut -lt 0) { $all + @(Get-FleetMsBuildArgs) }
              elseif ($cut -eq 0) { @(Get-FleetMsBuildArgs) + $all }
              else { @($all[0..($cut - 1)]) + @(Get-FleetMsBuildArgs) + @($all[$cut..($all.Count - 1)]) }
    & dotnet @capped
    exit $LASTEXITCODE
}
