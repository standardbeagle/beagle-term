# Opens several sessions (24 h idle), disconnects each, and records how to find them. Then -Check connects to each.
param($Check='',$Cred='user',$Idle=86400000) . $PSScriptRoot\lib.ps1; $f="$S\surv.json"; $info=[Remote]::Info($Target,5985,'Microsoft.PowerShell',(Cred $Cred),$Idle,'')
if(-not $Check){ $out=@(); foreach($k in 'plain','quiet-pump','busy-pump','busy-nopump','busy-windowed4k'){ $r=[Remote]::new(); $r.OpenRunspace($info.Copy()); $hp=$r.RunRs('$PID')[0]
  if($k -ne 'plain'){ [void]$r.RunRs((Get-Content -Raw $S\boot.ps1),(Get-Content -Raw $S\BtTerm.cs)); $cmd=if($k -match 'busy'){'ping -t 127.0.0.1'}else{'cmd.exe'}; [void]$r.RunRs("[void][BtTerm]::Start('t','$cmd','C:\',120,30,4MB,`$false)")
   if($k -ne 'busy-nopump'){ $w=if($k -match '4k'){2048}else{262144}; [void]$r.RunRs([Remote]::PumpScript,'t',0,32768,'bt.t',$w) } }
  Start-Sleep 2; $r.Rs.Disconnect(); "$k host=$hp id=$($r.Rs.InstanceId.ToString('N').Substring(0,6)) $($r.Rs.RunspaceStateInfo.State) at $([DateTime]::UtcNow.ToString('HH:mm:ss'))Z"; $out+=[pscustomobject]@{k=$k;id=$r.Rs.InstanceId;host=$hp} }
 $out|ConvertTo-Json|Set-Content $f; [Environment]::Exit(0) }
"listing: $([Remote]::Listing($info))"
foreach($x in Get-Content $f|ConvertFrom-Json){ try{ $rs=[Remote]::Find($info,[guid]$x.id); if(-not $rs){"$($x.k) GONE";continue}; $rs.Connect(); $q=[Remote]::new(); $q.Adopt($rs); $s=if($x.k -eq 'plain'){$q.RunRs('"pid $PID"')}else{$q.RunRs("[BtTerm]::Get('t').Status() + ' err=' + [BtTerm]::Get('t').PumpError")}; "$($x.k) OK at $([DateTime]::UtcNow.ToString('HH:mm:ss'))Z $s got=$($q.Offset)"; $rs.Disconnect() }catch{"$($x.k) FAILED $($_.Exception.InnerException.Message)"} }
[Environment]::Exit(0)
