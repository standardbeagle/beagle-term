# Prepare Authenticode signing with Microsoft Artifact Signing, and say whether it is available.
#
#   $sign = & scripts/azure-signing.ps1           # $null when it is not set up
#   & $sign.Sign 'path\to\file.exe'               # sign one file
#   $sign.Template                                # the same command for `vpk pack --signTemplate` ({{file}})
#
# Reads, from the `release` environment's variables (docs/release/signing.md; none of them is a secret):
#   AZURE_TENANT_ID, AZURE_CLIENT_ID   an app registration with the "Artifact Signing Certificate Profile Signer"
#                                      role and a federated credential for this repository's `release` environment
#   AZURE_SIGNING_ENDPOINT    e.g. https://eus.codesigning.azure.net (the account's region)
#   AZURE_SIGNING_ACCOUNT     the Artifact Signing account name
#   AZURE_SIGNING_PROFILE     the certificate profile name
#
# Fetches signtool (Microsoft.Windows.SDK.BuildTools) and the Artifact Signing dlib
# (Microsoft.ArtifactSigning.Client) from nuget.org into a temp directory, and writes the dlib's metadata
# file. Signatures carry an RFC 3161 timestamp from Microsoft's timestamp service, so they outlive the
# short-lived signing certificate.
#
# There is no stored secret. In GitHub Actions the job (permission `id-token: write`) asks GitHub for a token that
# names this repository and environment, and Azure trades it for access (WorkloadIdentityCredential). GitHub's token
# lives for minutes and every signtool process signs in anew, while a release signs for much longer: a thread of the
# calling process rewrites the token file every two minutes and ends with that process. Outside GitHub Actions the
# dlib signs in as whoever ran `az login` (AzureCliCredential).
$ErrorActionPreference = 'Stop'

$required = 'AZURE_TENANT_ID', 'AZURE_CLIENT_ID', 'AZURE_SIGNING_ENDPOINT', 'AZURE_SIGNING_ACCOUNT', 'AZURE_SIGNING_PROFILE'
$missing = @($required | Where-Object { -not [Environment]::GetEnvironmentVariable($_) })
if ($missing.Count -eq $required.Count) { return $null }
if ($missing.Count -gt 0) { throw "Artifact Signing is half configured: $($missing -join ', ') not set (docs/release/signing.md)" }
$inActions = $env:GITHUB_ACTIONS -eq 'true'
if ($inActions -and -not $env:ACTIONS_ID_TOKEN_REQUEST_URL) {
    throw 'Artifact Signing needs a GitHub sign-in token: give the job `permissions: id-token: write` (docs/release/signing.md)'
}

$root = Join-Path ([IO.Path]::GetTempPath()) "beagle-signing-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $root | Out-Null

function Get-NuGetPackage([string]$Id) {
    $lower = $Id.ToLowerInvariant()
    $versions = @((Invoke-RestMethod "https://api.nuget.org/v3-flatcontainer/$lower/index.json").versions |
        Where-Object { $_ -notmatch '-' })
    if ($versions.Count -eq 0) { throw "nuget.org lists no stable version of $Id" }
    $v = $versions[-1]
    $dir = Join-Path $root "$lower.$v"
    $nupkg = "$dir.nupkg"
    Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/$lower/$v/$lower.$v.nupkg" -OutFile $nupkg
    Expand-Archive $nupkg -DestinationPath $dir
    Write-Host "  $Id $v"
    return $dir
}

Write-Host '==> Artifact Signing'
$sdk = Get-NuGetPackage 'Microsoft.Windows.SDK.BuildTools'
$client = Get-NuGetPackage 'Microsoft.ArtifactSigning.Client'
$signtool = Get-ChildItem $sdk -Recurse -Filter signtool.exe | Where-Object { $_.FullName -match '\\x64\\' } | Select-Object -First 1
$dlib = Get-ChildItem $client -Recurse -Filter Azure.CodeSigning.Dlib.dll | Where-Object { $_.FullName -match '\\x64\\' } | Select-Object -First 1
if (-not $signtool) { throw 'signtool.exe (x64) not found in Microsoft.Windows.SDK.BuildTools' }
if (-not $dlib) { throw 'Azure.CodeSigning.Dlib.dll (x64) not found in Microsoft.ArtifactSigning.Client' }

if ($inActions) {
    $tokenFile = Join-Path $root 'github-token.jwt'
    # Written beside the file and moved over it, so a signtool that reads now sees a whole token.
    $writeToken = {
        param($File, $Url, $Bearer)
        $answer = Invoke-RestMethod "$Url&audience=api%3A%2F%2FAzureADTokenExchange" -Headers @{ Authorization = "Bearer $Bearer" } `
            -TimeoutSec 30 -MaximumRetryCount 3 -RetryIntervalSec 2
        if (-not $answer.value) { throw 'GitHub answered without a sign-in token' }
        [IO.File]::WriteAllText("$File.new", $answer.value)
        [IO.File]::Move("$File.new", $File, $true)
    }
    & $writeToken $tokenFile $env:ACTIONS_ID_TOKEN_REQUEST_URL $env:ACTIONS_ID_TOKEN_REQUEST_TOKEN
    $env:AZURE_FEDERATED_TOKEN_FILE = $tokenFile
    Start-ThreadJob -Name 'artifact-signing-token' -StreamingHost $Host -ArgumentList $tokenFile, $env:ACTIONS_ID_TOKEN_REQUEST_URL, $env:ACTIONS_ID_TOKEN_REQUEST_TOKEN, "$writeToken" -ScriptBlock {
        param($File, $Url, $Bearer, $Write)
        $write = [scriptblock]::Create($Write)
        $wait = 120
        while ($true) {
            Start-Sleep -Seconds $wait
            # A failed renewal (GitHub away, or the file open in a signtool) is tried again soon and said in the job's
            # log: if it stays that way, the old token runs out and signtool fails with Azure's own message.
            try { & $write $File $Url $Bearer; $wait = 120 }
            catch { $wait = 10; Write-Host "::warning::GitHub's sign-in token was not renewed, trying again: $($_.Exception.Message)" }
        }
    } | Out-Null
}

$credential = if ($inActions) { 'WorkloadIdentityCredential' } else { 'AzureCliCredential' }
$metadata = Join-Path $root 'metadata.json'
@{
    Endpoint               = $env:AZURE_SIGNING_ENDPOINT
    CodeSigningAccountName = $env:AZURE_SIGNING_ACCOUNT
    CertificateProfileName = $env:AZURE_SIGNING_PROFILE
    ExcludeCredentials     = @(@('EnvironmentCredential', 'ManagedIdentityCredential', 'WorkloadIdentityCredential', 'SharedTokenCacheCredential',
                               'VisualStudioCredential', 'VisualStudioCodeCredential', 'AzureCliCredential',
                               'AzurePowerShellCredential', 'AzureDeveloperCliCredential', 'InteractiveBrowserCredential') |
                              Where-Object { $_ -ne $credential })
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
