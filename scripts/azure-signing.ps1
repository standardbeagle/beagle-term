# Prepare Authenticode signing with Azure Trusted Signing, and say whether it is available.
#
#   $sign = & scripts/azure-signing.ps1           # $null when the secrets are not set
#   & $sign.Sign 'path\to\file.exe'               # sign one file
#   $sign.Template                                # the same command for `vpk pack --signTemplate` ({{file}})
#
# Reads, from the `release` environment's secrets (docs/release/signing.md):
#   AZURE_TENANT_ID, AZURE_CLIENT_ID, AZURE_CLIENT_SECRET   an app registration with the
#                                                           "Trusted Signing Certificate Profile Signer" role
#   AZURE_SIGNING_ENDPOINT    e.g. https://eus.codesigning.azure.net (the account's region)
#   AZURE_SIGNING_ACCOUNT     the Trusted Signing account name
#   AZURE_SIGNING_PROFILE     the certificate profile name
#
# Fetches signtool (Microsoft.Windows.SDK.BuildTools) and the Trusted Signing dlib
# (Microsoft.Trusted.Signing.Client) from nuget.org into a temp directory, and writes the dlib's metadata
# file. The dlib authenticates with the three AZURE_* variables (EnvironmentCredential). Signatures carry an
# RFC 3161 timestamp from Microsoft's timestamp service, so they outlive the short-lived signing certificate.
$ErrorActionPreference = 'Stop'

$required = 'AZURE_TENANT_ID', 'AZURE_CLIENT_ID', 'AZURE_CLIENT_SECRET', 'AZURE_SIGNING_ENDPOINT', 'AZURE_SIGNING_ACCOUNT', 'AZURE_SIGNING_PROFILE'
$missing = @($required | Where-Object { -not [Environment]::GetEnvironmentVariable($_) })
if ($missing.Count -eq $required.Count) { return $null }
if ($missing.Count -gt 0) { throw "Azure Trusted Signing is half configured: $($missing -join ', ') not set (docs/release/signing.md)" }

$root = Join-Path ([IO.Path]::GetTempPath()) "beagle-signing-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $root | Out-Null

function Get-NuGetPackage([string]$Id) {
    $lower = $Id.ToLowerInvariant()
    $versions = (Invoke-RestMethod "https://api.nuget.org/v3-flatcontainer/$lower/index.json").versions |
        Where-Object { $_ -notmatch '-' }
    $v = $versions[-1]
    $dir = Join-Path $root "$lower.$v"
    $nupkg = "$dir.nupkg"
    Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/$lower/$v/$lower.$v.nupkg" -OutFile $nupkg
    Expand-Archive $nupkg -DestinationPath $dir
    Write-Host "  $Id $v"
    return $dir
}

Write-Host '==> Azure Trusted Signing'
$sdk = Get-NuGetPackage 'Microsoft.Windows.SDK.BuildTools'
$client = Get-NuGetPackage 'Microsoft.Trusted.Signing.Client'
$signtool = Get-ChildItem $sdk -Recurse -Filter signtool.exe | Where-Object { $_.FullName -match '\\x64\\' } | Select-Object -First 1
$dlib = Get-ChildItem $client -Recurse -Filter Azure.CodeSigning.Dlib.dll | Where-Object { $_.FullName -match '\\x64\\' } | Select-Object -First 1
if (-not $signtool) { throw 'signtool.exe (x64) not found in Microsoft.Windows.SDK.BuildTools' }
if (-not $dlib) { throw 'Azure.CodeSigning.Dlib.dll (x64) not found in Microsoft.Trusted.Signing.Client' }

$metadata = Join-Path $root 'metadata.json'
@{
    Endpoint               = $env:AZURE_SIGNING_ENDPOINT
    CodeSigningAccountName = $env:AZURE_SIGNING_ACCOUNT
    CertificateProfileName = $env:AZURE_SIGNING_PROFILE
    ExcludeCredentials     = @('ManagedIdentityCredential', 'WorkloadIdentityCredential', 'SharedTokenCacheCredential',
                               'VisualStudioCredential', 'VisualStudioCodeCredential', 'AzureCliCredential',
                               'AzurePowerShellCredential', 'AzureDeveloperCliCredential', 'InteractiveBrowserCredential')
} | ConvertTo-Json | Set-Content -Path $metadata -Encoding utf8

$st = $signtool.FullName; $dl = $dlib.FullName
$template = "`"$st`" sign /v /debug /fd SHA256 /tr http://timestamp.acs.microsoft.com /td SHA256 /dlib `"$dl`" /dmdf `"$metadata`" {{file}}"
$sign = {
    param([string[]]$Files)
    foreach ($f in $Files) {
        & $st sign /fd SHA256 /tr http://timestamp.acs.microsoft.com /td SHA256 /dlib $dl /dmdf $metadata $f
        if ($LASTEXITCODE -ne 0) { throw "signtool failed on $f ($LASTEXITCODE)" }
    }
}.GetNewClosure()

[pscustomobject]@{ Template = $template; Sign = $sign; SignTool = $st }
