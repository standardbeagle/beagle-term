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
    [switch]$NoShortcut
)

$ErrorActionPreference = 'Stop'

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
#   the GUI      — the user's call to close; refuse and say so.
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

$procs = Get-CimInstance Win32_Process -Filter "Name='BeagleTerm.exe' OR Name='BeagleTerm.SessionServer.exe' OR Name='dotnet.exe'" |
    Where-Object { & $inAppDir $_ }

$gui = $procs | Where-Object { $_.Name -eq 'BeagleTerm.exe' }
if ($gui) {
    Write-Error "BeagleTerm is running from $appDir (PID $($gui.ProcessId -join ', ')). Close it and re-run."
}

foreach ($d in $procs) {
    Write-Host "Stopping local session server (pid $($d.ProcessId)) — it holds the install directory" -ForegroundColor Gray
    # Graceful first: --stop-local now asks the daemon to shut itself down over its own socket
    # (server.shutdown), so it saves state and tells any attached GUI before going. Fall back to
    # a kill if it does not go. --all-instances because an install replaces the binary these
    # daemons are RUNNING, whichever instance namespace each of them lives in; a scoped stop would
    # leave the others holding the install directory and the copy below would fail.
    $dll = Join-Path $appDir 'BeagleTerm.SessionServer.dll'
    if (Test-Path $dll) {
        & dotnet $dll --stop-local --all-instances 2>&1 | Out-Null
    }
    Start-Sleep -Seconds 2
    if (Get-Process -Id $d.ProcessId -ErrorAction SilentlyContinue) {
        Stop-Process -Id $d.ProcessId -Force -ErrorAction SilentlyContinue
    }
}
if ($procs) { Start-Sleep -Seconds 2 }

Write-Host "Installing to $appDir" -ForegroundColor Cyan
# Clear the CONTENTS, never the directory itself. Removing the directory deleted every file and
# then failed on the directory when something still held a handle to it (a just-stopped daemon's
# working directory lingers for a moment) - leaving the install empty and the script stopped
# before the copy. A held directory handle does not stop its contents being replaced.
New-Item -ItemType Directory -Force -Path $appDir | Out-Null
Get-ChildItem -LiteralPath $appDir -Force | Remove-Item -Recurse -Force
Copy-Item -Path (Join-Path $Source '*') -Destination $appDir -Recurse -Force
Get-ChildItem -Path $appDir -Filter '*.pdb' -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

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
