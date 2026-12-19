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

# Authenticode: Azure Trusted Signing when the release environment provides it (docs/release/signing.md).
# vpk signs every binary of the package and the Setup.exe/Update.exe it writes through the template.
$signing = & "$PSScriptRoot\azure-signing.ps1"
$signArgs = @()
if ($signing) {
    $signArgs = @('--signTemplate', $signing.Template)
} else {
    $msg = 'UNSIGNED Windows build: the Azure Trusted Signing secrets are not set, so SmartScreen will warn on install (docs/release/signing.md)'
    if ($env:GITHUB_ACTIONS) { "::warning title=Windows signing::$msg" }
    Write-Warning $msg
}

dotnet tool restore | Out-Null
dotnet vpk pack `
    --packId BeagleTerm --packTitle BeagleTerm --packAuthors 'Standard Beagle' `
    --packVersion $Version --packDir $packDir --mainExe BeagleTerm.exe `
    --icon (Join-Path $repo 'src\BeagleTerm\beagle-term.ico') `
    --channel $Channel --delta None --outputDir $out `
    --framework net10.0-x64-runtime @signArgs
if ($LASTEXITCODE -ne 0) { throw "vpk pack failed ($LASTEXITCODE)" }

if ($signing) {
    # Signed means every shipped executable is: a template that silently skipped files would ship a mix.
    $setup = Get-ChildItem $out -Filter '*-Setup.exe' | Select-Object -First 1
    # The package the updater installs, as shipped (vpk signs a staging copy, not $packDir).
    $nupkg = Get-ChildItem $out -Filter '*-full.nupkg' | Select-Object -First 1
    $inside = Join-Path ([IO.Path]::GetTempPath()) "beagle-nupkg-$([guid]::NewGuid().ToString('N'))"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($nupkg.FullName, $inside)
    $check = @($setup.FullName) + @(Get-ChildItem $inside -Recurse -Include 'BeagleTerm.exe', 'BeagleTerm.SessionServer.exe', 'bctl.exe', 'beaglectl.exe', 'beagle-web.exe' | ForEach-Object FullName)
    if ($check.Count -lt 5) { throw "expected Setup.exe and four executables in $($nupkg.Name), found $($check.Count - 1)" }
    foreach ($f in $check) {
        $sig = Get-AuthenticodeSignature $f
        if ($sig.Status -ne 'Valid') { throw "$f is not validly signed after vpk pack ($($sig.Status))" }
    }
    Write-Host "Authenticode: $($check.Count) checked executables signed by $((Get-AuthenticodeSignature $setup.FullName).SignerCertificate.Subject)"
    Remove-Item -Recurse -Force $inside
}

$feed = Join-Path $out "releases.$Channel.json"
if (-not (Test-Path $feed)) { throw "vpk did not write $feed" }
$feedArgs = @{ Feed = $feed }
if ($PrivateKeyPath) { $feedArgs.PrivateKeyPath = $PrivateKeyPath }
& "$PSScriptRoot\sign-update-feed.ps1" @feedArgs
Get-ChildItem $out | Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,1)}}
