# What runs out of an install directory, and how each kind is stopped and brought back. Dot-sourced by
# install-windows.ps1; written to run under Windows PowerShell 5.1 as well as pwsh.
#
# EVERY process whose image is under the directory counts, not a list of names. The list used to be the GUI and
# the daemon, and the web host add-on (beagle-web, `beaglectl web start`) — which also runs from the directory —
# held it open: the swap failed with "something still holds it open" and rolled back, until it was killed by
# hand. Matching on the image path finds the next add-on too; matching on the command line as well finds what
# runs as `dotnet <dll>` from the directory (the daemon), whose image is dotnet.exe.
#
# Roles, because each is stopped its own way:
#   gui           BeagleTerm.exe — the user's window (windows-gui-close.ps1)
#   web-launcher  BeagleTerm.exe --serve — runs the add-on hidden (a log-in entry); exits when the add-on does
#   web           beagle-web.exe / dotnet beagle-web.dll — asked through its exit event, then killed
#   daemon        BeagleTerm.SessionServer — asked through --stop-local, then killed
#   other         anything else under the directory — killed

# True when $Process runs from $AppDir: its image is under it, or its command line names something under it.
# The trailing separator keeps a sibling (beagle-term.new, beagle-term-dev) from matching.
function Test-UnderDir($Process, [string]$AppDir) {
    $prefix = $AppDir.TrimEnd('\') + '\'
    ($Process.ExecutablePath -and $Process.ExecutablePath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) -or
    ($Process.CommandLine -and $Process.CommandLine.IndexOf($prefix, [StringComparison]::OrdinalIgnoreCase) -ge 0)
}

# Every process running from $AppDir, except this script and the processes that started it (their command
# lines may well name the directory).
function Get-ProcessesUnderDir([string]$AppDir) {
    $all = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)
    $byId = @{}
    foreach ($p in $all) { $byId[[int]$p.ProcessId] = $p }
    $mine = @{}
    $id = $PID
    while ($id -and -not $mine.ContainsKey($id)) {
        $mine[$id] = $true
        $id = if ($byId.ContainsKey($id)) { [int]$byId[$id].ParentProcessId } else { 0 }
    }
    @($all | Where-Object { -not $mine.ContainsKey([int]$_.ProcessId) -and (Test-UnderDir $_ $AppDir) })
}

function Get-AppDirRole($Process) {
    $name = "$($Process.Name)"
    $cmd = "$($Process.CommandLine)"
    if ($name -ieq 'BeagleTerm.exe') {
        if ($cmd -match '(^|\s)--serve(\s|$)') { 'web-launcher' } else { 'gui' }
    }
    elseif ($name -ieq 'beagle-web.exe' -or $cmd -match 'beagle-web\.dll') { 'web' }
    elseif ($name -ieq 'BeagleTerm.SessionServer.exe' -or $cmd -match 'BeagleTerm\.SessionServer\.dll') { 'daemon' }
    else { 'other' }
}

function Format-ProcessList($Processes) {
    (@($Processes) | ForEach-Object { "$($_.Name) (pid $($_.ProcessId))" }) -join ', '
}

# How to start the web add-on again, one entry per running host: its command line, verbatim. A host started by a
# `BeagleTerm.exe --serve` launcher is recorded as the launcher (which starts the add-on hidden), never twice.
function Get-WebAddonLaunches($Processes) {
    $launchers = @($Processes | Where-Object { (Get-AppDirRole $_) -eq 'web-launcher' })
    $launcherIds = @($launchers | ForEach-Object { [int]$_.ProcessId })
    $hosts = @($Processes | Where-Object { (Get-AppDirRole $_) -eq 'web' -and $launcherIds -notcontains [int]$_.ParentProcessId })
    @(@($launchers) + @($hosts) | Where-Object { $_.CommandLine } | ForEach-Object {
        [pscustomobject]@{ Name = $_.Name; ProcessId = [int]$_.ProcessId; CommandLine = $_.CommandLine }
    })
}

# The named event a web host stops on (WebHostExitEvent in src/BeagleTerm/App/RemoteAccess, and beaglectl's
# webExitEventName): change the three together. `Session\<id>\` reaches another session's `Local\`.
function Get-WebExitEventName([int]$ProcessId, [int]$TargetSession, [int]$FromSession) {
    if ($TargetSession -eq $FromSession) { "Local\beagle-web.$ProcessId.Exit" }
    else { "Session\$TargetSession\beagle-web.$ProcessId.Exit" }
}

function Send-WebExitRequest([int]$ProcessId, [int]$Session) {
    $self = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $name = Get-WebExitEventName $ProcessId $Session $self
    $handle = $null
    try {
        if (-not [Threading.EventWaitHandle]::TryOpenExisting($name, [ref]$handle)) { return $false }
        return $handle.Set()
    } catch {
        return $false
    } finally {
        if ($handle) { $handle.Dispose() }
    }
}

# Stops the web add-on: each host through its exit event (it releases its lock and removes web.json, as on
# SIGTERM), a kill after $TimeoutSec; then its launchers, which exit when their host does.
function Stop-WebAddon {
    param(
        [Parameter(Mandatory)]$Processes,
        [int]$TimeoutSec = 10,
        [scriptblock]$Log = { param($m) Write-Host $m }
    )
    $ordered = @(@($Processes | Where-Object { (Get-AppDirRole $_) -eq 'web' }) +
        @($Processes | Where-Object { (Get-AppDirRole $_) -eq 'web-launcher' }))
    foreach ($w in $ordered) {
        $p = Get-Process -Id $w.ProcessId -ErrorAction SilentlyContinue
        if (-not $p) { continue }
        [void]$p.Handle # held: the kill below can never hit a reused pid
        $role = Get-AppDirRole $w
        $asked = ($role -eq 'web') -and (Send-WebExitRequest $w.ProcessId ([int]$w.SessionId))
        $wait = if ($asked) { $TimeoutSec } elseif ($role -eq 'web-launcher') { 5 } else { 0 }
        $how = 'killed'
        if ($wait -gt 0 -and $p.WaitForExit($wait * 1000)) { $how = if ($asked) { 'stopped politely (exit event)' } else { 'exited with its host' } }
        elseif ($p.HasExited) { $how = 'exited' }
        else {
            try { $p.Kill() } catch { }
            [void]$p.WaitForExit(5000)
            $how = if ($asked) { "KILLED: it did not stop within ${TimeoutSec}s of its exit event" } else { 'killed' }
        }
        & $Log "  $($w.Name) pid $($w.ProcessId) $how"
    }
}

# Starts $CommandLine detached from this script, its console and its session's job: an install over ssh runs
# in a job that ends every child with the session, and Win32_Process.Create makes the process a child of the
# WMI service instead. The window is hidden (a console app such as beagle-web would otherwise open one). Returns
# the new pid; throws when Windows refuses.
function Start-DetachedCommandLine([string]$CommandLine, [string]$WorkingDirectory) {
    $class = Get-CimClass -ClassName Win32_ProcessStartup -Namespace root/cimv2
    $startup = New-CimInstance -CimClass $class -ClientOnly -Property @{ ShowWindow = [uint16]0 }
    $r = Invoke-CimMethod -ClassName Win32_Process -Namespace root/cimv2 -MethodName Create -Arguments @{
        CommandLine = $CommandLine
        CurrentDirectory = $WorkingDirectory
        ProcessStartupInformation = $startup
    }
    if ($r.ReturnValue -ne 0) { throw "Win32_Process.Create returned $($r.ReturnValue)" }
    [int]$r.ProcessId
}

# The executable a command line starts: its first token, quoted or not.
function Get-CommandLineExecutable([string]$CommandLine) {
    $s = $CommandLine.TrimStart()
    if ($s.StartsWith('"')) {
        $end = $s.IndexOf('"', 1)
        if ($end -gt 0) { return $s.Substring(1, $end - 1) }
        return $s.Substring(1)
    }
    ($s -split '\s', 2)[0]
}
