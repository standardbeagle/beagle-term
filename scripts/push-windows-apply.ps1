# The Windows half of scripts/push-windows.sh: close the running GUI, install -Source with the repo's
# install-windows.ps1, and start the new GUI on the user's desktop. Runs under Windows PowerShell
# (what WSL interop reaches by absolute path); the install itself runs under pwsh, as it expects.
param(
    [Parameter(Mandatory)][string]$Source,
    # For tests of the close/retry sequence: the install script to run (default: install-windows.ps1
    # beside this one, resolved below: Windows PowerShell leaves $PSScriptRoot empty in a param
    # default), and no relaunch at the end.
    [string]$InstallScript,
    [switch]$NoRelaunch,
    # How many times an install is run in all when it refuses because a GUI is running (exit 3).
    [int]$InstallAttempts = 3,
    # The GUI's instance (BEAGLETERM_INSTANCE), which names the exit event a polite close sets.
    [string]$Instance = 'default',
    # How long the relaunched window is given to bring its local session server up before the web host add-on the
    # install stopped is left for the window to start itself (it does, once its daemon is up).
    [int]$DaemonWaitSec = 90,
    # What the push saw installed (install-windows.ps1 -ExpectInstalled).
    [string]$ExpectInstalled,
    # The mark this push wrote into -Source (install-windows.ps1 -ExpectSource).
    [string]$ExpectSource,
    # How a running window is warned first (Wait-UpdateAnswer): how long it has to say that it shows the warning, when the
    # update goes ahead without an answer, how long one delay is, and how long the user can hold it in all. The push has
    # the machine's lock meanwhile, hence the limit; the push-win alias in .tman.kdl allows for it.
    [double]$NoticeSeenSec = 10,
    [double]$NoticeAnswerSec = 60,
    [double]$NoticeDelaySec = 900,
    [double]$NoticeLimitSec = 3600
)
$ErrorActionPreference = 'Stop'
foreach ($c in $ExpectInstalled, $ExpectSource) { if ($c -and $c -cnotmatch '^[0-9a-z]+$') { throw "not a commit or a push mark: $c" } }
if (-not $InstallScript) { $InstallScript = Join-Path $PSScriptRoot 'install-windows.ps1' }

$appDir = Join-Path $env:USERPROFILE '.local\opt\beagle-term'
$exe = Join-Path $appDir 'BeagleTerm.exe'
# The working directory the window and the web host are started in: never the install directory. Every child they
# start (the daemon, shells, tman, ssh, the WebView) inherits it, and a working directory inside the install pins the
# directory against the next install's swap.
$launchDir = $env:USERPROFILE

# Close-BeagleTermGui: the GUI's own exit request first (a clean exit flushes the layout), WM_CLOSE
# where a window is reachable, a kill last, and it says which one ended each process. This script runs
# in session 0 (WSL interop from an ssh login) and the GUI in the user's session, which is why the
# Process.CloseMainWindow() used here before never closed anything: see windows-gui-close.ps1.
. (Join-Path $PSScriptRoot 'windows-gui-close.ps1')
. (Join-Path $PSScriptRoot 'windows-appdir-processes.ps1')
function Get-Gui { Get-BeagleTermGui $appDir }

# The web hosts the install stops are recorded here (install-windows.ps1 -WebLaunchesFile), and started below — in the
# user's desktop session, not elevated, after the relaunched window's daemon is up. Never by the install: it runs in
# this session (0, over ssh) with this token (elevated, for an administrator), and a web host started there started
# its own daemon there, which the window could then neither use nor replace.
#
# Every file and task shared with the install is named for this run: an install can outlive its push, and the next
# push must neither read that one's exit code as its own nor remove its record.
$run = [guid]::NewGuid().ToString('N')
$webLaunchesFile = Join-Path $env:TEMP "beagle-push-web-launches-$run.json"

# The warning a running window shows before it is closed. The window's half is src/BeagleTerm/App/Updates/UpdateNotice.cs;
# tests/Statewalk/models/deploy-update-notice.kdl holds the two to each other, and runs Start-, Step- and
# Stop-UpdateNotice as they stand here on a clock of its own. Through files in the instance's config folder
# (BeagleTermPaths.UpdateNoticeDirectory): this script runs in another Windows session than the window. Both sides write
# in place, so half a file may be read: it does not parse, and the next look reads it again.
function Write-UpdateNotice($Notice, [DateTime]$Now) {
    $json = @{
        id = $Notice.Id; choice = $Notice.Choice; goesAt = $Notice.GoesAt.ToString('o')
        limitAt = $Notice.LimitAt.ToString('o'); writtenAt = $Now.ToString('o')
    } | ConvertTo-Json -Compress
    [IO.File]::WriteAllText($Notice.File, $json)
    $Notice.Written = $Now
}

function Start-UpdateNotice([string]$Dir, [DateTime]$Now, [double]$SeenSec, [double]$AnswerSec, [double]$DelaySec, [double]$LimitSec) {
    $notice = @{
        Id = [guid]::NewGuid().ToString('N'); File = Join-Path $Dir 'update-notice.json'; AnswerFile = Join-Path $Dir 'update-answer.json'
        SeenBy = $Now.AddSeconds($SeenSec); GoesAt = $Now.AddSeconds([Math]::Min($AnswerSec, $LimitSec)); LimitAt = $Now.AddSeconds($LimitSec)
        DelaySec = $DelaySec; Seen = $false; Choice = $null; Press = $null; Written = $Now
    }
    [void](New-Item -ItemType Directory -Path $Dir -Force)
    Remove-Item -LiteralPath $notice.AnswerFile -Force -ErrorAction SilentlyContinue
    Write-UpdateNotice $notice $Now
    $notice
}

# One look. Nothing: go on waiting. Else why the update goes ahead: told, unanswered, delay-over, limit, closed (by its
# user), or not-shown: a window from before this never says that it saw the notice, and is closed as it always was.
function Step-UpdateNotice($Notice, [DateTime]$Now, [scriptblock]$WindowIsOpen) {
    $answer = $null
    try {
        $stream = [IO.File]::Open($Notice.AnswerFile, 'Open', 'Read', 'ReadWrite, Delete')
        try { $answer = (New-Object IO.StreamReader $stream).ReadToEnd() | ConvertFrom-Json } finally { $stream.Dispose() }
    } catch { }   # not there yet, or half written
    $changed = $false
    if ($answer -and $answer.id -ceq $Notice.Id) {
        $Notice.Seen = $true
        if ($answer.press -and $answer.press -cne $Notice.Press) {
            $Notice.Press = $answer.press
            $Notice.Choice = $answer.choice
            if ($Notice.Choice -eq 'now') { return 'told' }
            $Notice.GoesAt = if ($Notice.Choice -eq 'delay') { $Now.AddSeconds($Notice.DelaySec) } else { $Notice.LimitAt }
            if ($Notice.GoesAt -gt $Notice.LimitAt) { $Notice.GoesAt = $Notice.LimitAt }
            $changed = $true
            Write-Host "The user chose '$($Notice.Choice)'; the update goes ahead in $([Math]::Ceiling(($Notice.GoesAt - $Now).TotalSeconds))s at the latest"
        }
    }
    if (-not $Notice.Seen -and $Now -ge $Notice.SeenBy) { return 'not-shown' }
    if ($Now -ge $Notice.GoesAt) {
        if (-not $Notice.Choice) { return 'unanswered' }
        if ($Notice.GoesAt -ge $Notice.LimitAt) { return 'limit' }
        return 'delay-over'
    }
    if ($changed -or ($Now - $Notice.Written).TotalSeconds -ge 5) {
        if (-not (& $WindowIsOpen)) { return 'closed' }
        try { Write-UpdateNotice $Notice $Now } catch { Write-Warning "The update notice could not be written: $($_.Exception.Message)" }
    }
}

function Stop-UpdateNotice($Notice) {
    Remove-Item -LiteralPath $Notice.File, $Notice.AnswerFile -Force -ErrorAction SilentlyContinue
}

# Returns when the running window may be closed. Never throws: a window that cannot be warned is closed as before.
function Wait-UpdateAnswer {
    $dir = Join-Path $env:USERPROFILE '.config\beagleterm'
    if ($Instance -ne 'default') { $dir = Join-Path $dir "instances\$Instance" }
    $notice = $null
    try {
        $notice = Start-UpdateNotice $dir ([DateTime]::UtcNow) $NoticeSeenSec $NoticeAnswerSec $NoticeDelaySec $NoticeLimitSec
        Write-Host 'Warning the user of BeagleTerm that an update is about to close it'
        $told = [DateTime]::UtcNow
        while ($true) {
            $now = [DateTime]::UtcNow
            $why = Step-UpdateNotice $notice $now { [bool](Get-Gui) }
            if ($why) { Write-Host "The update goes ahead ($why)"; return }
            # A push without a word for 10 minutes is taken for stuck (.tman.kdl).
            if (($now - $told).TotalSeconds -ge 60) {
                $told = $now
                Write-Host "Waiting for the user of BeagleTerm, $([Math]::Ceiling(($notice.GoesAt - $now).TotalMinutes)) min at the latest"
            }
            Start-Sleep -Milliseconds 500
        }
    }
    catch { Write-Warning "The user could not be warned: $($_.Exception.Message)" }
    finally { if ($notice) { Stop-UpdateNotice $notice } }
}

# Closed here, at the start, so the window goes when the deploy begins rather than part-way; the
# install closes it AGAIN right before it swaps files (-CloseGui), because one can be relaunched while
# the package stages — twice on the tablet, 4-17s after the close, by the shell (parent explorer.exe,
# the shortcut's command line): someone reopening a window that had just vanished.
if (Get-Gui) {
    Wait-UpdateAnswer
    # The wait can be long, and the push that holds the lock can have ended in it. When another one has the folder by now,
    # the install would refuse: say so while the window is still open.
    $mark = Join-Path $Source 'push-mark'
    if ($ExpectSource -and (-not (Test-Path -LiteralPath $mark) -or (Get-Content -LiteralPath $mark -Raw).Trim() -cne $ExpectSource)) {
        throw 'Another push replaced the package while this one waited; BeagleTerm was left open and nothing was installed.'
    }
}
if (Get-Gui) {
    Write-Host "Closing BeagleTerm (pid $((Get-Gui).Id -join ', '))"
    [void](Close-BeagleTermGui -AppDir $appDir -Instance $Instance)
}

# Runs install-windows.ps1 under pwsh and returns its exit code. The Microsoft Store PowerShell is
# only an app execution alias (WindowsApps\pwsh.exe), and from a WSL interop session both the alias
# and the package's own pwsh.exe fail with "Access is denied" — so when pwsh cannot start here, the
# install runs in the user's desktop session through a one-shot scheduled task, where it can, and its
# output and exit code come back through files.
function Invoke-Install {
    $pwsh = (Get-Command pwsh -ErrorAction SilentlyContinue).Source
    # The Store alias is not on an ssh or interop session's PATH. Name it anyway: running it here
    # fails as described above, which is what sends the install to the desktop session.
    if (-not $pwsh) {
        $alias = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\pwsh.exe'
        if (Test-Path -LiteralPath $alias) { $pwsh = $alias }
    }
    if (-not $pwsh) { throw 'pwsh is not installed; install-windows.ps1 needs PowerShell 7.' }
    $install = $InstallScript
    # Named only when given: an install script from before them (-InstallScript) does not know the parameters.
    $expect = @(
        if ($ExpectInstalled) { '-ExpectInstalled', $ExpectInstalled }
        if ($ExpectSource) { '-ExpectSource', $ExpectSource }
    )
    try {
        & $pwsh -NoProfile -ExecutionPolicy Bypass -File $install -Source $Source -LinkSource -CloseGui -Instance $Instance -WebLaunchesFile $webLaunchesFile @expect | Out-Host
        return $LASTEXITCODE
    } catch [System.Management.Automation.ApplicationFailedException] {
        Write-Host "pwsh cannot start from this session ($(($_.Exception.Message -split "`n")[0].Trim())); installing from the desktop session"
    }

    $log = Join-Path $env:TEMP "beagle-push-install-$run.log"
    $done = "$log.exit"
    Remove-Item -LiteralPath $log, $done -ErrorAction SilentlyContinue
    $q = { param($s) "'" + ($s -replace "'", "''") + "'" }
    $body = "`$code = 1; try { & $(& $q $install) -Source $(& $q $Source) -LinkSource -CloseGui -Instance $(& $q $Instance) -WebLaunchesFile $(& $q $webLaunchesFile) $($expect -join ' ') *> $(& $q $log); `$code = `$LASTEXITCODE } " +
        "catch { `$_ | Out-File -Append -LiteralPath $(& $q $log) } finally { Set-Content -LiteralPath $(& $q $done) -Value `$code }"
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($body))
    $task = "BeagleTermInstall-$run"
    # This runs on the user's desktop, so pwsh gets no window: a console program started by a task opens a
    # terminal there for the whole install. conhost's headless console has none (-WindowStyle Hidden still
    # flashes one), and everything the install starts from it inherits that console.
    $conhost = Join-Path $env:SystemRoot 'System32\conhost.exe'
    $action = New-ScheduledTaskAction -Execute $conhost -Argument "--headless `"$pwsh`" -NoProfile -ExecutionPolicy Bypass -EncodedCommand $encoded"
    $principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    Register-ScheduledTask -TaskName $task -Action $action -Principal $principal -Settings $settings -Force | Out-Null
    try {
        Start-ScheduledTask -TaskName $task
        $deadline = (Get-Date).AddMinutes(10)
        while (-not (Test-Path -LiteralPath $done) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 1 }
    } finally {
        Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log | Write-Host }
    if (-not (Test-Path -LiteralPath $done)) { Write-Warning 'The install did not finish within 10 minutes.'; return 1 }
    $code = 1
    [void][int]::TryParse((Get-Content -LiteralPath $done -Raw).Trim(), [ref]$code)
    Remove-Item -LiteralPath $log, $done -ErrorAction SilentlyContinue
    return $code
}

# Whatever happens to the install, the relaunch below must still run: the GUI is already closed.
# Exit 3 is install-windows.ps1's "a GUI is running" — the one refusal that closing it again fixes.
# With -CloseGui the install already closes and re-closes it itself, so this is the outer bound for a
# GUI that keeps coming back; it is also what makes an older install script (no -CloseGui) recover.
$installExit = 1
foreach ($attempt in 1..$InstallAttempts) {
    $installExit = try { Invoke-Install } catch { Write-Warning "Install failed: $($_.Exception.Message)"; 1 }
    if ($installExit -ne 3) { break }
    if ($attempt -lt $InstallAttempts) {
        Write-Host "The install was refused because BeagleTerm is running; closing it and retrying (attempt $($attempt + 1) of $InstallAttempts)"
        [void](Close-BeagleTermGui -AppDir $appDir -Instance $Instance)
    }
}

# Relaunch even when the install failed: it rolls back to the previous version, and the user is
# better served by the old app than by no app. Through a one-shot interactive scheduled task
# (Start-InteractiveTask): over an ssh login, WSL interop runs in session 0, where `explorer.exe <exe>`
# silently starts nothing and Start-Process / Win32_Process.Create put the GUI on a desktop nobody can
# see. An Interactive-logon task runs in the logged-on user's own desktop session (measured: task ->
# session 1, WMI -> session 0, explorer -> no process), parented to the task scheduler rather than this
# interop session, and with the user's own non-elevated token.
$gui = $null
$running = Get-Gui
if ($NoRelaunch) { }
elseif ($running) {
    Write-Host "BeagleTerm is already running (pid $($running.Id -join ', ')); not starting another"
    $gui = $running | Select-Object -First 1
}
elseif (Test-Path $exe) {
    $before = @(Get-Process BeagleTerm -ErrorAction SilentlyContinue | ForEach-Object Id)
    $gui = Start-InteractiveTask -TaskName 'BeagleTermRelaunch' -Execute $exe -WorkingDirectory $launchDir -WaitSec 10 -Started {
        Get-Process BeagleTerm -ErrorAction SilentlyContinue |
            Where-Object { $before -notcontains $_.Id -and $_.SessionId -ne 0 } | Select-Object -First 1
    }
    if ($gui) { Write-Host "Started $exe (pid $($gui.Id), session $($gui.SessionId))" }
    else { Write-Warning "BeagleTerm did not start within 10s; launch it from the Start Menu." }
}

# The web host add-on the install stopped starts again only now: after the window is up in the user's session AND its
# local session server is (the add-on attaches to that one instead of starting its own), through the same kind of
# Interactive-logon task, never elevated. Without a window to wait for — no one logged on, -NoRelaunch, a window that
# never brought its daemon up — the record goes into the install directory, and the window starts the add-on itself
# the next time it starts (WebHostRestart), never here in session 0.
# A record that an earlier install left after its push was gone is taken along: nobody else reads it.
$records = @(Get-ChildItem -LiteralPath $env:TEMP -Filter 'beagle-push-web-launches-*.json' -File | ForEach-Object FullName)
$webLaunches = @($records | ForEach-Object { Read-WebRestartRecord $_ } | Select-Object -Unique)
if ($records) { Remove-Item -LiteralPath $records -ErrorAction SilentlyContinue }
if ($webLaunches) {
    $daemon = $null
    if ($gui -and -not $NoRelaunch) {
        Write-Host "Waiting up to ${DaemonWaitSec}s for BeagleTerm's session server before starting the web host add-on"
        $deadline = (Get-Date).AddSeconds($DaemonWaitSec)
        while (-not $daemon -and (Get-Date) -lt $deadline) {
            $daemon = Get-AppDaemons $appDir |
                Where-Object { [int]$_.SessionId -eq [int]$gui.SessionId } |
                Select-Object -First 1
            if (-not $daemon) { Start-Sleep -Seconds 1 }
        }
    }
    $left = @()
    if ($daemon) {
        Write-Host "BeagleTerm's session server is up (pid $($daemon.ProcessId), session $($daemon.SessionId))"
        foreach ($a in $webLaunches) {
            $before = @(Get-ProcessesUnderDir $appDir | Where-Object { (Get-AppDirRole $_) -in 'web', 'web-launcher' } | ForEach-Object { [int]$_.ProcessId })
            $web = Start-InteractiveTask -TaskName 'BeagleTermWebRestart' -Execute $exe -Argument $a -WorkingDirectory $launchDir -WaitSec 15 -Started {
                Get-ProcessesUnderDir $appDir |
                    Where-Object { (Get-AppDirRole $_) -in 'web', 'web-launcher' -and $before -notcontains [int]$_.ProcessId -and [int]$_.SessionId -eq [int]$gui.SessionId } |
                    Select-Object -First 1
            }
            if ($web) { Write-Host "Started the web host add-on (pid $($web.ProcessId), session $($web.SessionId)): BeagleTerm.exe $a" }
            else { Write-Warning "The web host add-on did not start within 15s: BeagleTerm.exe $a. Start it with 'bctl web start'."; $left += $a }
        }
    }
    else {
        $left = $webLaunches
    }
    if ($left) {
        $record = Get-WebRestartRecordPath $appDir
        if (Test-Path -LiteralPath $appDir) {
            Write-WebRestartRecord $record (@(Read-WebRestartRecord $record) + $left)
            Write-Host "The web host add-on starts when BeagleTerm next starts (recorded in $record)"
        }
        else { Write-Warning "The web host add-on was not started: there is no install at $appDir." }
    }
}
if ($installExit -ne 0) { Write-Error "install-windows.ps1 failed (exit $installExit); the previous version was restarted." }
