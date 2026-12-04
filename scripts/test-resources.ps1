# Samples the machine's load for the length of a test run, so a perf budget overrun
# (test-results/perf-budgets.jsonl) can be told apart: slow code, or a busy machine.
#
# Started by scripts/run-tests.ps1 beside every run (and by the CI test jobs); stops when the process
# it watches exits, when -StopFile appears, or after -MaxMinutes. Cheap on purpose: one process
# listing and one memory read per sample, every -IntervalSeconds (default 5).
#
#   pwsh scripts/test-resources.ps1 -RunId <id> -WatchPid <pid> [-RootPid <pid>] [-IntervalSeconds 5]
#   pwsh scripts/test-resources.ps1 -RunId <id> -RootAncestorName Runner.Worker -StopFile <path>   # a CI job
#
# Output: test-results/runs/<runId>.resources.jsonl, one flat JSON object per sample:
#   at                  ISO-8601 UTC
#   runId               the run sampled
#   machine, os, cpus   host name, "windows" | "linux" | "macos", the machine's logical processors
#   cpuQuota            processors this run may use (a cgroup/job limit such as fleet-run's), else = cpus
#   cpuPct              whole-machine CPU over the interval, 0-100 (all processes)
#   ownCpuPct           the run's own process tree (-RootPid and its descendants), 0-100
#   foreignCpuPct       cpuPct - ownCpuPct: everything that is NOT this run
#   topForeign          the three busiest processes outside the run, "name:pct;name:pct;..."
#   load1               1-minute load average (Linux/macOS), else null
#   procQueue           processor queue length (Windows), else null
#   memTotalMb, memAvailMb
#   commitPct           committed / commit limit, 0-100 (Windows), else null
#   fleetSource         where the booked-work view came from: "beaglectl" | "tman" | "none"
#   fleetBudgetCores    the host queue's core budget
#   fleetOtherAdmitted  runs admitted on this host's queues that are not this run
#   fleetOtherBookedCores  cores those runs booked
#   fleetUnattributedCores load on the host that no admitted run accounts for
#   fleetExclusive      this run holds its queue exclusively (tman run --exclusive)
#
# The fleet columns come from scripts/test-resources-fleet.ps1, the optional scheduler side: a
# BeagleTerm fleet (beaglectl fleet top) or the host's tman. Without either they are null and
# fleetSource is "none", and classification (scripts/perf-budgets.ps1) can only say "overloaded"
# or "unknown", never "clean".
param(
    [Parameter(Mandatory)] [string]$RunId,
    [int]$WatchPid = 0,
    [int]$RootPid = 0,
    # CI: the run's root is an ancestor by name (Runner.Worker), so every step of the job is "own".
    [string]$RootAncestorName,
    [int]$IntervalSeconds = 5,
    [double]$MaxMinutes = 120,
    [string]$StopFile,
    [string]$Out
)

$ErrorActionPreference = 'Continue'
$repo = Split-Path $PSScriptRoot -Parent
if (-not $Out) { $Out = Join-Path $repo "test-results/runs/$RunId.resources.jsonl" }
New-Item -ItemType Directory -Force -Path (Split-Path $Out -Parent) | Out-Null
if ($RootPid -eq 0) { $RootPid = $WatchPid }

. (Join-Path $PSScriptRoot 'test-resources-fleet.ps1')

$osName = if ($IsWindows) { 'windows' } elseif ($IsMacOS) { 'macos' } else { 'linux' }
# The machine's logical processors, not the run's CPU quota (.NET's ProcessorCount honours a cgroup
# or job limit, e.g. fleet-run's): load is measured against the whole machine.
$cpuQuota = [Environment]::ProcessorCount
$cpus = $cpuQuota
if ($IsLinux) {
    try { $cpus = @([System.IO.File]::ReadAllLines('/proc/cpuinfo') | Where-Object { $_ -match '^processor\s*:' }).Count } catch { }
} elseif ($IsWindows -and $env:NUMBER_OF_PROCESSORS) {
    $cpus = [int]$env:NUMBER_OF_PROCESSORS
}
if ($cpus -lt 1) { $cpus = $cpuQuota }
$machine = [Environment]::MachineName
$clockTicks = 100.0  # USER_HZ on every Linux this runs on

# pid -> @{ ppid; name; cpuSeconds }
function Get-ProcessTable {
    $table = @{}
    if ($IsWindows) {
        foreach ($p in Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId, Name, UserModeTime, KernelModeTime -ErrorAction SilentlyContinue) {
            $table[[int]$p.ProcessId] = @{
                ppid = [int]$p.ParentProcessId; name = $p.Name
                cpu = ([double]$p.UserModeTime + [double]$p.KernelModeTime) / 1e7
            }
        }
    } elseif ($IsLinux) {
        foreach ($d in [System.IO.Directory]::EnumerateDirectories('/proc')) {
            $leaf = [System.IO.Path]::GetFileName($d)
            if ($leaf -notmatch '^\d+$') { continue }
            try { $stat = [System.IO.File]::ReadAllText("$d/stat") } catch { continue }
            # comm is in parentheses and may contain spaces: split after the LAST ')'.
            $close = $stat.LastIndexOf(')')
            if ($close -lt 0) { continue }
            $f = $stat.Substring($close + 2).Split(' ')
            # after comm: state(0) ppid(1) ... utime(11) stime(12)
            $table[[int]$leaf] = @{
                ppid = [int]$f[1]; name = $stat.Substring($stat.IndexOf('(') + 1, $close - $stat.IndexOf('(') - 1)
                cpu = ([double]$f[11] + [double]$f[12]) / $clockTicks
            }
        }
    } else {
        foreach ($p in Get-Process -ErrorAction SilentlyContinue) {
            try { $table[$p.Id] = @{ ppid = [int]$p.Parent.Id; name = $p.ProcessName; cpu = [double]$p.CPU } } catch { }
        }
    }
    $table
}

function Get-Tree($table, [int]$root) {
    $children = @{}
    foreach ($kv in $table.GetEnumerator()) {
        $pp = $kv.Value.ppid
        if (-not $children.ContainsKey($pp)) { $children[$pp] = [System.Collections.Generic.List[int]]::new() }
        $children[$pp].Add($kv.Key)
    }
    $tree = [System.Collections.Generic.HashSet[int]]::new()
    $stack = [System.Collections.Generic.Stack[int]]::new()
    if ($root -gt 0) { $stack.Push($root) }
    while ($stack.Count -gt 0) {
        $p = $stack.Pop()
        if (-not $tree.Add($p)) { continue }
        if ($children.ContainsKey($p)) { foreach ($c in $children[$p]) { $stack.Push($c) } }
    }
    , $tree  # the comma keeps PowerShell from unrolling the set into an object[]
}

function Get-Memory {
    if ($IsWindows) {
        $os = Get-CimInstance Win32_OperatingSystem -Property TotalVisibleMemorySize, FreePhysicalMemory, TotalVirtualMemorySize, FreeVirtualMemory -ErrorAction SilentlyContinue
        if (-not $os) { return @{} }
        $commit = if ($os.TotalVirtualMemorySize -gt 0) {
            [math]::Round(100 * (1 - $os.FreeVirtualMemory / $os.TotalVirtualMemorySize), 1) } else { $null }
        return @{ total = [math]::Round($os.TotalVisibleMemorySize / 1024); avail = [math]::Round($os.FreePhysicalMemory / 1024); commit = $commit }
    }
    if ($IsLinux) {
        $m = @{}
        foreach ($l in [System.IO.File]::ReadAllLines('/proc/meminfo')) {
            if ($l -match '^(MemTotal|MemAvailable):\s+(\d+)') { $m[$Matches[1]] = [double]$Matches[2] }
        }
        return @{ total = [math]::Round($m.MemTotal / 1024); avail = [math]::Round($m.MemAvailable / 1024); commit = $null }
    }
    @{}
}

function Get-LoadSignals {
    if ($IsWindows) {
        $q = (Get-CimInstance Win32_PerfFormattedData_PerfOS_System -Property ProcessorQueueLength -ErrorAction SilentlyContinue).ProcessorQueueLength
        return @{ load1 = $null; queue = $q }
    }
    try {
        $l = [System.IO.File]::ReadAllText('/proc/loadavg').Split(' ')[0]
        return @{ load1 = [double]::Parse($l, [Globalization.CultureInfo]::InvariantCulture); queue = $null }
    } catch {
        return @{ load1 = $null; queue = $null }
    }
}

$deadline = (Get-Date).AddMinutes($MaxMinutes)
$prev = Get-ProcessTable
if ($RootAncestorName) {
    $p = $PID
    for ($i = 0; $i -lt 32 -and $prev.ContainsKey($p); $i++) {
        if ($prev[$p].name -like "$RootAncestorName*") { $RootPid = $p; break }
        $p = $prev[$p].ppid
    }
}
$prevAt = [Diagnostics.Stopwatch]::StartNew()
$fleetEvery = [math]::Max(1, [math]::Ceiling(15 / $IntervalSeconds))  # the scheduler view at most every ~15s
$tick = 0
$fleet = $null

while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds $IntervalSeconds
    if ($WatchPid -gt 0 -and -not (Get-Process -Id $WatchPid -ErrorAction SilentlyContinue)) { break }
    if ($StopFile -and (Test-Path $StopFile)) { break }

    try {
        $now = Get-ProcessTable
        $elapsed = $prevAt.Elapsed.TotalSeconds
        $prevAt.Restart()
        $tree = Get-Tree $now $RootPid
        $capacity = [math]::Max(0.001, $elapsed * $cpus)
        $total = 0.0; $own = 0.0
        $foreign = [System.Collections.Generic.List[object]]::new()
        foreach ($kv in $now.GetEnumerator()) {
            $before = $prev[$kv.Key]
            # A process that started this interval counts from zero; a reused pid with a smaller
            # total is a new process too.
            $delta = if ($before -and $before.cpu -le $kv.Value.cpu) { $kv.Value.cpu - $before.cpu } else { $kv.Value.cpu }
            if ($delta -le 0) { continue }
            if ($IsWindows -and $kv.Key -eq 0) { continue } # System Idle Process
            $total += $delta
            if ($tree.Contains($kv.Key)) { $own += $delta } else { $foreign.Add(@{ name = $kv.Value.name; d = $delta }) }
        }
        $prev = $now

        $cpuPct = [math]::Min(100, [math]::Round(100 * $total / $capacity, 1))
        $ownPct = [math]::Min(100, [math]::Round(100 * $own / $capacity, 1))
        $top = ($foreign | Group-Object { $_.name } | ForEach-Object {
                @{ name = $_.Name; d = ($_.Group | ForEach-Object { $_.d } | Measure-Object -Sum).Sum } } |
            Sort-Object { $_.d } -Descending | Select-Object -First 3 |
            ForEach-Object { '{0}:{1}' -f $_.name, [math]::Round(100 * $_.d / $capacity, 1) }) -join ';'

        if ($tick % $fleetEvery -eq 0) {
            # The run's own booking may be an ancestor (tman run / fleet-run wrap the runner), so the
            # scheduler is asked about the tree plus the chain above it.
            $ownPids = [System.Collections.Generic.HashSet[int]]::new($tree)
            $p = $RootPid
            for ($i = 0; $i -lt 16 -and $p -gt 1 -and $now.ContainsKey($p); $i++) { [void]$ownPids.Add($p); $p = $now[$p].ppid }
            $fleet = Get-FleetLoad -OwnPids $ownPids
        }
        $tick++

        $mem = Get-Memory
        $sig = Get-LoadSignals
        $row = [ordered]@{
            at = (Get-Date).ToUniversalTime().ToString('o'); runId = $RunId
            machine = $machine; os = $osName; cpus = $cpus; cpuQuota = $cpuQuota
            cpuPct = $cpuPct; ownCpuPct = $ownPct; foreignCpuPct = [math]::Max(0, [math]::Round($cpuPct - $ownPct, 1))
            topForeign = $top; load1 = $sig.load1; procQueue = $sig.queue
            memTotalMb = $mem.total; memAvailMb = $mem.avail; commitPct = $mem.commit
            fleetSource = $fleet.source; fleetBudgetCores = $fleet.budgetCores
            fleetOtherAdmitted = $fleet.otherAdmitted; fleetOtherBookedCores = $fleet.otherBookedCores
            fleetUnattributedCores = $fleet.unattributedCores; fleetExclusive = $fleet.exclusive
        }
        Add-Content -Path $Out -Value ($row | ConvertTo-Json -Compress)
    } catch {
        # A sampler must never take a run down; a missed sample is just a gap (said on stderr).
        Write-Warning "test-resources: sample failed: $($_.Exception.Message) at $($_.InvocationInfo.ScriptLineNumber)"
    }
}
