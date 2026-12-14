# One client process. start: new runspace+terminal; resume: find the runspace by id, pump from the saved offset.
param($Phase,$Tag,$Port=15985,$Config='Microsoft.PowerShell',$Run=10,$End='none',$Keys='',$Quiet=0,$Cred='admin')
. $PSScriptRoot\lib.ps1; $st="$S\$Tag.json"; $bin="$S\$Tag.bin"
function Say($m){ "[$(Get-Date -f HH:mm:ss.f)] $m" }
try {
 $info=[Remote]::Info('127.0.0.1',$Port,$Config,(Cred $Cred),0,'')
 if($Phase -eq 'start'){ $r=Connect-R -port $Port -hostn 127.0.0.1 -config $Config -cred $Cred; $r.Log=[IO.File]::Open($bin,'Create','Write','Read')
   [void]$r.RunRs("[void][BtTerm]::Start('t','powershell -NoProfile -ExecutionPolicy Bypass -File C:\s\ticker.ps1','C:\',120,30,32MB,`$false)") }
 else { $j=Get-Content $st | ConvertFrom-Json; $t0=Get-Date; if($Quiet){Say "no connect attempts for ${Quiet}s"; Start-Sleep $Quiet}; $r=[Remote]::new(); $r.Seq=$j.Seq; $r.Log=[IO.File]::Open($bin,'Append','Write','Read'); $r.Offset=$r.Log.Length
   while($true){ Say "server lists: $([Remote]::Listing($info))"; $rs=[Remote]::Find($info,[guid]$j.Id); if(-not $rs){ Say 'SESSION GONE'; return }
     try { $rs.Connect(); break } catch { Say "connect refused: $($_.Exception.InnerException.Message.Split("`n")[0])"; if(((Get-Date)-$t0).TotalSeconds -gt 420){return}; Start-Sleep 10 } }
   $r.Adopt($rs); Say "reconnected after $([int]((Get-Date)-$t0).TotalSeconds)s, resuming at offset $($r.Offset)" }
 $r.WatchState(); [void]$r.RunRs([Remote]::PumpScript,'t',$r.Offset,32768,'bt.t',262144); $r.AutoAck('t'); $r.AutoRepump('t')
 foreach($k in $Keys.ToCharArray()){ Say "key $k -> $($r.TrySend('t',++$r.Seq,$k,8000))"; Start-Sleep 1 }
 [pscustomobject]@{Id=$r.Rs.InstanceId;Seq=$r.Seq} | ConvertTo-Json | Set-Content $st
 $u=(Get-Date).AddSeconds($Run); $last=$r.Offset; while((Get-Date) -lt $u){ Start-Sleep 1; $r.Notes() }
 Say "offset $($r.Offset) (+$($r.Offset-$last)) $($r.RunRs("[BtTerm]::Get('t').Status()"))"
 switch($End){ 'crash' { Say 'killing this client process'; $r.Log.Flush(); [Diagnostics.Process]::GetCurrentProcess().Kill() }
  'disconnect' { $r.Leave('t'); Say "disconnected cleanly: $($r.Rs.RunspaceStateInfo.State)"; [Environment]::Exit(0) }
  'verify' { & $S\verify.ps1 $r; $r.Dispose() } }
} catch { $_ | Out-String; $_.ScriptStackTrace }
