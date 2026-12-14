param($Pumping=1) . $PSScriptRoot\lib.ps1; $info=[Remote]::Info($Target,5985,'Microsoft.PowerShell',(Cred),0,'')
$r=Connect-R; [void]$r.RunRs("[void][BtTerm]::Start('t','powershell -NoProfile -ExecutionPolicy Bypass -File C:\s\ticker.ps1','C:\',120,30,32MB,`$false)")
[void]$r.RunRs([Remote]::PumpScript,'t',0,32768,'bt.t'); Start-Sleep 4; $id=$r.Rs.InstanceId; $o=$r.Offset
if(-not $Pumping){ [void]$r.RunRs("[void][BtTerm]::Get('t').Pump(`$null,0,1)"); Start-Sleep 2; $o=$r.Offset }
$r.Rs.Disconnect(); "pumping=$Pumping at disconnect; state $($r.Rs.RunspaceStateInfo.State) offset $o"; Start-Sleep 8
$x=[Remote]::Find($info,$id); "found $($x.RunspaceStateInfo.State)/$($x.RunspaceAvailability)"; $q=[Remote]::new(); $q.Offset=$o; $q.Adopt($x); $q.WatchState()
try{$x.Connect()}catch{"connect: $($_.Exception.InnerException)"}; 1..6|%{ "  $($x.RunspaceStateInfo.State)/$($x.RunspaceAvailability) off=$($q.Offset) $($x.RunspaceStateInfo.Reason)"; Start-Sleep -m 700 }; $q.Notes()
try{ "run: $($q.RunRs("[BtTerm]::Get('t').Status()"))"; [void]$q.RunRs([Remote]::PumpScript,'t',$q.Offset,32768,'bt.t'); Start-Sleep 3; "offset $o -> $($q.Offset) $($q.RunRs("[BtTerm]::Get('t').Status()"))" }catch{"$_"}
$r.Rs.Dispose(); $q.Dispose()
