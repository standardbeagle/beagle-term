# Opens a terminal whose program has a child and a grandchild, then leaves it in some way. The target-side watcher
# (watch.ps1) says when each process ends.
param($Case,$Idle=0,$Hold=0,$Cred='user',$Job='$false') . $PSScriptRoot\lib.ps1
try { $r=Connect-R -cred $Cred -idle $Idle; $info=$r.Rs.ConnectionInfo
 $o=$r.RunRs("`$t=[BtTerm]::Start('t','cmd.exe /k title $Case','C:\',120,30,4MB,$Job); `$PID; `$t.Pid"); [void]$r.RunRs([Remote]::PumpScript,'t',0,32768,'bt.t',262144)
 foreach($l in 'powershell -NoProfile','ping -t 127.0.0.1'){ [void]$r.TrySend('t',++$r.Seq,"$l`r",8000); Start-Sleep 3 }
 "$Case host=$($o[0]) cmd=$($o[1]) requestedIdle=$Idle granted=$($info.IdleTimeout) max=$($info.MaxIdleTimeout) left at $([DateTime]::UtcNow.ToString('HH:mm:ss'))Z"
 switch -regex ($Case){ '^idle' { $r.Rs.Disconnect(); "  state=$($r.Rs.RunspaceStateInfo.State)" } '^connected' { Start-Sleep $Hold; "  after ${Hold}s connected: $($r.Rs.RunspaceStateInfo.State) $($r.RunRs("[BtTerm]::Get('t').Status()"))"; $r.Dispose() } '^close' { $r.Dispose() } '^kill' { [Diagnostics.Process]::GetCurrentProcess().Kill() } }
 [Environment]::Exit(0)
} catch { "$Case requestedIdle=$Idle FAILED: $($_.Exception.Message)" }
