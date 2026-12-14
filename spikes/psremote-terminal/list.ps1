param($Cred='user') . $PSScriptRoot\lib.ps1; $i=[Remote]::Info($Target,5985,'Microsoft.PowerShell',(Cred $Cred),0,''); "$(Get-Date -f HH:mm:ss) " + [Remote]::Listing($i)
