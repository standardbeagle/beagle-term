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
    [string]$Instance = 'default'
)
$ErrorActionPreference = 'Stop'
if (-not $InstallScript) { $InstallScript = Join-Path $PSScriptRoot 'install-windows.ps1' }

$appDir = Join-Path $env:USERPROFILE '.local\opt\beagle-term'
$exe = Join-Path $appDir 'BeagleTerm.exe'

# Close-BeagleTermGui: the GUI's own exit request first (a clean exit flushes the layout), WM_CLOSE
# where a window is reachable, a kill last, and it says which one ended each process. This script runs
# in session 0 (WSL interop from an ssh login) and the GUI in the user's session, which is why the
# Process.CloseMainWindow() used here before never closed anything: see windows-gui-close.ps1.
. (Join-Path $PSScriptRoot 'windows-gui-close.ps1')
function Get-Gui { Get-BeagleTermGui $appDir }

# Closed here, at the start, so the window goes when the deploy begins rather than part-way; the
# install closes it AGAIN right before it swaps files (-CloseGui), because one can be relaunched while
# the package stages — twice on the tablet, 4-17s after the close, by the shell (parent explorer.exe,
# the shortcut's command line): someone reopening a window that had just vanished.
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
    try {
        & $pwsh -NoProfile -ExecutionPolicy Bypass -File $install -Source $Source -CloseGui -Instance $Instance | Out-Host
        return $LASTEXITCODE
    } catch [System.Management.Automation.ApplicationFailedException] {
        Write-Host "pwsh cannot start from this session ($(($_.Exception.Message -split "`n")[0].Trim())); installing from the desktop session"
    }

    $log = Join-Path $env:TEMP 'beagle-push-install.log'
    $done = "$log.exit"
    Remove-Item -LiteralPath $log, $done -ErrorAction SilentlyContinue
    $q = { param($s) "'" + ($s -replace "'", "''") + "'" }
    $body = "`$code = 1; try { & $(& $q $install) -Source $(& $q $Source) -CloseGui -Instance $(& $q $Instance) *> $(& $q $log); `$code = `$LASTEXITCODE } " +
        "catch { `$_ | Out-File -Append -LiteralPath $(& $q $log) } finally { Set-Content -LiteralPath $(& $q $done) -Value `$code }"
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($body))
    $task = 'BeagleTermInstall'
    $action = New-ScheduledTaskAction -Execute $pwsh -Argument "-NoProfile -ExecutionPolicy Bypass -EncodedCommand $encoded"
    $principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive
    Register-ScheduledTask -TaskName $task -Action $action -Principal $principal -Force | Out-Null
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
# better served by the old app than by no app. Through a one-shot interactive scheduled task: over
# an ssh login, WSL interop runs in session 0, where `explorer.exe <exe>` silently starts nothing and
# Start-Process / Win32_Process.Create put the GUI on a desktop nobody can see. `/IT` runs the task in
# the logged-on user's own desktop session (measured: task -> session 1, WMI -> session 0, explorer
# -> no process), parented to the task scheduler rather than this interop session.
$running = Get-Gui
if ($NoRelaunch) { }
elseif ($running) { Write-Host "BeagleTerm is already running (pid $($running.Id -join ', ')); not starting another" }
elseif (Test-Path $exe) {
    $task = 'BeagleTermRelaunch'
    $before = @(Get-Process BeagleTerm -ErrorAction SilentlyContinue | ForEach-Object Id)
    # The cmdlets, not schtasks.exe: Windows PowerShell mangles a quoted /TR argument (the path
    # arrived as `...BeagleTerm.exe\'`), and an Interactive principal is what `/IT` meant.
    $action = New-ScheduledTaskAction -Execute $exe -WorkingDirectory (Split-Path $exe)
    $principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive
    Register-ScheduledTask -TaskName $task -Action $action -Principal $principal -Force | Out-Null
    Start-ScheduledTask -TaskName $task
    $started = $null
    foreach ($i in 1..20) {
        Start-Sleep -Milliseconds 500
        $started = Get-Process BeagleTerm -ErrorAction SilentlyContinue |
            Where-Object { $before -notcontains $_.Id -and $_.SessionId -ne 0 } | Select-Object -First 1
        if ($started) { break }
    }
    Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction SilentlyContinue
    if ($started) { Write-Host "Started $exe (pid $($started.Id), session $($started.SessionId))" }
    else { Write-Warning "BeagleTerm did not start within 10s; launch it from the Start Menu." }
}
if ($installExit -ne 0) { Write-Error "install-windows.ps1 failed (exit $installExit); the previous version was restarted." }
