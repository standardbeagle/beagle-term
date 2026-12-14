param($Configs='Microsoft.PowerShell,PowerShell.7',$Delays='0,10,40')
. $PSScriptRoot\lib.ps1
try { foreach($cfg in $Configs.Split(',')){ foreach($d in $Delays.Split(',')){ $d=[int]$d
  $p=if($d){Start-Proxy $d}; $a=if($d){@{port=15985;hostn='127.0.0.1'}}else{@{}}
  $sw=[Diagnostics.Stopwatch]::StartNew(); $e=Connect-R @a -config $cfg; "== $cfg added-RTT=$($d*2)ms open+compile=$($sw.ElapsedMilliseconds)ms"
  [void]$e.RunRs("[void][BtTerm]::Start('x','cmd.exe','C:\',120,30,4MB,`$false)"); [void]$e.RunRs([Remote]::PumpScript,'x',0,32768,'bt.x'); $e.OpenInputRs('x'); Start-Sleep 2
  " events + input pipeline    : $([Remote]::Stats($e.Latency([Action[string]]{param($s) $e.TypePipe($s)},60,40))) "; $e.CloseInput()
  " events + pipeline per write : $([Remote]::Stats($e.Latency([Action[string]]{param($s) $e.TypeCallRs('x',$s)},60,40)))"; $e.Dispose()
  $r=Connect-T @a -config $cfg; [void]$r.Run("[void][BtTerm]::Start('y','cmd.exe','C:\',120,30,4MB,`$false)"); $ct=[Threading.CancellationTokenSource]::new(); $r.LongPoll('y',32768,$ct.Token); $r.OpenInput('y'); Start-Sleep 2
  " long poll + input pipeline : $([Remote]::Stats($r.Latency([Action[string]]{param($s) $r.TypePipe($s)},60,40))) err=$($r.StreamError.Message)"; $ct.Cancel(); $r.CloseInput(); $r.TypeCall('y','z'); Start-Sleep 1; $r.Dispose()
  $r=Connect-T @a -config $cfg; [void]$r.Run("[void][BtTerm]::Start('z','cmd.exe','C:\',120,30,4MB,`$false)"); $r.Stream('z',32768); $r.OpenInput('z'); Start-Sleep 2
  " pipeline stream + input p. : $([Remote]::Stats($r.Latency([Action[string]]{param($s) $r.TypePipe($s)},30,40)))"
  $r.Dispose(); if($p){$p.Kill()} } } } catch { $_ | Out-String; $_.ScriptStackTrace }
