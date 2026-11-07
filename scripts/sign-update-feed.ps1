# Sign a Velopack release feed so clients can prove it came from us.
#
#   pwsh scripts/sign-update-feed.ps1 -Feed releases/releases.win.json   # key from $env:BEAGLE_UPDATE_SIGNING_KEY
#
# Writes <feed>.sig (base64 ECDSA P-256 / SHA-256, IEEE P1363 r||s) beside the feed.
# The feed lists every package's SHA-256, so signing it covers the packages too.
param([Parameter(Mandatory)][string]$Feed, [string]$PrivateKeyPath)
$ErrorActionPreference = 'Stop'
$b64 = if ($PrivateKeyPath) { (Get-Content -Raw $PrivateKeyPath).Trim() } else { $env:BEAGLE_UPDATE_SIGNING_KEY }
if (-not $b64) { throw 'No signing key: set BEAGLE_UPDATE_SIGNING_KEY or pass -PrivateKeyPath.' }
$ec = [Security.Cryptography.ECDsa]::Create()
$read = 0
$ec.ImportPkcs8PrivateKey([Convert]::FromBase64String($b64.Trim()), [ref]$read)
$sig = $ec.SignData([IO.File]::ReadAllBytes((Resolve-Path $Feed)), [Security.Cryptography.HashAlgorithmName]::SHA256)
[IO.File]::WriteAllText("$Feed.sig", [Convert]::ToBase64String($sig))
Write-Host "signed $Feed -> $Feed.sig"
