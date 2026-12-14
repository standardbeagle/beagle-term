. $PSScriptRoot\lib.ps1
foreach($cfg in 'Microsoft.PowerShell','PowerShell.7'){ foreach($d in 0,10,40){
  $p=if($d){Start-Proxy $d}; $a=if($d){@{port=15985;hostn='127.0.0.1'}}else{@{}}
  $sw=[Diagnostics.Stopwatch]::StartNew(); $r=Connect-T @a -config $cfg; $open=$sw.ElapsedMilliseconds
  [void]$r.Run("[void][BtTerm]::Start('x','cmd.exe','C:\',120,30,4MB,`$false)"); $r.Stream('x',32768); $r.OpenInput('x'); Start-Sleep 2
  "$cfg added-RTT=$($d*2)ms open+compile=${open}ms"
  "   A input pipeline     : $([Remote]::Stats($r.Latency([Action[string]]{param($s) $r.TypePipe($s)},60,40)))"
  $r.TypePipe("$([char]27)"); Start-Sleep 1
  "   B pipeline per write : $([Remote]::Stats($r.Latency([Action[string]]{param($s) $r.TypeCall('x',$s)},60,40)))"
  if($d -eq 0){ # C: a second shell (its own wsmprovhost) that reaches the terminal over a named pipe
    $n="bt-$([guid]::NewGuid().ToString('N'))"; [void]$r.Run("[BtTerm]::Get('x').Serve('$n')"); $q=Connect-T @a -config $cfg
    $in=[System.Management.Automation.PSDataCollection[psobject]]::new(); $ps=[powershell]::Create(); $ps.RunspacePool=$q.Pool
    [void]$ps.AddScript("param(`$n) begin{`$c=[BtTerm+Client]::new(`$n)} process{[void]`$c.Ask(`"W 0 `$_`")} end{`$c.Dispose()}").AddArgument($n)
    $m=[powershell].GetMethods()|?{$_.Name -eq 'BeginInvoke' -and $_.IsGenericMethod -and $_.GetParameters().Count -eq 2}|select -First 1
    [void]$m.MakeGenericMethod([psobject],[psobject]).Invoke($ps,@($in,[System.Management.Automation.PSDataCollection[psobject]]::new())); Start-Sleep 1
    $r.TypePipe("$([char]27)"); Start-Sleep 1
    "   C 2nd shell + pipe   : $([Remote]::Stats($r.Latency([Action[string]]{param($s) $in.Add([psobject]::AsPSObject([Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes($s))))},60,40))) state=$($ps.InvocationStateInfo.State)"
    $q.Dispose() }
  "   $($r.Run("[BtTerm]::Get('x').Status()")) gaps=$($r.Gaps)"
  $r.Dispose(); if($p){$p.Kill()} } }
