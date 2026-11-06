# Generate the ECDSA P-256 key pair that signs the update feed.
#
#   pwsh scripts/new-update-key.ps1 -PrivateKeyPath ~/.beagle-release/update-signing.key
#
# The PRIVATE key is written to -PrivateKeyPath (PKCS#8, base64) and never printed: store its
# contents as the BEAGLE_UPDATE_SIGNING_KEY secret of the release workflow and keep one offline
# backup. The PUBLIC key (SPKI, base64) is printed; it belongs in UpdateTrust.PublicKeySpkiBase64.
# Losing the private key means installed copies can never accept another update, so back it up.
param([Parameter(Mandatory)][string]$PrivateKeyPath, [switch]$Force)
$ErrorActionPreference = 'Stop'
$PrivateKeyPath = [IO.Path]::GetFullPath($PrivateKeyPath.Replace('~', $env:USERPROFILE))
if ((Test-Path $PrivateKeyPath) -and -not $Force) { throw "$PrivateKeyPath exists; pass -Force to replace it (installed copies trust the OLD public key)." }
$ec = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve]::CreateFromFriendlyName('nistP256'))
New-Item -ItemType Directory -Force (Split-Path $PrivateKeyPath) | Out-Null
[IO.File]::WriteAllText($PrivateKeyPath, [Convert]::ToBase64String($ec.ExportPkcs8PrivateKey()))
Write-Host "private key written to $PrivateKeyPath"
Write-Host "public key (SPKI base64):"
Write-Output ([Convert]::ToBase64String($ec.ExportSubjectPublicKeyInfo()))
