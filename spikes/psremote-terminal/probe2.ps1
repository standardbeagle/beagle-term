param($Mode,$Wait=60) . $PSScriptRoot\lib.ps1; $info=[Remote]::Info($Target,5985,'Microsoft.PowerShell',(Cred),0,'')
$win=@{unlimited=0;stopped=0;window=262144}[$Mode]
$r=Connect-R; [void]$r.RunRs("[void][BtTerm]::Start('t','powershell -NoProfile -ExecutionPolicy Bypass -File C:\s\ticker.ps1','C:\',120,30,32MB,`$false)")
[void]$r.RunRs([Remote]::PumpScript,'t',0,32768,'bt.t',$win); if($win){$r.AutoAck('t')}; Start-Sleep 4; $id=$r.Rs.InstanceId
if($Mode -eq 'stopped'){ [void]$r.RunRs("[void][BtTerm]::Get('t').Pump(`$null,0,1,0)"); Start-Sleep 1 }
$o=$r.Offset; $r.Rs.Disconnect(); Start-Sleep $Wait
$x=[Remote]::Find($info,$id); "== $Mode after ${Wait}s: $($x.RunspaceStateInfo.State)/$($x.RunspaceAvailability)"; $q=[Remote]::new(); $q.Offset=$o; $q.Adopt($x); $q.WatchState()
try{$x.Connect()}catch{"connect: $($_.Exception.InnerException.Message)"}; Start-Sleep 3; $q.Notes(); "buffered by WinRM and delivered: $($q.Offset-$o) bytes"
try{ [void]$q.RunRs([Remote]::PumpScript,'t',$q.Offset,32768,'bt.t',$win); if($win){$q.AutoAck('t')}; Start-Sleep 3; "caught up to $($q.Offset); $($q.RunRs("[BtTerm]::Get('t').Status()")) gaps=$($q.Gaps)" }catch{"FAILED $_"}
$r.Rs.Dispose(); $q.Dispose()
