# Install the published Windows app.
#
#   tman publish-win      # produces publish/win-x64
#   tman install-win      # this script
#
# Layout matches scripts/deploy.sh (the WSL-side installer) so both paths land in the
# same place:
#   %USERPROFILE%\.local\opt\beagle-term\   application directory
#   %USERPROFILE%\.local\bin\beagle-term.cmd  launcher on PATH
# plus a Start Menu shortcut, which the shell installer cannot create from WSL.
#
# The app is NOT single-file on purpose: the PowerShell SDK's PSSnapInReader needs
# Assembly.Location, which a bundled app does not provide (AGENTS.md § PowerShell).

param(
    [string]$Source,
    [switch]$NoShortcut,
    # Skip scripts/verify-package.ps1 on the staged copy. For installer tests that use stand-in
    # packages; a real install should always verify.
    [switch]$SkipVerify,
    # Close a running GUI instead of refusing (push-windows-apply.ps1). It is closed AFTER staging,
    # right before the swap, and again if one has been started by the time the swap runs: staging
    # and verification take ~15s, and a GUI relaunched in that window (twice on the tablet, 4-17s
    # after the close) used to make this script refuse and the deploy roll back.
    [switch]$CloseGui,
    # How many times a GUI that keeps reappearing is closed before giving up (exit 3).
    [int]$GuiCloseAttempts = 5,
    # The GUI's instance (BEAGLETERM_INSTANCE), which names the exit event a polite close sets.
    [string]$Instance = 'default',
    # Installer tests only: a script run immediately before each attempt to retire the current
    # install, so a test can start a GUI exactly where a relaunch would land (a relaunch timed by the
    # test itself raced the swap and lost on a fast box).
    [string]$BeforeSwapHook,
    # How long a web host add-on is given to stop after its exit event before it is killed.
    [int]$WebStopTimeoutSec = 10,
    # Where the web hosts this install stopped are recorded (the `BeagleTerm.exe --serve` arguments that start each
    # again). The install never starts one itself. Default: web-restart.json in the install directory, which the window
    # reads once its local session server is up (WebHostRestart). push-windows-apply.ps1 names its own file and starts
    # them itself, in the user's session, after the window it relaunched has its daemon.
    [string]$WebLaunchesFile
)

$ErrorActionPreference = 'Stop'

# Exit code for "refused because the GUI is running": the one failure a caller can fix by closing it
# and running this again, so it is told apart from every other failure (exit 1).
$ExitGuiRunning = 3

. (Join-Path $PSScriptRoot 'windows-gui-close.ps1')
. (Join-Path $PSScriptRoot 'windows-appdir-processes.ps1')

$repo = Split-Path $PSScriptRoot -Parent
if (-not $Source) { $Source = Join-Path $repo 'publish\win-x64' }

$exe = Join-Path $Source 'BeagleTerm.exe'
if (-not (Test-Path $exe)) {
    Write-Error "No published app at $Source (missing BeagleTerm.exe). Run 'tman publish-win' first."
}

# wwwroot is the frontend; without it the window opens to nothing. A publish done with
# -p:SkipFrontend=true produces exactly that, so fail loudly rather than install a shell.
$wwwroot = Join-Path $Source 'wwwroot'
if (-not (Test-Path (Join-Path $wwwroot 'index.html'))) {
    Write-Error "$Source has no wwwroot/index.html — the frontend was not built. Re-publish without -p:SkipFrontend=true."
}

$appDir = Join-Path $env:USERPROFILE '.local\opt\beagle-term'
$binDir = Join-Path $env:USERPROFILE '.local\bin'

# Anything still running out of the install directory holds its DLLs open, and Windows
# fails the copy partway through — leaving a half-written app dir.
#
# EVERY process running from it counts (windows-appdir-processes.ps1), and they need different treatment:
#
#   the GUI      — the user's call to close; refuse and say so (exit 3). A deploy that has
#                  already closed it passes -CloseGui, and it is closed again before the swap.
#   the web host — the optional add-on (beagle-web, `beaglectl web start`) runs from here too and
#                  outlives every window. Its command line is recorded, it is asked to stop through
#                  its exit event, and it is NOT started again here: it is recorded for whoever starts
#                  it in the user's desktop session once the window's daemon is up (see -WebLaunchesFile).
#                  Started here it ran in this script's session and with its token — session 0 and
#                  elevated over ssh — and started a daemon there that locked the window out.
#   the daemon   — the local SessionServer deliberately outlives the GUI (tmux model), so
#                  it is still holding the directory long after the window is gone. Reaping
#                  it is the installer's job, not the user's. It also runs as `dotnet exec
#                  <dll>`, so its process NAME and PATH are dotnet.exe — matched on the command line.
#   anything else under the directory — killed: the next add-on must not be able to block an install.
function Get-AppDirProcesses { Get-ProcessesUnderDir $appDir }

function Get-AppDirGui { @(Get-AppDirProcesses | Where-Object { (Get-AppDirRole $_) -eq 'gui' }) }

# The web hosts this install stopped, as `BeagleTerm.exe --serve` arguments (windows-appdir-processes.ps1). A record
# left by an earlier run that was refused or failed is carried over: it lives in the directory this run replaces.
$installRecord = Get-WebRestartRecordPath $appDir
$webRecord = if ($WebLaunchesFile) { $WebLaunchesFile } else { $installRecord }
$script:webLaunches = @(@(Read-WebRestartRecord $installRecord) + @(Read-WebRestartRecord $WebLaunchesFile) | Select-Object -Unique)
$script:webRecorded = $false

function Save-WebAddonLaunches($Processes) {
    foreach ($l in Get-WebAddonLaunches $Processes) {
        $serve = ConvertTo-WebServeArguments $l.CommandLine
        if (-not $serve) {
            Write-Warning "Web host add-on running as something this install cannot start again: $($l.CommandLine)"
            continue
        }
        if ($script:webLaunches -notcontains $serve) { $script:webLaunches += $serve }
        Write-Host "Web host add-on running: $($l.Name) (pid $($l.ProcessId)): $($l.CommandLine)" -ForegroundColor Gray
    }
}

# Records every web host this install stopped, once, whatever path the install leaves by (done, rolled back, refused
# for a GUI) — for the version now in the install directory. Starting them is NOT this script's job (see above).
function Save-WebRestartRecord {
    if ($script:webRecorded) { return }
    $script:webRecorded = $true
    if (-not $script:webLaunches) {
        if (-not $WebLaunchesFile) { Remove-Item -LiteralPath $installRecord -ErrorAction SilentlyContinue }
        return
    }
    if (-not (Test-Path -LiteralPath (Join-Path $appDir 'BeagleTerm.exe'))) {
        Write-Warning "Not recording the web host add-on: there is no BeagleTerm.exe in $appDir. Start it with 'beaglectl web start' once BeagleTerm is installed."
        return
    }
    $hasAddon = (Test-Path -LiteralPath (Join-Path $appDir 'beagle-web.exe')) -or (Test-Path -LiteralPath (Join-Path $appDir 'beagle-web.dll'))
    if (-not $hasAddon) {
        Write-Warning "Not recording the web host add-on: it is not in this version. Start it with 'beaglectl web start' once it is installed."
        if (-not $WebLaunchesFile) { Remove-Item -LiteralPath $installRecord -ErrorAction SilentlyContinue }
        return
    }
    try {
        Write-WebRestartRecord $webRecord $script:webLaunches
        # Carried over into the caller's file: the window must not ALSO find it and start the same host twice.
        if ($WebLaunchesFile) { Remove-Item -LiteralPath $installRecord -ErrorAction SilentlyContinue }
        $who = if ($WebLaunchesFile) { 'the deploy starts it in your desktop session' } else { 'BeagleTerm starts it' }
        foreach ($a in $script:webLaunches) {
            Write-Host "Web host add-on recorded; $who once BeagleTerm's session server is up: BeagleTerm.exe $a" -ForegroundColor Green
        }
    } catch {
        Write-Warning "Could not record the web host add-on ($($_.Exception.Message)). Start it again with 'beaglectl web start'."
    }
}

function Exit-GuiRunning([string]$Why) {
    Remove-Quietly $stageDir
    Save-WebRestartRecord
    [Console]::Error.WriteLine("ERROR: $Why")
    exit $ExitGuiRunning
}

# Without -CloseGui a running GUI is the user's to close: refuse before doing any work.
if (-not $CloseGui) {
    $gui = Get-AppDirGui
    if ($gui) {
        [Console]::Error.WriteLine("ERROR: BeagleTerm is running from $appDir (PID $($gui.ProcessId -join ', ')). Close it and re-run.")
        exit $ExitGuiRunning
    }
}

# The install is TRANSACTIONAL: the new package is copied in full to a sibling staging
# directory and checked BEFORE anything that is running or installed is touched, then swapped in
# by rename with the previous version kept until the swap lands. Clearing the install first and
# copying second meant a copy that failed halfway (a locked source file, a full disk) left the
# user with no working app at all.
$stageDir = "$appDir.new"
$oldDir   = "$appDir.old"

function Remove-Quietly([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# An earlier run killed between its two renames leaves no install and a complete .old: put it back
# before doing anything else, or this run would treat the machine as a first install.
if (-not (Test-Path -LiteralPath $appDir) -and (Test-Path -LiteralPath $oldDir)) {
    Write-Host "Restoring the previous install left by an interrupted upgrade" -ForegroundColor Yellow
    [System.IO.Directory]::Move($oldDir, $appDir)
}

Write-Host "Staging $Source -> $stageDir" -ForegroundColor Cyan
Remove-Quietly $stageDir
try {
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
    Copy-Item -Path (Join-Path $Source '*') -Destination $stageDir -Recurse -Force
    Get-ChildItem -Path $stageDir -Filter '*.pdb' -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

    # A copy that returned without throwing is not proof it is complete: compare every source file
    # (pdbs excepted - stripped above) to what landed.
    $srcRoot = (Resolve-Path -LiteralPath $Source).Path.TrimEnd('\')
    foreach ($f in Get-ChildItem -LiteralPath $srcRoot -Recurse -File -Force | Where-Object { $_.Extension -ne '.pdb' }) {
        $rel = $f.FullName.Substring($srcRoot.Length).TrimStart('\')
        $copied = Join-Path $stageDir $rel
        if (-not (Test-Path -LiteralPath $copied) -or (Get-Item -LiteralPath $copied).Length -ne $f.Length) {
            throw "staged copy is incomplete: $rel"
        }
    }

    if (-not $SkipVerify) {
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'verify-package.ps1') -Path $stageDir -SkipSmoke
        if ($LASTEXITCODE -ne 0) { throw "the staged package failed verification (verify-package.ps1 exit $LASTEXITCODE)" }
    }
}
catch {
    Remove-Quietly $stageDir
    Write-Error "Install aborted before touching the current version: $($_.Exception.Message)"
}

# Ends everything running out of the install directory: the web host add-on (its command line recorded
# first, so it can be started again), the GUI (closed politely through windows-gui-close.ps1 with
# -CloseGui; without it the install refuses — before the add-on is touched), the daemons, then whatever
# else runs from here. Called right before the swap, and again whenever the swap is refused, because a GUI
# can be started at any moment — and a GUI started now also starts a daemon of its own from this directory.
function Stop-AppDirProcesses {
    $gui = Get-AppDirGui
    if ($gui -and -not $CloseGui) {
        Exit-GuiRunning "BeagleTerm was started from $appDir during the install (PID $($gui.ProcessId -join ', ')). Close it and re-run; the current version is untouched."
    }

    $all = Get-AppDirProcesses
    Save-WebAddonLaunches $all
    $web = @($all | Where-Object { (Get-AppDirRole $_) -in 'web', 'web-launcher' })
    if ($web) {
        Write-Host "Stopping the web host add-on: $(Format-ProcessList $web)" -ForegroundColor Yellow
        Stop-WebAddon -Processes $web -TimeoutSec $WebStopTimeoutSec -Log { param($m) Write-Host $m }
    }

    if ($gui) {
        Write-Host "Closing BeagleTerm (pid $($gui.ProcessId -join ', '))" -ForegroundColor Yellow
        [void](Close-BeagleTermGui -AppDir $appDir -Instance $Instance -Log { param($m) Write-Host "  $m" })
    }

    $procs = @(Get-AppDirProcesses | Where-Object { (Get-AppDirRole $_) -ne 'gui' })
    if (-not $procs) { return }
    Write-Host "Stopping $($procs.Count) process(es) running from ${appDir}: $(Format-ProcessList $procs). Work running in their sessions ends; saved layouts and transcripts are kept." -ForegroundColor Yellow
    # Graceful first: --stop-local asks each daemon to shut itself down over its own socket
    # (server.shutdown), so it saves state and tells any attached GUI before going. Fall back to
    # a kill if it does not go. --all-instances is needed only to LOOK in every namespace (a daemon
    # of this install may live in any instance's); --only-pids is what bounds the stop to the
    # processes found above, so a dev/E2E/other-root daemon with live work is never touched.
    $daemons = @($procs | Where-Object { (Get-AppDirRole $_) -eq 'daemon' })
    $dll = Join-Path $appDir 'BeagleTerm.SessionServer.dll'
    if ($daemons -and (Test-Path $dll)) {
        $pidList = @($daemons | ForEach-Object { $_.ProcessId })
        & dotnet $dll --stop-local --all-instances --only-pids ($pidList -join ',') 2>&1 | ForEach-Object { Write-Host "  $_" -ForegroundColor Gray }
        Start-Sleep -Seconds 2
    }
    foreach ($d in $procs) {
        # Identity is re-checked before the kill: the pid may have been reused in the meantime.
        $live = Get-CimInstance Win32_Process -Filter "ProcessId=$($d.ProcessId)" -ErrorAction SilentlyContinue
        if ($live -and $live.CreationDate -eq $d.CreationDate -and (Test-UnderDir $live $appDir)) {
            Write-Host "  killing $($d.Name) (pid $($d.ProcessId))" -ForegroundColor Gray
            Stop-Process -Id $d.ProcessId -Force -ErrorAction SilentlyContinue
        }
    }
    Start-Sleep -Seconds 2
}

# From the first stop on, every way out of this script records the web host add-on for a restart (Save-WebRestartRecord
# runs once): in the new version after a swap, in the old one after a refusal or a rollback.
try {
Stop-AppDirProcesses

Write-Host "Installing to $appDir" -ForegroundColor Cyan
# Activate by rename. Immediately before each attempt, a GUI started from the directory since the
# stop above (a relaunched window; twice on the tablet, 4-17s after the close) is closed again, up to
# $GuiCloseAttempts times. That is checked, never inferred from the rename: a directory holding a
# running exe can still be renamed when nothing has it as its working directory, and the swap would
# then leave the old GUI running out of the retired copy.
# The old directory can also be refused while something still holds a handle inside it (a
# just-stopped daemon lingers briefly): retry a few times, then give up with the current version
# intact. Nothing has been deleted at this point, so failure here costs nothing.
Remove-Quietly $oldDir
$retired = -not (Test-Path -LiteralPath $appDir)
$guiCloses = 0
$plainRetries = 0
while (-not $retired) {
    if ($BeforeSwapHook) { & $BeforeSwapHook }
    if (Get-AppDirGui) {
        if (-not $CloseGui) { Stop-AppDirProcesses } # refuses with exit 3
        if (++$guiCloses -gt $GuiCloseAttempts) {
            Exit-GuiRunning "BeagleTerm kept being started from $appDir ($GuiCloseAttempts closes during this install). The current version is untouched and still works; re-run when it stays closed."
        }
        Write-Host "BeagleTerm was started again during the install; closing it (attempt $guiCloses of $GuiCloseAttempts)" -ForegroundColor Yellow
        Stop-AppDirProcesses
        continue # look again before swapping
    }
    try { [System.IO.Directory]::Move($appDir, $oldDir); $retired = $true; break }
    catch { }
    $running = Get-AppDirProcesses
    if (++$plainRetries -ge 5) { break }
    elseif ($running) { Stop-AppDirProcesses }
    else { Start-Sleep -Seconds 2 }
}
if (-not $retired) {
    Remove-Quietly $stageDir
    $holders = @(Get-AppDirProcesses)
    $what = if ($holders) { "still running from it: $(Format-ProcessList $holders)" } else { 'no process runs from it, so a handle or a working directory inside it holds it' }
    Write-Error "Could not replace ${appDir}: something still holds it open ($what). The current version is untouched and still works. Close anything running from it (or run 'tman stop-daemon') and re-run."
}
try {
    [System.IO.Directory]::Move($stageDir, $appDir)
}
catch {
    $activateError = $_.Exception.Message
    # Put the working version back before reporting; the staged copy stays for inspection.
    if (Test-Path -LiteralPath $oldDir) { [System.IO.Directory]::Move($oldDir, $appDir) }
    Write-Error "Activation failed ($activateError). Rolled back to the previous version."
}
# The swap landed; the previous version has served its purpose. Failing to delete it is harmless
# (the next run clears it), so it is not an error.
Remove-Quietly $oldDir
}
finally {
    Save-WebRestartRecord
}

# Launcher on PATH
New-Item -ItemType Directory -Force -Path $binDir | Out-Null
Remove-Item (Join-Path $binDir 'beagle-term.exe') -Force -ErrorAction SilentlyContinue
$installedExe = Join-Path $appDir 'BeagleTerm.exe'
"@`"$installedExe`" %*" | Set-Content -Path (Join-Path $binDir 'beagle-term.cmd') -Encoding ASCII

if (-not $NoShortcut) {
    $startMenu = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
    New-Item -ItemType Directory -Force -Path $startMenu | Out-Null
    $shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut((Join-Path $startMenu 'BeagleTerm.lnk'))
    $shortcut.TargetPath = $installedExe
    $shortcut.WorkingDirectory = $appDir
    $shortcut.Description = 'BeagleTerm'
    $shortcut.Save()
    Write-Host "Start Menu: $startMenu\BeagleTerm.lnk" -ForegroundColor Gray
}

$size = '{0:N0} MB' -f ((Get-ChildItem $appDir -Recurse -File | Measure-Object Length -Sum).Sum / 1MB)
Write-Host "Installed  $appDir ($size)" -ForegroundColor Green
Write-Host "Launcher   $binDir\beagle-term.cmd" -ForegroundColor Green

$onPath = ($env:PATH -split ';') -contains $binDir
if (-not $onPath) {
    Write-Host ""
    Write-Host "NOTE: $binDir is not on PATH. To add it for your user:" -ForegroundColor Yellow
    Write-Host "  [Environment]::SetEnvironmentVariable('PATH', [Environment]::GetEnvironmentVariable('PATH','User') + ';$binDir', 'User')" -ForegroundColor Yellow
}
