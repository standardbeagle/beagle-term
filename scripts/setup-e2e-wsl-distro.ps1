# Create (or repair, or remove) the dedicated WSL distro the E2E suite drives.
#
#   pwsh scripts/setup-e2e-wsl-distro.ps1            # create if missing, provision, verify
#   pwsh scripts/setup-e2e-wsl-distro.ps1 -Remove    # unregister it and delete its disk
#   tman e2e-distro                                  # the first form
#
# Why this exists: the WSL specs used to run against whatever distro was the machine's
# default — the developer's working one. Four of them reset the host by killing every session
# daemon in it (wsl-bootstrap, the WSL half of stale-binary-upgrade, one test each in
# connections and wsl-pty), which is the right way to test a cold bootstrap and the wrong
# thing to do to a distro someone has live terminals in. So those tests had to be held back
# by hand, and the deployment paths they cover went unexercised on most runs.
#
# A distro has its own PID namespace and its own filesystem, so a pkill inside this one
# cannot reach a process in another. scripts/run-e2e.ps1 points the suite here
# (BEAGLE_E2E_WSL_DISTRO) whenever this distro exists, and only then runs the @destructive
# tests unprompted.
#
# The rootfs comes from `docker export ubuntu:24.04` in the distro that already hosts the
# Docker fixtures — nothing to download by hand, and the same base image the SSH fixtures
# are built on. Docker itself stays where it is; this distro is only a WSL connect target.

param(
    [string]$Name = 'beagle-e2e',
    # Where the distro's ext4.vhdx lives. Roughly 2 GB once provisioned.
    [string]$Location,
    # Distro that has Docker. Default: the machine's default distro, as the fixture scripts use.
    [string]$DockerDistro,
    [string]$User = 'e2e',
    # Deliberately far from the 1000 a first user gets — see provision-e2e-distro.sh.
    [int]$Uid = 61234,
    [switch]$Remove
)

$ErrorActionPreference = 'Stop'
# wsl.exe prints UTF-16 unless told otherwise, which turns every name into "U b u n t u".
$env:WSL_UTF8 = '1'

$repo = Split-Path $PSScriptRoot -Parent
if (-not $Location) { $Location = Join-Path $env:LOCALAPPDATA "BeagleTerm\wsl\$Name" }

function Get-Distros {
    @(& wsl.exe -l -q 2>$null | ForEach-Object { ($_ -replace "`0", '').Trim() } | Where-Object { $_ })
}

function Invoke-Wsl {
    # Runs a command in a distro and fails loudly; returns its stdout lines.
    param([string]$Distro, [string]$AsUser, [string[]]$Command)
    $wslArgs = @()
    if ($Distro) { $wslArgs += @('-d', $Distro) }
    if ($AsUser) { $wslArgs += @('-u', $AsUser) }
    $out = & wsl.exe @wslArgs '--' @Command
    if ($LASTEXITCODE -ne 0) { throw "wsl $($wslArgs -join ' ') -- $($Command -join ' ') exited $LASTEXITCODE" }
    return $out
}

function ConvertTo-WslPath([string]$Distro, [string]$WindowsPath) {
    (Invoke-Wsl -Distro $Distro -Command @('wslpath', '-a', ($WindowsPath -replace '\\', '/'))).Trim()
}

$distros = Get-Distros
if ($distros.Count -eq 0) { throw 'WSL has no distros; the E2E distro is built from one that has Docker.' }

if ($Remove) {
    if ($distros -notcontains $Name) { Write-Host "No distro named $Name; nothing to remove."; exit 0 }
    # Unregistering deletes the distro's disk. It is only ever this one, by exact name.
    & wsl.exe --unregister $Name
    if ($LASTEXITCODE -ne 0) { throw "wsl --unregister $Name exited $LASTEXITCODE" }
    Write-Host "Removed $Name." -ForegroundColor Green
    exit 0
}

if ($distros -notcontains $Name) {
    Write-Host "Creating WSL distro $Name at $Location" -ForegroundColor Cyan
    New-Item -ItemType Directory -Force -Path $Location | Out-Null
    $tar = Join-Path $Location 'rootfs.tar'
    $container = "$Name-rootfs-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
    $tarInWsl = ConvertTo-WslPath $DockerDistro $tar
    try {
        Invoke-Wsl -Distro $DockerDistro -Command @('docker', 'create', '--name', $container, 'ubuntu:24.04') | Out-Null
        Invoke-Wsl -Distro $DockerDistro -Command @('docker', 'export', '-o', $tarInWsl, $container) | Out-Null
    } finally {
        $dockerDistroArgs = if ($DockerDistro) { @('-d', $DockerDistro) } else { @() }
        & wsl.exe @dockerDistroArgs '--' docker rm -f $container 2>&1 | Out-Null
    }
    try {
        & wsl.exe --import $Name $Location $tar --version 2
        if ($LASTEXITCODE -ne 0) { throw "wsl --import $Name exited $LASTEXITCODE" }
    } finally {
        Remove-Item $tar -ErrorAction SilentlyContinue
    }
} else {
    Write-Host "WSL distro $Name already exists; re-running provisioning." -ForegroundColor Cyan
}

$provision = ConvertTo-WslPath $Name (Join-Path $repo 'tests\playwright\fixtures\wsl\provision-e2e-distro.sh')
$mockClaude = ConvertTo-WslPath $Name (Join-Path $repo 'tests\playwright\fixtures\mock-claude.js')
$mockAcp = ConvertTo-WslPath $Name (Join-Path $repo 'tests\BeagleTerm.Tests\Fixtures\mock-acp.js')
& wsl.exe -d $Name -u root '--' bash $provision $User "$Uid" $mockClaude $mockAcp
if ($LASTEXITCODE -ne 0) { throw "provisioning $Name failed (exit $LASTEXITCODE)" }

# wsl.conf (default user, no systemd) is read when the distro starts. Terminating THIS distro
# is what applies it; no other distro is touched.
& wsl.exe --terminate $Name | Out-Null

# ── Verify ───────────────────────────────────────────────────────────────────────────────
$problems = @()

$who = (Invoke-Wsl -Distro $Name -Command @('id', '-un')).Trim()
if ($who -ne $User) { $problems += "default user is '$who', expected '$User'" }

foreach ($tool in @('pwsh', 'dotnet', 'htop', 'rsync', 'git', 'sqlite3', 'pkill', 'node')) {
    & wsl.exe -d $Name '--' sh -c "command -v $tool >/dev/null 2>&1"
    if ($LASTEXITCODE -ne 0) { $problems += "$tool is not on PATH in $Name" }
}

# The claude stand-in must be where the real one is: on the interactive shell's PATH and NOT on a
# non-interactive one — otherwise the specs stop covering the daemon's own PATH resolution.
foreach ($stand in @('claude', 'opencode')) {
    & wsl.exe -d $Name '--' bash -ic "command -v $stand >/dev/null 2>&1"
    if ($LASTEXITCODE -ne 0) { $problems += "$stand is not on the interactive shell's PATH in $Name" }
    & wsl.exe -d $Name '--' sh -c "command -v $stand >/dev/null 2>&1"
    if ($LASTEXITCODE -eq 0) { $problems += "$stand is on the non-interactive PATH in $Name; its specs would no longer test the daemon's PATH resolution" }
}

# A session starts in $HOME and the WSL specs assert that `ls` there lists something. A home
# holding only dot-files makes them fail for a reason that is not the app's.
$visible = ((& wsl.exe -d $Name '--' sh -c 'ls "$HOME" | wc -l') -join '').Trim()
if ($visible -notmatch '^\d+$' -or [int]$visible -lt 1) {
    $problems += "the home directory in $Name has nothing for ``ls`` to list; the WSL directory-listing specs need visible entries"
}

# What the app's deploy probe asks (RemoteConnectionBase.RemoteDotnetProbeScript): the installed 10.x
# runtimes, not the SDK's version; a 10.0.0 prerelease does not count (ServerDeployment.IsDotNetCompatible).
# None means every connect here deploys the self-contained payload, and the framework-dependent path
# silently loses its WSL coverage.
$dotnetRuntimes = @(& wsl.exe -d $Name '--' sh -c 'dotnet --list-runtimes 2>/dev/null')
if (-not ($dotnetRuntimes -match '^Microsoft\.NETCore\.App 10\.(?!0\.0-)')) {
    $problems += "``dotnet --list-runtimes`` names no Microsoft.NETCore.App 10.x in $Name; the framework-dependent server needs that runtime"
}

# The claim this distro exists to make: its daemon socket directory is not one any other
# distro can see. The directory is resolved the way the app resolves it
# (RemoteConnectionBase.RemoteSocketPathPrologue), a uniquely named file is dropped beside
# where the socket would be, and every other RUNNING distro is searched for it as root. A
# stopped distro is not started just to be searched: it has no daemon to collide with, and
# starting someone's distro is not this script's business.
$probe = ".beagle-e2e-isolation-$([guid]::NewGuid().ToString('N'))"
$base = (Invoke-Wsl -Distro $Name -Command @('sh', '-c', 'printf %s "${XDG_RUNTIME_DIR:-/tmp}"')).Trim()
Invoke-Wsl -Distro $Name -Command @('sh', '-c', "touch '$base/$probe'") | Out-Null
try {
    $running = @(& wsl.exe -l -q --running 2>$null | ForEach-Object { ($_ -replace "`0", '').Trim() } | Where-Object { $_ -and $_ -ne $Name })
    foreach ($other in $running) {
        $seen = & wsl.exe -d $other -u root '--' sh -c "ls -d /run/user/*/$probe /mnt/wslg/run/user/*/$probe /mnt/wslg/runtime-dir/$probe /tmp/$probe 2>/dev/null"
        if ($seen) { $problems += "the socket directory of $Name ($base) is visible from $other as $($seen -join ', ') - the two would share a daemon" }
    }
} finally {
    & wsl.exe -d $Name '--' sh -c "rm -f '$base/$probe'" | Out-Null
}

if ($problems) {
    Write-Host "E2E distro $Name is NOT usable:" -ForegroundColor Red
    $problems | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    exit 1
}

Write-Host "E2E distro $Name is ready (user $who, sockets under $base, isolated from: $(if ($running) { $running -join ', ' } else { 'no other running distro' }))." -ForegroundColor Green
Write-Host 'scripts/run-e2e.ps1 uses it automatically. To run a spec against it by hand:'
Write-Host "  `$env:BEAGLE_E2E_WSL_DISTRO = '$Name'; tman e2e1 tests/wsl-bootstrap.spec.ts"
exit 0
