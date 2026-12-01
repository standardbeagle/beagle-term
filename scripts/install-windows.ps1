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
    [string]$BeforeSwapHook
)

$ErrorActionPreference = 'Stop'

# Exit code for "refused because the GUI is running": the one failure a caller can fix by closing it
# and running this again, so it is told apart from every other failure (exit 1).
$ExitGuiRunning = 3

. (Join-Path $PSScriptRoot 'windows-gui-close.ps1')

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
# Two different things can be holding it, and they need different treatment:
#
#   the GUI      — the user's call to close; refuse and say so (exit 3). A deploy that has
#                  already closed it passes -CloseGui, and it is closed again before the swap.
#   the daemon   — the local SessionServer deliberately outlives the GUI (tmux model), so
#                  it is still holding the directory long after the window is gone. Reaping
#                  it is the installer's job, not the user's. It also runs as `dotnet exec
#                  <dll>`, so its process NAME and PATH are dotnet.exe — matching on those
#                  never finds it. Match on the command line.
$inAppDir = {
    param($p)
    ($p.CommandLine -and $p.CommandLine -like "*$appDir*") -or
    ($p.ExecutablePath -and $p.ExecutablePath.StartsWith($appDir, [StringComparison]::OrdinalIgnoreCase))
}

function Get-AppDirProcesses {
    @(Get-CimInstance Win32_Process -Filter "Name='BeagleTerm.exe' OR Name='BeagleTerm.SessionServer.exe' OR Name='dotnet.exe'" |
        Where-Object { & $inAppDir $_ })
}

function Get-AppDirGui { @(Get-AppDirProcesses | Where-Object { $_.Name -eq 'BeagleTerm.exe' }) }

function Exit-GuiRunning([string]$Why) {
    Remove-Quietly $stageDir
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

# Ends everything running out of the install directory: the GUI (closed politely through
# windows-gui-close.ps1 with -CloseGui; without it the install refuses), then the daemons. Called
# right before the swap, and again whenever the swap is refused, because a GUI can be started at any
# moment — and a GUI started now also starts a daemon of its own from this directory.
function Stop-AppDirProcesses {
    $gui = Get-AppDirGui
    if ($gui) {
        if (-not $CloseGui) {
            Exit-GuiRunning "BeagleTerm was started from $appDir during the install (PID $($gui.ProcessId -join ', ')). Close it and re-run; the current version is untouched."
        }
        Write-Host "Closing BeagleTerm (pid $($gui.ProcessId -join ', '))" -ForegroundColor Yellow
        [void](Close-BeagleTermGui -AppDir $appDir -Instance $Instance -Log { param($m) Write-Host "  $m" })
    }

    $procs = @(Get-AppDirProcesses | Where-Object { $_.Name -ne 'BeagleTerm.exe' })
    if (-not $procs) { return }
    $pidList = @($procs | ForEach-Object { $_.ProcessId })
    Write-Host "Stopping $($pidList.Count) process(es) running from $appDir (pid $($pidList -join ', ')). Work running in their sessions ends; saved layouts and transcripts are kept." -ForegroundColor Yellow
    # Graceful first: --stop-local asks each daemon to shut itself down over its own socket
    # (server.shutdown), so it saves state and tells any attached GUI before going. Fall back to
    # a kill if it does not go. --all-instances is needed only to LOOK in every namespace (a daemon
    # of this install may live in any instance's); --only-pids is what bounds the stop to the
    # processes found above, so a dev/E2E/other-root daemon with live work is never touched.
    $dll = Join-Path $appDir 'BeagleTerm.SessionServer.dll'
    if (Test-Path $dll) {
        & dotnet $dll --stop-local --all-instances --only-pids ($pidList -join ',') 2>&1 | ForEach-Object { Write-Host "  $_" -ForegroundColor Gray }
    }
    Start-Sleep -Seconds 2
    foreach ($d in $procs) {
        # Identity is re-checked before the kill: the pid may have been reused in the meantime.
        $live = Get-CimInstance Win32_Process -Filter "ProcessId=$($d.ProcessId)" -ErrorAction SilentlyContinue
        if ($live -and $live.CreationDate -eq $d.CreationDate -and (& $inAppDir $live)) {
            Stop-Process -Id $d.ProcessId -Force -ErrorAction SilentlyContinue
        }
    }
    Start-Sleep -Seconds 2
}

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
    Write-Error "Could not replace ${appDir}: something still holds it open. The current version is untouched and still works. Close anything running from it (or run 'tman stop-daemon') and re-run."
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
