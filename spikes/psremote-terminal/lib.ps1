$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; $PSStyle.OutputRendering='PlainText'
$Target = if (Test-Path "$PSScriptRoot\target.txt") { (Get-Content "$PSScriptRoot\target.txt").Trim() } else { "127.0.0.1" } # one machine is enough: Proxy.cs makes the drops
$S=$PSScriptRoot
if(-not ('Remote' -as [type])){ Add-Type -Path $S\Client.cs,$S\Holder.cs }
function Cred($n='admin'){ if(Test-Path "$S\$n.pw"){ [pscredential]::new("spike",(ConvertTo-SecureString (Get-Content -Raw "$S\$n.pw") -AsPlainText -Force)) } else { Import-Clixml "$S\$n.clixml" } } # .pw: setup.ps1, throwaway VM only
function Connect-T($port=5985,$hostn=$Target,$config='Microsoft.PowerShell',$cred='admin',$idle=0,$buf=''){ $r=[Remote]::new(); $r.Open([Remote]::Info($hostn,$port,$config,(Cred $cred),$idle,$buf)); [void]$r.Run((Get-Content -Raw $S\boot.ps1),(Get-Content -Raw $S\BtTerm.cs)); $r }
function Start-Proxy($delay,$port=15985){ $f="$S\proxy$port.txt"; $p=Start-Process pwsh -PassThru -WindowStyle Hidden -ArgumentList "-NoProfile","-Command","Add-Type -TypeDefinition (Get-Content -Raw $S\Proxy.cs); [Proxy]::Run($port,'$Target',5985,$delay,'$f')"; for($i=0;$i -lt 60 -and -not (Get-NetTCPConnection -LocalPort $port -State Listen -ea 0);$i++){Start-Sleep -m 500}; $p }
function Connect-R($port=5985,$hostn=$Target,$config='Microsoft.PowerShell',$cred='admin',$idle=0,$buf=''){ $r=[Remote]::new(); $r.OpenRunspace([Remote]::Info($hostn,$port,$config,(Cred $cred),$idle,$buf)); [void]$r.RunRs((Get-Content -Raw $S\boot.ps1),(Get-Content -Raw $S\BtTerm.cs)); $r }
