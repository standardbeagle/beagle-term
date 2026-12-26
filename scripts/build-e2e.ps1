# Build what the Playwright E2E suite runs, and nothing else.
#
#   tman build-e2e                       # what BEAGLE_E2E_SPECS selects (unset: the whole suite)
#   pwsh scripts/build-e2e.ps1 -Frontend always|never|auto
#
# `tman build` builds BeagleTerm.sln: the test project, the SDK and a production frontend bundle
# included. E2E needs none of those for almost every spec. What it runs is:
#   * the backend (src/BeagleTerm), which run-e2e.ps1 starts with `dotnet run`. Its build also
#     builds the local SessionServer, the PtyHost beside it, and publishes the linux-x64 SC/FD
#     payloads the WSL/SSH specs deploy (BeagleTerm.csproj: BuildLocalSessionServer,
#     PublishSessionServer);
#   * for the specs that start the optional web host add-on themselves and serve the production
#     frontend bundle through it (they name `BeagleTerm/wwwroot`: web-pairing, mobile-held-consent, phone-localhost-pages),
#     src/BeagleTerm.Web, which references the backend so one build covers both, and the bundle in
#     src/BeagleTerm/wwwroot. Every other spec runs against Vite's dev server and no web host.
#     -Frontend auto builds them when the selected specs include such a spec; matching on the spec's
#     text means a new one is covered by default.
#
# Measured on the Windows E2E boxes (dev-setup bt-e2e journals, 2026-12-07..12): the solution build
# was 41% of box time, a median 4.7 min of a 9.5 min targeted run.
#
# The build runs SkipFrontend=true whenever the bundle is not needed, which is the same set of
# outputs `start-backend.ps1` builds and runs (-p:SkipFrontend=true), so run-e2e.ps1 can start
# this build as it is (BEAGLE_E2E_PREBUILT=1: no build on the first backend start).
#
# A build this script already made is not made again. 70 of 245 box runs that week ran a commit a
# box had already run. After a successful build it writes src/BeagleTerm/obj/build-e2e.stamp.json:
# the commit, the scope (backend, or backend + web host + bundle), the SDK, and every output file
# with its size and write time, plus a SHA-256 of each assembly this repository builds. The next
# call skips the build only when ALL of these hold, and says which one failed otherwise:
#   * the build's INPUTS at HEAD are the stamped ones, and the tree is clean (`git status --porcelain`,
#     untracked files included). The inputs are every tracked path except the ones no build reads (tests,
#     scripts, CI, agent docs; and for a backend-only build the frontend, but for the one file the backend
#     embeds): a commit that changed only those reuses the build. A path not on that list counts, so a new
#     input can only cost a build, never serve a stale one;
#   * the stamped scope covers this one (a backend-only build does not serve a web-pairing run);
#   * `dotnet --version` is the stamped SDK;
#   * every recorded output is still there with the same size and write time, none is missing, and
#     every hashed assembly hashes the same: nothing has rebuilt, deleted or replaced them since.
# The stamp is deleted before any build starts, so a failed or killed build never leaves one.
# -Force builds regardless.

param(
    # The web host and the production frontend bundle: auto = when a selected spec reads them.
    [ValidateSet('auto', 'always', 'never')][string]$Frontend = 'auto',
    [switch]$Force
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'fleet-cores.ps1')   # Get-FleetMsBuildArgs: -m:N under a fleet booking, else nothing
Set-Location $repo

# The spec files this build is for: BEAGLE_E2E_SPECS's patterns (run-e2e.ps1 reads the same
# variable the same way), else all of them.
function Get-SelectedSpecs {
    $all = @(Get-ChildItem (Join-Path $repo 'tests/playwright/tests') -Filter '*.spec.ts' | Sort-Object Name)
    if (-not $env:BEAGLE_E2E_SPECS) { return $all }
    $patterns = @($env:BEAGLE_E2E_SPECS -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    @($all | Where-Object { $name = $_.Name; @($patterns | Where-Object { $name -like $_ -or $name -like "$_.spec.ts" }).Count -gt 0 })
}

$bundle = switch ($Frontend) {
    'always' { $true }
    'never' { $false }
    default {
        $readers = @(Get-SelectedSpecs | Where-Object { (Get-Content $_.FullName -Raw) -match 'BeagleTerm/wwwroot' })
        if ($readers) { Write-Host "[build-e2e] web host + production frontend bundle: $(($readers | ForEach-Object Name) -join ', ') read them" }
        [bool]$readers
    }
}

$scope = if ($bundle) { 'web' } else { 'backend' }
$stampPath = Join-Path $repo 'src/BeagleTerm/obj/build-e2e.stamp.json'
$outputDirs = @('src/BeagleTerm/bin/Debug/net10.0', 'src/BeagleTerm.SessionServer/bin/Debug/net10.0')
if ($bundle) { $outputDirs += 'src/BeagleTerm.Web/bin/Debug/net10.0', 'src/BeagleTerm/wwwroot' }
# This repository's own assemblies, hashed: a size and a write time can survive a rewrite, a hash cannot.
$ownAssembly = '^(BeagleTerm(\.[A-Za-z]+)*|XTerm\.NET|beagle-web)\.dll$'

function Get-Outputs {
    foreach ($dir in $outputDirs) {
        $full = Join-Path $repo $dir
        if (-not (Test-Path $full)) { continue }
        foreach ($f in Get-ChildItem $full -Recurse -File) {
            [ordered]@{
                path = [IO.Path]::GetRelativePath($repo, $f.FullName) -replace '\\', '/'
                length = $f.Length; ticks = $f.LastWriteTimeUtc.Ticks
                sha256 = if ($f.Name -match $ownAssembly) { (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash } else { $null }
            }
        }
    }
}
# The build's inputs at HEAD, as one hash: `git ls-tree` of every top-level entry except what no build reads,
# with the frontend left out of a backend-only build (its sources are vite's; terminal-identity.json is embedded).
$notInputs = @('tests', 'scripts', '.github', '.claude', '.claude-plugin', 'site', 'examples', 'AGENTS.md', 'CLAUDE.md',
               'CONTRIBUTING.md', 'CODE_OF_CONDUCT.md', 'SECURITY.md', '.tman.kdl', '.agnt.kdl', '.lci.kdl', 'run.sh', 'run.ps1', 'start-beagle.sh')
function Get-InputKey([string]$Scope) {
    $top = @(& git ls-tree HEAD 2>$null | Where-Object { ($_ -split "`t", 2)[1] -notin $notInputs })
    $srcRows = @()
    if ($Scope -ne 'web') {
        $top = @($top | Where-Object { ($_ -split "`t", 2)[1] -ne 'src' })
        $srcRows = @(& git ls-tree HEAD src/ 2>$null | Where-Object { ($_ -split "`t", 2)[1] -ne 'src/BeagleTerm.Frontend' }) +
                   @(& git ls-tree HEAD src/BeagleTerm.Frontend/terminal-identity.json 2>$null)
    }
    $text = (@($top) + @($srcRows)) -join "`n"
    $sha = [Security.Cryptography.SHA256]::Create()
    try { -join ($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text)) | ForEach-Object { $_.ToString('x2') }) } finally { $sha.Dispose() }
}
# Uncommitted changes the build could read: anything but the paths no build reads. The E2E box keeps a
# marker (.e2e-agent-owned) at the root of its checkout, and counting it made every box build "dirty",
# so no stamp was ever written there. A frontend change still counts for every scope (conservative).
function Get-DirtyInputs {
    @(& git status --porcelain --untracked-files=all 2>$null | ForEach-Object {
        $path = ($_.Substring(3) -split ' -> ')[-1].Trim('"')
        $top = ($path -split '/', 2)[0]
        if ($top -notin $notInputs -and $path -ne '.e2e-agent-owned') { $path }
    })
}
function Get-Sdk { ((& dotnet --version 2>$null) | Select-Object -First 1) }

# Why the stamp does not cover this build, or $null when it does.
function Test-Stamp {
    if ($Force) { return '-Force' }
    if (-not (Test-Path $stampPath)) { return 'no stamp' }
    try { $stamp = Get-Content $stampPath -Raw | ConvertFrom-Json } catch { return 'unreadable stamp' }
    $head = (& git rev-parse HEAD 2>$null)
    # Keyed on the inputs of the stamped scope: a web build serves a backend run only if the web inputs match.
    if (-not $stamp.inputs -or $stamp.inputs -ne (Get-InputKey $stamp.scope)) {
        return "the build's inputs changed since $("$($stamp.commit)".Substring(0, [Math]::Min(8, "$($stamp.commit)".Length))) (HEAD is $("$head".Substring(0, 8)))"
    }
    $dirty = @(Get-DirtyInputs)
    if ($dirty) { return "uncommitted changes to the build's inputs ($($dirty.Count): $($dirty[0])$(if ($dirty.Count -gt 1) { ', ...' }))" }
    if ($stamp.scope -ne 'web' -and $scope -eq 'web') { return "stamp scope is $($stamp.scope); this run needs the web host and bundle" }
    if ($stamp.sdk -ne (Get-Sdk)) { return "SDK $(Get-Sdk), stamp was built with $($stamp.sdk)" }
    $now = @{}
    foreach ($o in Get-Outputs) { $now[$o.path] = $o }
    foreach ($o in @($stamp.outputs)) {
        $n = $now[$o.path]
        if (-not $n) { return "output missing: $($o.path)" }
        if ($n.length -ne $o.length -or $n.ticks -ne $o.ticks) { return "output changed since the build: $($o.path)" }
        if ($o.sha256 -and $n.sha256 -ne $o.sha256) { return "output hash differs: $($o.path)" }
    }
    if (@($stamp.outputs).Count -eq 0) { return 'stamp records no outputs' }
    return $null
}

$why = Test-Stamp
if (-not $why) {
    $stamp = Get-Content $stampPath -Raw | ConvertFrom-Json
    Write-Host "[build-e2e] up to date: inputs as built at $($stamp.commit.Substring(0, 8)) ($($stamp.scope)) built $($stamp.builtAt); $(@($stamp.outputs).Count) outputs verified, $(@($stamp.outputs | Where-Object sha256).Count) by hash. Not building."
    exit 0
}
Write-Host "[build-e2e] building: $why"
Remove-Item $stampPath -Force -ErrorAction SilentlyContinue

$started = Get-Date
$buildArgs = if ($bundle) { @('build', 'src/BeagleTerm.Web/BeagleTerm.Web.csproj', '--nologo') }
             else { @('build', 'src/BeagleTerm/BeagleTerm.csproj', '--nologo', '-p:SkipFrontend=true') }
# The session server is built by BeagleTerm.csproj's MSBuild tasks (BuildLocalSessionServer, PublishSessionServer),
# not by a ProjectReference, so building the app never restores it: a fresh checkout failed with NETSDK1004
# (no project.assets.json) where a solution build had always restored it first. Its RuntimeIdentifiers cover
# every payload RID, so this plain restore is what the publishes need too. A no-op when nothing changed.
Write-Host "[build-e2e] dotnet restore src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj"
& dotnet restore src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj --nologo -v:q
$code = $LASTEXITCODE
if ($code -eq 0) {
    Write-Host "[build-e2e] dotnet $($buildArgs -join ' ')"
    & dotnet @buildArgs @(Get-FleetMsBuildArgs)
    $code = $LASTEXITCODE
}
# Stamped only on success, and only when no input is uncommitted: such a build matches no commit.
if ($code -eq 0 -and -not @(Get-DirtyInputs)) {
    $outputs = @(Get-Outputs)
    New-Item -ItemType Directory -Force -Path (Split-Path $stampPath) | Out-Null
    [ordered]@{ commit = (& git rev-parse HEAD); inputs = (Get-InputKey $scope); scope = $scope; sdk = (Get-Sdk); builtAt = (Get-Date).ToString('o')
                buildSeconds = [math]::Round(((Get-Date) - $started).TotalSeconds, 1); outputs = $outputs } |
        ConvertTo-Json -Depth 4 -Compress | Set-Content -Path $stampPath -Encoding utf8
}
Write-Host ("[build-e2e] {0} in {1:n1} min" -f $(if ($code -eq 0) { 'built' } else { "FAILED (exit $code)" }), ((Get-Date) - $started).TotalMinutes)
exit $code
