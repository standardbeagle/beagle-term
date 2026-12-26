# What runs out of an install directory, and how each kind is stopped and brought back. Dot-sourced by
# install-windows.ps1; written to run under Windows PowerShell 5.1 as well as pwsh.
#
# EVERY process whose image is under the directory counts, not a list of names. The list used to be the GUI and
# the daemon, and the web host add-on (beagle-web, `bctl web start`) — which also runs from the directory —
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

# Every process on the machine. An answer without this very process is a query that failed (WMI refused, timed out
# or stopped part-way), not a machine with nothing running: read as an empty list it meant "no window is open", and the
# install replaced the app under the user. Asked again a few times, then an error: "could not look" never installs.
function Get-AllProcesses {
    $why = $null
    foreach ($delay in 0, 500, 1000, 2000) {
        if ($delay) { Start-Sleep -Milliseconds $delay }
        $err = $null
        $all = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue -ErrorVariable err)
        if (@($all | Where-Object { [int]$_.ProcessId -eq $PID })) { return $all }
        $why = if ($err) { "$($err[0])" } else { "the answer ($($all.Count) processes) did not include this one" }
    }
    throw "Could not list the running processes, so what runs from the install is unknown: $why"
}

# Every process running from $AppDir, except this script and the processes that started it (their command
# lines may well name the directory).
#
# A parent is only a number, and Windows gives the number of a process that has ended to a new one. Some ancestor has
# always ended (the one that started wininit or explorer, at the latest), so the window itself can carry its number:
# taken for an ancestor it was left out, and the install replaced the app under it. A process younger than its child
# did not start it.
function Get-ProcessesUnderDir([string]$AppDir) {
    $all = @(Get-AllProcesses)
    $byId = @{}
    foreach ($p in $all) { $byId[[int]$p.ProcessId] = $p }
    $mine = @{}
    $id = $PID
    $child = $null
    while ($id -and $byId.ContainsKey($id) -and -not $mine.ContainsKey($id)) {
        $p = $byId[$id]
        if ($child -and $child.CreationDate -and $p.CreationDate -and $p.CreationDate -gt $child.CreationDate) { break }
        $mine[$id] = $true
        $child = $p
        $id = [int]$p.ParentProcessId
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

# The install's session daemons that run from its server images (ServerImage.cs): on Windows the window starts the
# daemon from a copy of its part of the install, so the install directory is never held by it and can be swapped
# while it runs. Those daemons are not under $AppDir; each image names its install in .image-source.
function Get-ImageDaemons([string]$AppDir) {
    $want = [IO.Path]::GetFullPath($AppDir).TrimEnd('\')
    @(Get-AllProcesses | Where-Object { Test-ImageDaemonOf $_ $want })
}

# True when $Process is a session daemon running from a server image of $AppDir.
function Test-ImageDaemonOf($Process, [string]$AppDir) {
    if ((Get-AppDirRole $Process) -ne 'daemon') { return $false }
    $m = [regex]::Match("$($Process.CommandLine) $($Process.ExecutablePath)", '(?i)([A-Za-z]:\\[^"<>|]*?)\\BeagleTerm\.SessionServer\.(dll|exe)')
    if (-not $m.Success) { return $false }
    $marker = Join-Path $m.Groups[1].Value '.image-source'
    if (-not (Test-Path -LiteralPath $marker)) { return $false }
    $source = (Get-Content -LiteralPath $marker -Raw -ErrorAction SilentlyContinue)
    $source -and [string]::Equals($source.Trim().TrimEnd('\'), $AppDir.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)
}

# Every session daemon of the install: under $AppDir (an older build started there) or from one of its images.
function Get-AppDaemons([string]$AppDir) {
    $under = @(Get-ProcessesUnderDir $AppDir | Where-Object { (Get-AppDirRole $_) -eq 'daemon' })
    $ids = @($under | ForEach-Object { [int]$_.ProcessId })
    @($under) + @(Get-ImageDaemons $AppDir | Where-Object { $ids -notcontains [int]$_.ProcessId })
}

# Runs the session server of the build in $Dir with $Arguments: its own program when the .NET runtime ships beside it
# (this machine may have no dotnet), through dotnet for a build from before that.
function Invoke-DirServer([string]$Dir, [string[]]$Arguments) {
    $exe = Join-Path $Dir 'BeagleTerm.SessionServer.exe'
    if ((Test-Path -LiteralPath (Join-Path $Dir 'coreclr.dll')) -and (Test-Path -LiteralPath $exe)) { & $exe @Arguments 2>&1 }
    else { & dotnet (Join-Path $Dir 'BeagleTerm.SessionServer.dll') @Arguments 2>&1 }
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

# The named event a web host stops on (WebHostExitEvent in src/BeagleTerm/App/RemoteAccess, and bctl's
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

# How a stopped web host comes back. NEVER started by the install itself: it used to be, right after the swap and
# before the window was relaunched, through Win32_Process.Create — which over ssh put it in session 0 with the
# installer's elevated token, where it started the local daemon itself; the window, relaunched into the user's session,
# could neither use that daemon nor replace it. Now each host is recorded as the arguments for `BeagleTerm.exe --serve`
# (the hidden launcher a log-in entry uses), and started in the user's desktop session, not elevated, only once the
# window's own daemon is up: by push-windows-apply.ps1 through an Interactive-logon scheduled task when it relaunched
# the window, otherwise by the window itself when it next starts (WebHostRestart, which reads the same record).

# The record the window reads (WebHostRestart.InstallRecordName in src/BeagleTerm/App/RemoteAccess): change both.
function Get-WebRestartRecordPath([string]$AppDir) { Join-Path $AppDir 'web-restart.json' }

# The first token of a command line (quoted or not) and the rest, verbatim.
function Split-CommandLineHead([string]$CommandLine) {
    $s = $CommandLine.TrimStart()
    if ($s.StartsWith('"')) {
        $end = $s.IndexOf('"', 1)
        if ($end -lt 0) { return @($s.Substring(1), '') }
        return @($s.Substring(1, $end - 1), $s.Substring($end + 1).TrimStart())
    }
    $parts = $s -split '\s+', 2
    $rest = if ($parts.Count -gt 1) { $parts[1] } else { '' }
    @($parts[0], $rest)
}

# The `BeagleTerm.exe` arguments that start the same web host hidden: `--serve` and the host's own arguments.
#   BeagleTerm.exe --serve <args>        -> unchanged (it is the launcher already)
#   beagle-web.exe <args>                -> --serve <args>
#   dotnet [exec] ...\beagle-web.dll <args> -> --serve <args>
# Null for anything else.
function ConvertTo-WebServeArguments([string]$CommandLine) {
    if (-not $CommandLine) { return $null }
    $head, $rest = Split-CommandLineHead $CommandLine
    $name = ($head -split '[\\/]')[-1] # both separators: the same answer wherever the script is read
    if ($name -ieq 'BeagleTerm.exe' -or $name -ieq 'BeagleTerm') {
        if ($rest -match '(^|\s)--serve(\s|$)') { return $rest.Trim() }
        return $null
    }
    if ($name -ieq 'beagle-web.exe' -or $name -ieq 'beagle-web') { return ('--serve ' + $rest).Trim() }
    if ($name -ieq 'dotnet.exe' -or $name -ieq 'dotnet') {
        $s = $rest
        while ($s) {
            $tok, $s = Split-CommandLineHead $s
            if ($tok -imatch 'beagle-web\.dll$') { return ('--serve ' + $s).Trim() }
        }
    }
    $null
}

function Read-WebRestartRecord([string]$Path) {
    if (-not $Path -or -not (Test-Path -LiteralPath $Path)) { return @() }
    try {
        $json = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
        @($json.launches | Where-Object { $_.arguments } | ForEach-Object { [string]$_.arguments })
    } catch {
        @()
    }
}

# Writes the record (a set: an argument string recorded twice is one host), or removes it when there is nothing in it.
function Write-WebRestartRecord([string]$Path, [string[]]$Arguments) {
    $unique = @($Arguments | Where-Object { $_ } | Select-Object -Unique)
    if (-not $unique) { Remove-Item -LiteralPath $Path -ErrorAction SilentlyContinue; return }
    $body = @{ launches = @($unique | ForEach-Object { @{ arguments = $_ } }) } | ConvertTo-Json -Depth 4
    Set-Content -LiteralPath $Path -Value $body -Encoding UTF8
}

# Runs $Execute once in the logged-on user's own desktop session, with the user's own (filtered, NOT elevated) token,
# through a one-shot Interactive-logon scheduled task: the one way from session 0 (an ssh login, WSL interop) to put a
# process on the user's desktop. Start-Process and Win32_Process.Create both start it in session 0 instead, and with
# whatever token this script has — elevated, over an administrator's ssh login. RunLevel is Limited on purpose: never
# Highest, whatever runs this. Waits up to $WaitSec for $Started to return something (the process it launched) and
# returns that, or $null; the task definition is removed either way (that does not stop what it started).
function Start-InteractiveTask {
    param(
        [Parameter(Mandatory)][string]$TaskName,
        [Parameter(Mandatory)][string]$Execute,
        [string]$Argument,
        [Parameter(Mandatory)][string]$WorkingDirectory,
        [Parameter(Mandatory)][scriptblock]$Started,
        [int]$WaitSec = 10
    )
    $action = if ($Argument) {
        New-ScheduledTaskAction -Execute $Execute -Argument $Argument -WorkingDirectory $WorkingDirectory
    } else {
        New-ScheduledTaskAction -Execute $Execute -WorkingDirectory $WorkingDirectory
    }
    $principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited
    # The defaults would refuse to start on battery (a tablet), stop the process if the charger is pulled, and end it
    # after 72 hours: none of that is wanted for an app the task only launches.
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero)
    Register-ScheduledTask -TaskName $TaskName -Action $action -Principal $principal -Settings $settings -Force | Out-Null
    try {
        Start-ScheduledTask -TaskName $TaskName
        $deadline = (Get-Date).AddSeconds($WaitSec)
        while ((Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 500
            $found = & $Started
            if ($found) { return $found }
        }
        return $null
    }
    finally {
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
    }
}
