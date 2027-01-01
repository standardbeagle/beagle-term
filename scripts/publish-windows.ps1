# Publish the Windows desktop app to publish/win-x64.
#
#   tman publish-win     # this script
#   tman install-win     # install the result
#
# Windows-only counterpart to scripts/build.sh (which does all four RIDs). It reproduces
# build.sh's contract for the pieces a Windows install actually needs:
#
#   1. clean output      — `dotnet publish` does NOT clean, so a previous build's files
#                          survive; that is how stale session servers get shipped
#   2. app publish       — with the .NET runtime inside, frontend built into wwwroot
#   3. embed servers     — copy the freshly built linux-x64{,-fd} session servers from the
#                          build output into the publish dir. The csproj's
#                          PublishSessionServer target writes them to bin/ only; build.sh
#                          copies them into publish/ and this must too, or the installed
#                          app deploys whatever stale binaries were lying around.
#   4. tar.gz + .hash    — prebuilt so WSL/SSH bootstrap doesn't tar at runtime. The FD
#                          tarball's .hash is what stale-binary detection compares, so
#                          shipping without it silently defeats redeploy-on-change.
#
# Self-contained (matches build.sh): the target machine needs no .NET. As -p:SelfContained=true, never
# --self-contained: the app's nested SessionServer build has no RuntimeIdentifier, and the csproj takes only the
# property away from it (NETSDK1191 otherwise).
# Never add PublishSingleFile — PSSnapInReader needs Assembly.Location.

param(
    [string]$Configuration = 'Release',
    [switch]$NoClean,
    # Leave out the optional web host add-on (beagle-web); the package is complete without it.
    [switch]$NoWeb,
    # Stamped into the assemblies (-p:Version). Release builds pass the tag; local builds leave it.
    [string]$Version
)

$ErrorActionPreference = 'Stop'

$repo = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'fleet-cores.ps1')   # Get-FleetMsBuildArgs: -m:N under a fleet booking, else nothing
Set-Location $repo

# Content hash of a deployed payload — the value stale-server detection compares against.
#
# THREE producers of this number have to agree: this script, payload_hash() in
# scripts/build.sh, and ServerVersionHash.ComputeDirectory in C# (the dev-tree fallback).
# All three hashed BeagleTerm.SessionServer.dll alone, which is one file out of 109 in the
# FD payload and 296 in the SC one — so a release changing only Core/Services/Capabilities,
# the embedded PsBash module or a dependency shipped an unchanged hash and every remote host
# kept running the old server. The tell was that linux-x64.hash and linux-x64-fd.hash came
# out identical across a 139MB and a 60MB payload; they must never match again.
#
# The manifest is a contract: "{sha256}  {relative/path}\n" per file, paths with forward
# slashes, sorted ordinal, *.pdb excluded (deploy deletes those on the remote). Hash of that
# text is the answer. ServerVersionHashShellParityTests pins the shell half against C#.
function Get-PayloadHash {
    param([Parameter(Mandatory)][string]$Directory)

    if (-not (Test-Path $serverDll)) {
        throw "Cannot compute payload hash: $serverDll not built. Stale-server detection would ship a wrong value."
    }

    $hash = & dotnet $serverDll --hash-dir $Directory
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($hash)) {
        throw "--hash-dir failed for $Directory (exit $LASTEXITCODE)"
    }
    return $hash.Trim()
}

# Builds the bctl command-line tool (tools/bctl, Go) for one target. Static
# (CGO off) so the Linux build runs on any host the session server is deployed to, with no libc
# or runtime to match. The version is stamped from -Version, like the .NET assemblies.
# -Package ./cmd/beaglectl builds the compatibility shim for the old name instead.
function Build-Bctl {
    param([Parameter(Mandatory)][string]$Goos, [Parameter(Mandatory)][string]$Output, [string]$Package = '.')

    if (-not (Get-Command go -ErrorAction SilentlyContinue)) {
        throw "Go is required to build bctl (tools/bctl), and 'go' is not on PATH. Refusing to ship a package without it."
    }
    $ldflags = '-s -w'
    if ($Version) { $ldflags += " -X main.version=$Version" }
    $oldGoos, $oldGoarch, $oldCgo = $env:GOOS, $env:GOARCH, $env:CGO_ENABLED
    try {
        $env:GOOS = $Goos; $env:GOARCH = 'amd64'; $env:CGO_ENABLED = '0'
        Push-Location (Join-Path $repo 'tools\bctl')
        try {
            & go build -trimpath -ldflags $ldflags -o $Output $Package
            if ($LASTEXITCODE -ne 0) { throw "go build failed for bctl $Package ($Goos, exit $LASTEXITCODE)" }
        } finally { Pop-Location }
    } finally {
        $env:GOOS, $env:GOARCH, $env:CGO_ENABLED = $oldGoos, $oldGoarch, $oldCgo
    }
}

# Builds bctl and, beside it, the beaglectl shim (tools/bctl/cmd/beaglectl: runs that bctl, for
# callers that still use the old name) into -Directory. -Exe is '.exe' for Windows.
function Build-BctlAndShim {
    param([Parameter(Mandatory)][string]$Goos, [Parameter(Mandatory)][string]$Directory, [string]$Exe = '')
    Build-Bctl -Goos $Goos -Output (Join-Path $Directory "bctl$Exe")
    Build-Bctl -Goos $Goos -Output (Join-Path $Directory "beaglectl$Exe") -Package './cmd/beaglectl'
}

# Builds the agents' shim (tools/bctl/cmd/agentshim) into <Directory>\agent-shim, as one copy per agent that takes
# BeagleTerm's tools only on its command line, each in a folder of its own: the daemon puts those first on a terminal's
# PATH (AgentPluginEnvironment.Shimmed, which names the same agents).
function Build-AgentShims {
    param([Parameter(Mandatory)][string]$Goos, [Parameter(Mandatory)][string]$Directory, [string]$Exe = '')
    $shims = Join-Path $Directory 'agent-shim'
    if (Test-Path $shims) { Remove-Item -Recurse -Force $shims }
    $first = Join-Path $shims "codex\codex$Exe"
    Build-Bctl -Goos $Goos -Output $first -Package './cmd/agentshim'
    foreach ($agent in 'copilot', 'goose', 'pi') {
        New-Item -ItemType Directory -Force -Path (Join-Path $shims $agent) | Out-Null
        Copy-Item -Force $first (Join-Path $shims "$agent\$agent$Exe")
    }
}

# Copies bctl's agent plugin (tools/bctl/agent-plugin: a Claude Code marketplace holding
# the beagleterm plugin) into <Destination>\agent-plugin. The daemon names its beagleterm\ in every
# terminal's CLAUDE_CODE_PLUGIN_DIRS (AgentPluginEnvironment); bctl embeds the same files.
function Copy-AgentPlugin {
    param([Parameter(Mandatory)][string]$Destination)
    $target = Join-Path $Destination 'agent-plugin'
    if (Test-Path $target) { Remove-Item -Recurse -Force $target }
    New-Item -ItemType Directory -Force -Path $target | Out-Null
    # -Force so the dot-directories (.claude-plugin) come along.
    Get-ChildItem -Force (Join-Path $repo 'tools\bctl\agent-plugin') |
        Copy-Item -Destination $target -Recurse -Force
}

# The third-party notices (NOTICE) travel with every package and payload.
function Copy-Notice {
    param([Parameter(Mandatory)][string]$Destination)
    $notice = Join-Path $repo 'NOTICE'
    if (-not (Test-Path $notice)) { throw "NOTICE missing at the repository root - refusing to ship without it." }
    Copy-Item -Force $notice (Join-Path $Destination 'NOTICE')
}

$rid        = 'win-x64'
$publishDir = Join-Path $repo "publish\$rid"
$project    = Join-Path $repo 'src\BeagleTerm\BeagleTerm.csproj'
# The session server built without a RID, for its own build-time commands (--hash-dir, --list-dir).
$serverDll  = Join-Path $repo "src\BeagleTerm.SessionServer\bin\$Configuration\net10.0\BeagleTerm.SessionServer.dll"
$buildOut   = Join-Path $repo "src\BeagleTerm\bin\$Configuration\net10.0\$rid"

if (-not $NoClean -and (Test-Path $publishDir)) {
    Write-Host "==> Cleaning $publishDir" -ForegroundColor Cyan
    Remove-Item -Recurse -Force $publishDir
}

# --- clear previously built bundles ------------------------------------------------
# The frontend's outDir is deliberately NOT emptied per build (vite.config.ts sets
# emptyOutDir:false): concurrent MSBuild copy passes still enumerate the previous run's
# content-hashed filenames, and deleting those mid-copy is the MSB3030 race the csproj
# comment describes. The cost is that src\BeagleTerm\wwwroot keeps every bundle ever built
# — 53 generations totalling 474 MB before anyone measured it — and the /MIR below faithfully
# ships all of them, so a 356 MB package weighed 820 MB.
#
# A publish is serial and has no concurrent copy pass, so it is the one place where starting
# from empty is safe. BuildFrontend lists wwwroot\index.html among its outputs, so removing
# the directory is enough to make the frontend rebuild; the stamp needs no special handling.
$srcWwwroot = Join-Path $repo 'src\BeagleTerm\wwwroot'
if (-not $NoClean -and (Test-Path $srcWwwroot)) {
    Write-Host "==> Clearing previously built bundles ($srcWwwroot)" -ForegroundColor Cyan
    Remove-Item -Recurse -Force $srcWwwroot
}

# Restore the whole solution first. The app's BuildLocalSessionServer target builds the session
# server through an MSBuild task, outside the app's own restore graph, so on a fresh checkout
# (the release runner) BeagleTerm.SessionServer has no obj\project.assets.json and the publish
# fails with NETSDK1004. A dev box always had one from an earlier build, which is why only the
# first tagged release found this. A plain solution restore produces every declared RID.
Write-Host "==> Restoring the solution" -ForegroundColor Cyan
dotnet restore (Join-Path $repo 'BeagleTerm.sln') --nologo -v:q
if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed ($LASTEXITCODE)" }

Write-Host "==> Publishing $rid ($Configuration)" -ForegroundColor Cyan
[string[]]$versionArgs = if ($Version) { @("-p:Version=$Version") } else { @() }
# The date of the commit being built, stamped into every assembly (Directory.Build.props, BuildInfo.CommitDate)
# for the window's build chip. The commit's date, not the clock's, so a rebuild stays byte-identical; a
# variable, so the payload publishes the app runs through Exec inherit it.
if (-not $env:BEAGLE_COMMIT_DATE) {
    $commitDate = git -C $repo log -1 --format=%cI 2>$null
    if ($LASTEXITCODE -eq 0 -and $commitDate) { $env:BEAGLE_COMMIT_DATE = "$commitDate".Trim() }
}
# The commit the package names in `build-commit`, as scripts/build.sh writes it (scripts/push-windows-commit.sh reads it).
# Read before anything is built. Outside a git checkout the package names none.
$buildCommit = git -C $repo rev-parse --verify --quiet HEAD 2>$null
if ($LASTEXITCODE -ne 0) { $buildCommit = $null }
elseif (git -C $repo status --porcelain) { $buildCommit = "$buildCommit changed" }
# The app and its local server load the same copies of the shared files, so both publishes precompile them
# (Precompile.targets). The payload publishes the app runs through Exec do not get that property, but one of their
# own. BEAGLE_PRECOMPILE=off and BEAGLE_PRECOMPILE_PAYLOAD=off build a package without the one or the other.
$precompiled = $env:BEAGLE_PRECOMPILE -ne 'off'
$precompile = "-p:BeaglePrecompile=$("$precompiled".ToLowerInvariant())"
$payloadPrecompiled = if ($env:BEAGLE_PRECOMPILE_PAYLOAD) { $env:BEAGLE_PRECOMPILE_PAYLOAD } else { 'on' }
if ($payloadPrecompiled -cnotin 'on', 'off') { throw "BEAGLE_PRECOMPILE_PAYLOAD is 'on' or 'off', not '$payloadPrecompiled'." }
$precompilePayload = "-p:BeaglePrecompilePayload=$(if ($payloadPrecompiled -eq 'on') { 'true' } else { 'false' })"
$selfContained = '-p:SelfContained=true'
# What an earlier build without the runtime left: the SDK writes these files again only when a package changed, not when
# SelfContained did, and would ship the old ones (verify-package: "mixed publish").
foreach ($name in 'BeagleTerm', 'BeagleTerm.SessionServer', 'BeagleTerm.Web') {
    foreach ($tree in 'bin', 'obj') {
        $dir = Join-Path $repo "src\$name\$tree\$Configuration\net10.0\$rid"
        if (Test-Path $dir) { Get-ChildItem $dir -File | Where-Object Name -match '\.(deps|runtimeconfig)\.json$|\.genruntimeconfig\.cache$' | Remove-Item -Force }
    }
}
dotnet publish $project -c $Configuration -r $rid $selfContained -o $publishDir $precompile $precompilePayload @versionArgs @(Get-FleetMsBuildArgs)
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

# --- re-sync wwwroot ---------------------------------------------------------------
# dotnet publish enumerates content files during EVALUATION, before the frontend build
# target runs. A bundle produced by that build is therefore not in the item list and is
# never copied — while index.html, which already existed, IS copied, carrying its new
# contents that point at the missing file. The package installs, launches, and shows a
# white screen: index.html asks for a main-*.js the package does not contain.
#
# The window is only open when frontend code changed, since the asset hash is content
# derived — which is why this survived every publish that touched C# alone.
#
# Mirroring after the build closes it. /MIR also removes stale assets from the publish dir —
# though the source is what actually needed pruning, which the clean step above now does.
$dstWwwroot = Join-Path $publishDir 'wwwroot'
if (Test-Path $srcWwwroot) {
    Write-Host "==> Syncing wwwroot" -ForegroundColor Cyan
    & robocopy $srcWwwroot $dstWwwroot /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
    # robocopy exit codes below 8 are success (0 = no change, 1 = copied, 3 = copied+extras).
    if ($LASTEXITCODE -ge 8) { throw "wwwroot sync failed (robocopy $LASTEXITCODE)" }
    $global:LASTEXITCODE = 0
}

# --- embed the freshly built session servers -------------------------------------
foreach ($variant in @('linux-x64', 'linux-x64-fd')) {
    $src = Join-Path $buildOut "session-server\$variant"
    $dst = Join-Path $publishDir "session-server\$variant"

    if (-not (Test-Path (Join-Path $src 'BeagleTerm.SessionServer.dll'))) {
        throw "Session server not built at $src — refusing to ship an app that cannot deploy to WSL/SSH."
    }

    Write-Host "==> Embedding session-server/$variant" -ForegroundColor Cyan
    if (Test-Path $dst) { Remove-Item -Recurse -Force $dst }
    New-Item -ItemType Directory -Force -Path $dst | Out-Null
    Copy-Item -Path (Join-Path $src '*') -Destination $dst -Recurse -Force

    # Native SQLite guard — mirrors build.sh. Without it the db capability degrades to
    # CapabilityUnavailable on the remote and nothing says why.
    foreach ($required in @('libe_sqlite3.so', 'Microsoft.Data.Sqlite.dll')) {
        if (-not (Test-Path (Join-Path $dst $required))) {
            throw "$dst/$required missing — refusing to ship a session-server package without its native SQLite asset."
        }
    }

    # bctl rides in every host payload, so a terminal on a WSL/SSH host can run it: the
    # daemon puts its own directory on the PATH of the terminals it spawns (PtyEnvironment).
    # Built BEFORE the hash below, which covers every file in the directory.
    Write-Host "==> Building bctl (linux) into session-server/$variant" -ForegroundColor Cyan
    Build-BctlAndShim -Goos 'linux' -Directory $dst
    Build-AgentShims -Goos 'linux' -Directory $dst
    # ...and again as tmux-shim/tmux: started under that name it answers tmux's commands from the
    # daemon's pane.* RPCs, and the daemon puts the directory FIRST on a terminal's PATH
    # (FakeTmuxEnvironment). A copy, not a symlink: the archive and the hash stay plain files.
    New-Item -ItemType Directory -Force -Path (Join-Path $dst 'tmux-shim') | Out-Null
    Copy-Item -Force (Join-Path $dst 'bctl') (Join-Path $dst 'tmux-shim\tmux')
    # ...and as program-ask, the Program Question Protocol's helper (PROGRAM_QUESTION_ASK).
    Copy-Item -Force (Join-Path $dst 'bctl') (Join-Path $dst 'program-ask')
    # ...and its agent plugin, which the daemon names in CLAUDE_CODE_PLUGIN_DIRS (AgentPluginEnvironment).
    Copy-AgentPlugin -Destination $dst
    Copy-Notice -Destination $dst

    # The package carries the tar.gz, its .hash and the .list of its files; the directory they are made from goes.
    $tar  = "$dst.tar.gz"
    $hash = "$dst.hash"
    $list = "$dst.list"
    Remove-Item $tar, $hash, $list -Force -ErrorAction SilentlyContinue
    # Windows' bundled bsdtar by absolute path. A bare `tar` can resolve to the MSYS/Git
    # GNU tar earlier on PATH, which reads "C:\..." as a remote host spec and dies with
    # "Cannot connect to C: resolve failed".
    & "$env:SystemRoot\System32\tar.exe" -czf $tar -C $dst .
    if ($LASTEXITCODE -ne 0) { throw "tar failed for $variant" }
    Get-PayloadHash $dst | Set-Content -Path $hash -NoNewline -Encoding ASCII
    $files = & dotnet $serverDll --list-dir $dst
    if ($LASTEXITCODE -ne 0 -or -not $files) { throw "--list-dir failed for $dst (exit $LASTEXITCODE)" }
    [System.IO.File]::WriteAllText($list, ($files -join "`n") + "`n")
    Remove-Item -Recurse -Force $dst
    Write-Host "    $([IO.Path]::GetFileName($tar)) + .hash + .list" -ForegroundColor Gray
}

# --- local (win-x64) session server, alongside the app binary ---------------------
# Without this the installed app opens a window and then fails EVERY local session with
# "Local SessionServer bridge is not available": LocalSessionBridge.FindServerBinary()
# probes AppContext.BaseDirectory for BeagleTerm.SessionServer.{dll,exe}, its dev-path
# probe (../../../../BeagleTerm.SessionServer/bin) does not exist in an install, and the
# "falling back to in-process" branch does not actually yield a working bridge.
# scripts/build.sh only ever built Unix server RIDs, so shipped Windows builds had no
# local daemon at all.
#
# Only files the app does not already carry are copied. The app and server are built from
# the same source in the same run, so their shared Core/Services assemblies are identical
# — but overwriting them is still pointless risk, and the dev-mode probe exists precisely
# because mismatched copies of those assemblies confuse `dotnet exec`.
$serverStage = Join-Path $repo "artifacts\publish-win-localserver"
$serverProj  = Join-Path $repo 'src\BeagleTerm.SessionServer\BeagleTerm.SessionServer.csproj'

Write-Host "==> Publishing local session server (win-x64)" -ForegroundColor Cyan
if (Test-Path $serverStage) { Remove-Item -Recurse -Force $serverStage }
dotnet publish $serverProj -c $Configuration -r $rid $selfContained $precompile -p:SkipSessionServer=true -p:SkipFrontend=true -o $serverStage --nologo -v:q @versionArgs @(Get-FleetMsBuildArgs)
if ($LASTEXITCODE -ne 0) { throw "local session server publish failed ($LASTEXITCODE)" }

$copied = 0
foreach ($f in Get-ChildItem $serverStage -File -Recurse) {
    $rel = $f.FullName.Substring($serverStage.Length).TrimStart('\')
    if ($rel -like '*.pdb') { continue }
    $target = Join-Path $publishDir $rel
    $isServerOwn = $rel -like 'BeagleTerm.SessionServer.*'
    if ($isServerOwn -or -not (Test-Path $target)) {
        New-Item -ItemType Directory -Force -Path (Split-Path $target -Parent) | Out-Null
        Copy-Item $f.FullName $target -Force
        $copied++
    }
}
Remove-Item -Recurse -Force $serverStage
Write-Host "    $copied file(s) added for the local daemon" -ForegroundColor Gray

# The PTY host, with a runtime of its own: it runs from a copy outside the package and outlives the next install
# (PtyHostRouting.Install). Its own bin/obj, as the linux-x64-fd payload has: the server's publish has just built the
# host without a runtime, and the SDK would ship that build's deps.json.
Write-Host "==> Publishing the PTY host" -ForegroundColor Cyan
dotnet publish (Join-Path $repo 'src\BeagleTerm.PtyHost\BeagleTerm.PtyHost.csproj') -c $Configuration -r $rid $selfContained `
    "-p:OutputPath=bin/$Configuration-sc/$rid/" "-p:IntermediateOutputPath=obj/$Configuration-sc/$rid/" `
    -p:DebugType=none -o (Join-Path $publishDir 'ptyhost') --nologo -v:q @versionArgs @(Get-FleetMsBuildArgs)
if ($LASTEXITCODE -ne 0) { throw "PTY host publish failed ($LASTEXITCODE)" }

# ps-bash's module as files of the package, signed with it. Without them every session unpacks it to %TEMP%, which a
# company's AppLocker or App Control rules commonly block (docs/design/windows-local-persistence.md 7.1).
Write-Host "==> Writing the ps-bash module" -ForegroundColor Cyan
& (Join-Path $publishDir 'BeagleTerm.SessionServer.exe') --write-psbash $publishDir
if ($LASTEXITCODE -ne 0) { throw "writing the ps-bash module failed ($LASTEXITCODE)" }

# --- the web host add-on (beagle-web), beside the app -------------------------------
# Its own executable because it alone needs ASP.NET Core, which it brings: the app must launch without it.
# Same copy rule as the local server — its own files always, shared ones only if absent — so the app's
# BeagleTerm.runtimeconfig.json (which names no ASP.NET Core; verify-package checks) is never replaced.
if (-not $NoWeb) {
    $webStage = Join-Path $repo "artifacts\publish-win-web"
    $webProj  = Join-Path $repo 'src\BeagleTerm.Web\BeagleTerm.Web.csproj'
    Write-Host "==> Publishing web host add-on (beagle-web)" -ForegroundColor Cyan
    if (Test-Path $webStage) { Remove-Item -Recurse -Force $webStage }
    dotnet publish $webProj -c $Configuration -r $rid $selfContained -p:SkipSessionServer=true -p:SkipFrontend=true -o $webStage --nologo -v:q @versionArgs @(Get-FleetMsBuildArgs)
    if ($LASTEXITCODE -ne 0) { throw "web host add-on publish failed ($LASTEXITCODE); -NoWeb leaves it out" }
    $webCopied = 0
    foreach ($f in Get-ChildItem $webStage -File -Recurse) {
        $rel = $f.FullName.Substring($webStage.Length).TrimStart('\')
        if ($rel -like '*.pdb') { continue }
        $target = Join-Path $publishDir $rel
        if ($rel -like 'beagle-web.*' -or -not (Test-Path $target)) {
            New-Item -ItemType Directory -Force -Path (Split-Path $target -Parent) | Out-Null
            Copy-Item $f.FullName $target -Force
            $webCopied++
        }
    }
    Remove-Item -Recurse -Force $webStage
    Write-Host "    $webCopied file(s) added for the web host add-on" -ForegroundColor Gray
}

# --- bctl, beside the app --------------------------------------------------------------
# The local daemon runs from this directory and puts it on the PATH of every terminal it spawns
# (PtyEnvironment.AppendToolDirectory), so the tool is found with no PATH edit and no install step.
Write-Host "==> Building bctl (windows)" -ForegroundColor Cyan
Build-BctlAndShim -Goos 'windows' -Directory $publishDir -Exe '.exe'
Build-AgentShims -Goos 'windows' -Directory $publishDir -Exe '.exe'
# The local daemon's tmux shim (FakeTmuxEnvironment): the same binary under the name tmux.exe.
New-Item -ItemType Directory -Force -Path (Join-Path $publishDir 'tmux-shim') | Out-Null
Copy-Item -Force (Join-Path $publishDir 'bctl.exe') (Join-Path $publishDir 'tmux-shim\tmux.exe')
Copy-Item -Force (Join-Path $publishDir 'bctl.exe') (Join-Path $publishDir 'program-ask.exe')
Copy-AgentPlugin -Destination $publishDir
Copy-Notice -Destination $publishDir
if ($buildCommit) { [System.IO.File]::WriteAllText((Join-Path $publishDir 'build-commit'), "$buildCommit`n") }

# --- package verification ----------------------------------------------------------
# Delegated to scripts/verify-package.ps1 so the "is this shippable" rules live in one
# place and can be run (and tested) against any package directory independently.
Write-Host "==> Verifying package" -ForegroundColor Cyan
& (Join-Path $PSScriptRoot 'verify-package.ps1') -Path $publishDir -Rid $rid -ExpectSelfContained -ExpectPrecompiled:$precompiled -PayloadPrecompiled $payloadPrecompiled
if ($LASTEXITCODE -ne 0) { throw "Package verification failed — refusing to ship a broken build." }

$size = '{0:N0} MB' -f ((Get-ChildItem $publishDir -Recurse -File | Measure-Object Length -Sum).Sum / 1MB)
Write-Host "Published  $publishDir ($size)" -ForegroundColor Green
