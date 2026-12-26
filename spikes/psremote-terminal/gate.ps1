# The gate, all cases side by side: the holder with a killed server, and a stall and a cut of 330 s with each client-side setting.
param($Seconds=330) . $PSScriptRoot\lib.ps1
$all='OperationTimeout=1200000,CancelTimeout=600000,IdleTimeout=86400000,MaxConnectionRetryCount=50'
$cases=@(@('stall','base',''),@('stall','operation','OperationTimeout=1200000'),@('stall','retry','MaxConnectionRetryCount=50'),@('stall','cancel','CancelTimeout=600000'),@('stall','idle','IdleTimeout=86400000'),@('stall','all',$all),@('cut','base',''),@('cut','retry','MaxConnectionRetryCount=50'),@('cut','all',$all))
function Say($m){ "[$(Get-Date -f HH:mm:ss.f)] gate: $m" }
function Launch($name,[string[]]$a){ Start-Process pwsh -PassThru -WindowStyle Hidden -RedirectStandardOutput "$S\$name.out" -RedirectStandardError "$S\$name.err" -ArgumentList (@('-NoProfile','-File')+$a) }
$port=@{stall=16201;cut=16202}; $proxies=$port.Keys|%{ Start-Proxy 0 $port[$_] }
$run=foreach($c in $cases){ $n="$($c[0])-$($c[1])"; $a=@("$S\gate-client.ps1",'-Tag',$n,'-Group',$c[0],'-Port',$port[$c[0]]); if($c[2]){$a+=@('-Set',$c[2])}; [pscustomobject]@{Name=$n;P=(Launch $n $a)} }
$h=Launch 'holder-1' @("$S\front.ps1",'-Tag','holder','-First','-Keys','abc'); $deadline=(Get-Date).AddMinutes(5)
while(($run|?{ -not (Test-Path "$S\$($_.Name).ready") -and -not $_.P.HasExited }) -and (Get-Date) -lt $deadline){ Start-Sleep 1 }
Say "ready: $(@($run|?{ Test-Path "$S\$($_.Name).ready" }).Count) of $($run.Count)"; Start-Sleep 5
foreach($g in $port.Keys){ $g | Set-Content "$S\proxy$($port[$g]).txt" }; $broken=Get-Date; Say "links broken for $Seconds s"
[void]$h.WaitForExit(120000); Say 'first server is dead; the second starts at once'; $h=Launch 'holder-2' @("$S\front.ps1",'-Tag','holder','-Keys','def'); [void]$h.WaitForExit(120000)
Say 'second server is dead; nobody for 240 s'; $dead=Get-Date
while(((Get-Date)-$broken).TotalSeconds -lt $Seconds -or ((Get-Date)-$dead).TotalSeconds -lt 240){ Start-Sleep 1
 if(-not $back -and ((Get-Date)-$broken).TotalSeconds -ge $Seconds){ $back=$true; foreach($g in $port.Keys){ 'ok' | Set-Content "$S\proxy$($port[$g]).txt" }; Start-Sleep 1; foreach($g in $port.Keys){ 'ok' | Set-Content "$S\$g.back" }; Say 'links work again' } }
if(-not $back){ foreach($g in $port.Keys){ 'ok' | Set-Content "$S\proxy$($port[$g]).txt" }; Start-Sleep 1; foreach($g in $port.Keys){ 'ok' | Set-Content "$S\$g.back" }; Say 'links work again' }
$h=Launch 'holder-3' @("$S\front.ps1",'-Tag','holder','-Keys','ghi','-End','verify'); [void]$h.WaitForExit(300000)
foreach($x in $run){ if(-not $x.P.WaitForExit(480000)){ "$($x.Name) did not end"; $x.P.Kill() } }
foreach($n in @($run.Name)+'holder-1','holder-2','holder-3'){ "===== $n"; Get-Content "$S\$n.out","$S\$n.err" -ea 0 }; '===== holder'; Get-Content "$S\holder.holder.txt" -ea 0
$proxies|%{ $_.Kill() }; Say 'END'
