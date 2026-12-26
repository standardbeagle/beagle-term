# One connection through a link fault longer than 90 s, with the client-side settings in -Set ("Name=value,Name=value").
# gate.ps1 breaks the link once every client has said "ready", and writes <group>.back when the link works again.
param($Tag,$Group,$Port,$Set='') . $PSScriptRoot\lib.ps1; $bin="$S\$Tag.bin"
function Say($m){ "[$(Get-Date -f HH:mm:ss.f)] $m" }
function Pump($r){ $r.WatchState(); [void]$r.RunRs([Remote]::PumpScript,'t',$r.Offset,32768,'bt.t',262144); $r.AutoAck('t'); $r.AutoRepump('t') }
try { $info=[Remote]::Info('127.0.0.1',$Port,'Microsoft.PowerShell',(Cred),0,'')
 foreach($x in $Set.Split(',',[StringSplitOptions]::RemoveEmptyEntries)){ $n,$v=$x.Split('='); $info.$n=[int]$v }
 Say "OperationTimeout=$($info.OperationTimeout) CancelTimeout=$($info.CancelTimeout) IdleTimeout=$($info.IdleTimeout) MaxConnectionRetryCount=$($info.MaxConnectionRetryCount)"
 $r=[Remote]::new(); $r.OpenRunspace($info); [void]$r.RunRs((Get-Content -Raw $S\boot.ps1),(Get-Content -Raw $S\BtTerm.cs)); $r.Log=[IO.File]::Open($bin,'Create','Write','ReadWrite')
 [void]$r.RunRs("[void][BtTerm]::Start('t','powershell -NoProfile -ExecutionPolicy Bypass -File C:\s\ticker.ps1','C:\',120,30,32MB,`$false)"); Pump $r
 foreach($k in 'a','b','c'){ Say "key $k -> $([Holder]::Key($r,'t',$k))" }; $id=$r.Rs.InstanceId; 'ready' | Set-Content "$S\$Tag.ready"
 $until=(Get-Date).AddMinutes(15); while(-not (Test-Path "$S\$Group.back") -and (Get-Date) -lt $until){ Start-Sleep 1; $r.Notes() }
 $t0=Get-Date; Say "link is back; runspace $($r.Rs.RunspaceStateInfo.State), offset $($r.Offset)"; for($i=0;$i -lt 30;$i++){ Start-Sleep 1; $r.Notes() }; Say "30 s later: runspace $($r.Rs.RunspaceStateInfo.State), offset $($r.Offset)"
 if($r.Rs.RunspaceStateInfo.State -ne 'Opened'){
  $r.Log.Dispose(); $r.Log=$null; $q=[Remote]::new(); $q.Seq=$r.Seq; $q.Log=[IO.File]::Open($bin,'Append','Write','ReadWrite'); $q.Offset=$q.Log.Length; $r=$q
  while($true){ Say "server lists: $([Remote]::Listing($info))"; $rs=[Remote]::Find($info,$id); if(-not $rs){ Say 'RESULT session gone on the target'; [Environment]::Exit(0) }
   try { $rs.Connect(); break } catch { Say "connect refused: $("$($_.Exception.InnerException.Message)".Split("`n")[0])"; if(((Get-Date)-$t0).TotalSeconds -gt 300){ Say 'RESULT refused for 300 s'; [Environment]::Exit(0) }; Start-Sleep 10 } }
  $r.Adopt($rs); Pump $r; Say "RESULT a new connection took the session over, $([int]((Get-Date)-$t0).TotalSeconds)s after the link came back" } else { Say 'RESULT the same connection went on' }
 foreach($k in 'd','e','f'){ Say "key $k -> $([Holder]::Key($r,'t',$k))" }; & $S\verify.ps1 $r; $r.Notes()
} catch { Say "RESULT failed: $($_ | Out-String)"; $_.ScriptStackTrace }
[Environment]::Exit(0)
