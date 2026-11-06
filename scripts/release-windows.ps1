# Build a signed, installable Windows release into releases/.
#
#   pwsh scripts/release-windows.ps1 -Version 1.2.0 [-Channel win|beta-win] [-PrivateKeyPath <file>]
#
# Produces, ready to upload as ONE GitHub release (the updater reads the "latest" release):
#   BeagleTerm-win-Setup.exe        first install (per-user, no admin)
#   BeagleTerm-<ver>-win-full.nupkg the package the updater downloads
#   releases.<channel>.json (+.sig) the feed, and its signature (scripts/sign-update-feed.ps1)
#
# Full packages only (no deltas): a delta chain needs every older release's assets in the same
# download location, and "latest" holds one release. Add deltas when package size hurts.
# The signing key comes from BEAGLE_UPDATE_SIGNING_KEY (CI secret) or -PrivateKeyPath.
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')][string]$Version,
    [string]$Channel = 'win',
    [string]$PrivateKeyPath,
    [switch]$SkipPublish
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
Set-Location $repo

if (-not $SkipPublish) {
    & "$PSScriptRoot\publish-windows.ps1" -Version $Version
    if ($LASTEXITCODE -ne 0) { throw "publish failed ($LASTEXITCODE)" }
}

$packDir = Join-Path $repo 'publish\win-x64'
$out = Join-Path $repo 'releases'
if (Test-Path $out) { Remove-Item -Recurse -Force $out }

dotnet tool restore | Out-Null
dotnet vpk pack `
    --packId BeagleTerm --packTitle BeagleTerm --packAuthors 'Standard Beagle' `
    --packVersion $Version --packDir $packDir --mainExe BeagleTerm.exe `
    --icon (Join-Path $repo 'src\BeagleTerm\beagle-term.ico') `
    --channel $Channel --delta None --outputDir $out `
    --framework net10.0-x64-runtime
if ($LASTEXITCODE -ne 0) { throw "vpk pack failed ($LASTEXITCODE)" }

$feed = Join-Path $out "releases.$Channel.json"
if (-not (Test-Path $feed)) { throw "vpk did not write $feed" }
$signArgs = @{ Feed = $feed }
if ($PrivateKeyPath) { $signArgs.PrivateKeyPath = $PrivateKeyPath }
& "$PSScriptRoot\sign-update-feed.ps1" @signArgs
Get-ChildItem $out | Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,1)}}
