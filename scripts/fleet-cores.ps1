# The booking a fleet runner gave this run, as MSBuild arguments.
#
# fleet-run books N cores and exports FLEET_RUN_CORES=N (and DOTNET_PROCESSOR_COUNT=N). A `dotnet
# build`/`test`/`publish` with no -m: starts one MSBuild node per logical CPU it believes it has, and each
# node's compiler fans out again, so a 4-core booking measured 8.2 cores on a build host during the build
# phase of `tman testf` (the fleet's over-use monitor flagged it). -m:N holds the node count to the booking.
# Unset (a developer's machine, Windows, CI) this adds nothing and every build is as it was.
#
# -m:N and DOTNET_PROCESSOR_COUNT=N were not enough: a 6-core `tman testf` still ran 9-11 cores for ~40s.
# The compilers did it. Each csc ran 7-10 cores on its own: its thread pool grows past ProcessorCount
# whenever queued work waits (45-60 threads), and csc asks for server GC (a GC and a background-GC thread
# per processor). scripts/fleet-cores.props, imported by Directory.Build.props, gives each compiler under a
# booking max(2, N/2) processors and pool workers, workstation GC and no tiered PGO. Clean build of
# tests/BeagleTerm.Tests under a 6-core booking (fleet-run --cores 6, 1s /proc samples of the run's tree,
# 3 interleaved runs each, a 32-core buildhostN, 2026-12-21):
#                         wall      CPU-s     mean cores  peak (3s)  seconds over 6
#   -m:6 + PC=6 (before)  46-47s    232-247   5.0-5.4     8.5-8.9    23-24
#   + compiler cap        46s       121-125   2.7         4.9-5.2    0-1
# Each part alone fell short: pool workers capped, ProcessorCount halved, or workstation GC still peaked
# 6.5-8.8; -m:3 with workstation GC held 6 but built ~40% slower; csc -parallel- held 6 at 1.8-2.5x the time.
#
# Dot-source it for the function:    . (Join-Path $PSScriptRoot 'fleet-cores.ps1')
#                                    & dotnet build x.sln @(Get-FleetMsBuildArgs)
# Or run it as dotnet with the cap:  pwsh -NoProfile -File scripts/fleet-cores.ps1 build BeagleTerm.sln
#
# No param() block: the forwarded dotnet arguments carry `--flags` pwsh would try to bind.

# The booked core count, or 0 when no fleet runner booked this run.
function Get-FleetCores {
    $n = 0
    if ([int]::TryParse("$env:FLEET_RUN_CORES", [ref]$n) -and $n -gt 0) { return $n }
    return 0
}

function Get-FleetMsBuildArgs {
    $n = Get-FleetCores
    if ($n -gt 0) { return @("-m:$n") }
    return @()
}

# xUnit's parallelism under a booking: `dotnet test` runsettings (they follow a bare `--`), or nothing.
# xunit.runner.json's "0.5x" multiplies Environment.ProcessorCount, which is the booking only while
# DOTNET_PROCESSOR_COUNT says so (Use-FleetProcessorCount); an explicit count needs neither.
#
# Two tests per booked core, up to 8 at once (a booking of more than 8 keeps one per core): the tests wait more
# than they compute. The gate of one commit under one 4-core booking (a 32-core Linux runner, 26 Dec 2026, in this order):
#   threads   test phase   CPU-s   throttled
#   4         168.7s       257     0s
#   8         113.7s       248     0.8s
#   8         128.1s       249     0.9s
#   4         156.5s       250     0s
# More than 8 was not measured.
function Get-FleetXunitSettings {
    $n = Get-FleetCores
    if ($n -gt 0) { return @("xUnit.MaxParallelThreads=$([Math]::Max($n, [Math]::Min(2 * $n, 8)))") }
    return @()
}

# Every .NET process this script starts (MSBuild nodes, each csc's parallel compile, the test host's
# thread pool and xUnit's "0.5x", the pwsh and daemons the tests spawn) sizes itself from
# Environment.ProcessorCount, i.e. from DOTNET_PROCESSOR_COUNT when it is set. fleet-run exports it for a
# queued run, but a run under `fleet-run hold` gets FLEET_RUN_CORES alone, and there every one of them saw
# the whole machine. Lowered to the booking, never raised; nothing without one. Applied as this file loads,
# dot-sourced or run, so every script that takes -m:N from it gets this too.
function Use-FleetProcessorCount {
    $n = Get-FleetCores
    if ($n -le 0) { return }
    $have = 0
    if (-not ([int]::TryParse("$env:DOTNET_PROCESSOR_COUNT", [ref]$have) -and $have -gt 0 -and $have -le $n)) {
        $env:DOTNET_PROCESSOR_COUNT = "$n"
    }
}

Use-FleetProcessorCount

if ($MyInvocation.InvocationName -ne '.' -and $args.Count -gt 0) {
    # Before a bare `--`: what follows it is `dotnet test`'s runsettings, not MSBuild's.
    $all = @($args); $cut = [Array]::IndexOf($all, '--')
    $capped = if ($cut -lt 0) { $all + @(Get-FleetMsBuildArgs) }
              elseif ($cut -eq 0) { @(Get-FleetMsBuildArgs) + $all }
              else { @($all[0..($cut - 1)]) + @(Get-FleetMsBuildArgs) + @($all[$cut..($all.Count - 1)]) }
    & dotnet @capped
    exit $LASTEXITCODE
}
