# Sign the update feed of a finished, tested release set, and bring its SHA256SUMS up to date.
#
#   pwsh scripts/sign-release-set.ps1 -Dir releases -Channel beta-win    # key from $env:BEAGLE_UPDATE_SIGNING_KEY
#
# The builds sign the feed with a throwaway key, so they need no secret (release.yml). The `publish` job runs
# this after its approval, on the exact files the smoke test installed: it replaces releases.<channel>.json.sig,
# checks it against the key every installed copy trusts, and rewrites that one line of SHA256SUMS. Nothing else
# in the set changes. A key that is not the trusted one throws, so a feed no client accepts is never published.
#
# -PublicKey (SPKI, base64) replaces the trusted key for a rehearsal with a throwaway key.
param(
    [Parameter(Mandatory)][string]$Dir,
    [Parameter(Mandatory)][ValidateSet('win', 'beta-win')][string]$Channel,
    [string]$PrivateKeyPath,
    [string]$PublicKey
)
$ErrorActionPreference = 'Stop'

$Dir = (Resolve-Path $Dir).Path
$name = "releases.$Channel.json"
$feed = Join-Path $Dir $name
$sums = Join-Path $Dir 'SHA256SUMS'
foreach ($f in $feed, "$feed.sig", $sums) { if (-not (Test-Path $f)) { throw "the release set has no $(Split-Path $f -Leaf)" } }

if (-not $PublicKey) {
    $source = Get-Content -Raw (Join-Path $PSScriptRoot '../src/BeagleTerm/App/Updates/UpdateFeedVerifier.cs')
    $m = [regex]::Match($source, 'PublicKeySpkiBase64\s*=\s*"([A-Za-z0-9+/=]+)"')
    if (-not $m.Success) { throw 'UpdateTrust.PublicKeySpkiBase64 not found in UpdateFeedVerifier.cs' }
    $PublicKey = $m.Groups[1].Value
}

$sign = @{ Feed = $feed }
if ($PrivateKeyPath) { $sign.PrivateKeyPath = $PrivateKeyPath }
& "$PSScriptRoot/sign-update-feed.ps1" @sign

$ec = [Security.Cryptography.ECDsa]::Create()
$read = 0
$ec.ImportSubjectPublicKeyInfo([Convert]::FromBase64String($PublicKey), [ref]$read)
$sig = [Convert]::FromBase64String([IO.File]::ReadAllText("$feed.sig"))
if (-not $ec.VerifyData([IO.File]::ReadAllBytes($feed), $sig, [Security.Cryptography.HashAlgorithmName]::SHA256)) {
    throw "$name.sig does not verify with the key installed copies trust: the signing key is not its private half"
}

$hash = (Get-FileHash -Algorithm SHA256 "$feed.sig").Hash.ToLowerInvariant()
$replaced = 0
$lines = foreach ($line in [IO.File]::ReadAllLines($sums)) {
    if ($line -match '^[0-9a-f]{64} [ *](.+)$' -and $Matches[1] -ceq "$name.sig") { $replaced++; "$hash  $name.sig" } else { $line }
}
if ($replaced -ne 1) { throw "SHA256SUMS lists $name.sig $replaced times, expected once" }
[IO.File]::WriteAllText($sums, (($lines -join "`n") + "`n"))
Write-Host "$name.sig verifies with the trusted key; SHA256SUMS updated"
