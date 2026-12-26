<#
.SYNOPSIS
    Turns a THROWAWAY Windows CI machine into a WinRM target for the psremote:// WSMan tests
    (tests/BeagleTerm.Tests/Integration/PsRemoteWsmanIntegrationTests.cs).

.DESCRIPTION
    Run only on a disposable runner (the hosted windows-latest VM of the wsman-remoting job). It
    changes machine-wide WinRM configuration, which on a developer's or a shared machine is theirs:
      1. Enable-PSRemoting (the WinRM service, the HTTP listener on 5985, the default endpoints), in Windows PowerShell and in
         PowerShell 7.
      2. A JEA-style restricted endpoint, BeagleTerm.Jea: RestrictedRemoteServer (NoLanguage) with
         only Get-Date added to what that session type exposes.
      3. An HTTPS listener on 5986 with a self-signed certificate for "localhost", which no trusted
         authority issued: the tests prove it is refused by default and accepted only with skipca.

    Run it with Windows PowerShell (powershell.exe): the endpoints it registers are the ones a
    plain Enter-PSSession reaches.
#>
[CmdletBinding()]
param(
    [string]$JeaEndpoint = 'BeagleTerm.Jea'
)

$ErrorActionPreference = 'Stop'

if (-not $env:CI -and -not $env:GITHUB_ACTIONS) {
    throw 'setup-wsman-loopback.ps1 changes machine-wide WinRM configuration; it runs on CI runners only.'
}

Write-Host '== Enable-PSRemoting'
Enable-PSRemoting -Force -SkipNetworkProfileCheck | Out-Null
# PowerShell 7 registers its own endpoint, PowerShell.7, and leaves the stock one alone.
pwsh -NoProfile -Command 'Enable-PSRemoting -Force -SkipNetworkProfileCheck -WarningAction SilentlyContinue | Out-Null'
if ($LASTEXITCODE -ne 0) { throw 'PowerShell 7 could not register its endpoint' }
Set-Service WinRM -StartupType Automatic
Start-Service WinRM

Write-Host "== Restricted endpoint $JeaEndpoint"
$pssc = Join-Path $env:RUNNER_TEMP "$JeaEndpoint.pssc"
New-PSSessionConfigurationFile -Path $pssc -SessionType RestrictedRemoteServer -VisibleCmdlets 'Get-Date'
if (Get-PSSessionConfiguration -Name $JeaEndpoint -ErrorAction SilentlyContinue) {
    Unregister-PSSessionConfiguration -Name $JeaEndpoint -Force -NoServiceRestart
}
Register-PSSessionConfiguration -Name $JeaEndpoint -Path $pssc -Force -NoServiceRestart | Out-Null

Write-Host '== Endpoint BeagleTerm.OneHour (keeps a disconnected session for an hour at most)'
if (Get-PSSessionConfiguration -Name BeagleTerm.OneHour -ErrorAction SilentlyContinue) {
    Unregister-PSSessionConfiguration -Name BeagleTerm.OneHour -Force -NoServiceRestart
}
Register-PSSessionConfiguration -Name BeagleTerm.OneHour -Force -NoServiceRestart `
    -TransportOption (New-PSTransportOption -IdleTimeoutSec 1200 -MaxIdleTimeoutSec 3600) | Out-Null

Write-Host '== HTTPS listener (self-signed, untrusted)'
$cert = New-SelfSignedCertificate -DnsName 'localhost' -CertStoreLocation 'Cert:\LocalMachine\My' -NotAfter (Get-Date).AddDays(2)
Get-ChildItem WSMan:\localhost\Listener |
    Where-Object { $_.Keys -contains 'Transport=HTTPS' } |
    Remove-Item -Recurse -Force
New-Item -Path WSMan:\localhost\Listener -Transport HTTPS -Address * -CertificateThumbPrint $cert.Thumbprint -Force | Out-Null

Restart-Service WinRM

Write-Host '== Check'
winrm enumerate winrm/config/listener
Get-PSSessionConfiguration | Select-Object Name, Permission | Format-Table -AutoSize
$probe = Invoke-Command -ComputerName localhost -ScriptBlock { $env:COMPUTERNAME }
Write-Host "loopback WinRM answered as $probe"
