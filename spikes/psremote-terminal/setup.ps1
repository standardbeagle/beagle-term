# ONLY on a throwaway VM: a local administrator with a random password that never leaves the VM, and trust for loopback.
$ErrorActionPreference='Stop'; $pw='aA1'+[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(5)).ToLower()
net user spike $pw /add | Out-Null; if($LASTEXITCODE){ throw 'net user failed' }; net localgroup Administrators spike /add | Out-Null; if($LASTEXITCODE){ throw 'net localgroup failed' }
$pw | Set-Content -NoNewline "$PSScriptRoot\admin.pw"; Set-Item WSMan:\localhost\Client\TrustedHosts -Value '127.0.0.1' -Force
. $PSScriptRoot\lib.ps1; $r=Connect-R; "setup: $($r.RunRs('"$env:USERNAME on PowerShell $($PSVersionTable.PSVersion)"'))"; $r.Dispose()
