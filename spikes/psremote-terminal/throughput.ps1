. $PSScriptRoot\lib.ps1
function Wire($port){ if(Test-Path "$S\proxy$port.txt.stat"){ Start-Sleep -m 200; [long](Get-Content "$S\proxy$port.txt.stat").Split(' ')[1] } else {0} }
function Go($label,$cmd,$chan,$chunk,$delay,$buf,$cfg='Microsoft.PowerShell'){
  $port=15985+$delay; $p=Start-Proxy $delay $port
  $r=if($chan -eq 'events'){Connect-R -port $port -hostn 127.0.0.1 -config $cfg -buf $buf}else{Connect-T -port $port -hostn 127.0.0.1 -config $cfg -buf $buf}
  $w0=Wire $port; $sw=[Diagnostics.Stopwatch]::StartNew(); $start="[void][BtTerm]::Start('x','$cmd','C:\',120,30,4MB,`$false)"
  if($chan -eq 'events'){ [void]$r.RunRs($start); [void]$r.RunRs([Remote]::PumpScript,'x',0,$chunk,'bt.x') } else { [void]$r.Run($start); $r.Stream('x',$chunk) }
  while(-not $r.End -and $sw.Elapsed.TotalSeconds -lt 120){ Start-Sleep -m 20 }
  $t=$sw.Elapsed.TotalSeconds; $wire=(Wire $port)-$w0
  "{0,-22} {1,-8} chunk={2,-7} rtt={3,-3} buf={4,-5} {5,6:F1} MB in {6,5:F1}s = {7,5:F1} MB/s  wire x{8:F2} gaps={9} end={10}" -f $label,$chan,$chunk,($delay*2),$buf,($r.Bytes/1MB),$t,($r.Bytes/1MB/$t),($wire/[Math]::Max(1,$r.Bytes)),$r.Gaps,$r.End
  $r.Dispose(); $p.Kill() }
try {
 foreach($ch in 'events','pipe'){ foreach($c in 4096,32768,131072,262144){ Go 'fast 20MB' 'powershell -NoProfile -File C:\s\fast.ps1' $ch $c 0 '' } }
 foreach($ch in 'events','pipe'){ Go 'fast 20MB' 'powershell -NoProfile -File C:\s\fast.ps1' $ch 131072 20 '' }
 Go 'fast 20MB' 'powershell -NoProfile -File C:\s\fast.ps1' 'events' 131072 0 'Drop'
 Go 'fast 20MB' 'powershell -NoProfile -File C:\s\fast.ps1' 'pipe' 131072 0 'Drop'
 Go 'dir /s System32' 'cmd /c dir /s C:\Windows\System32' 'events' 131072 0 ''
 Go 'dir /s System32' 'cmd /c dir /s C:\Windows\System32' 'pipe' 131072 0 ''
 Go 'fast 20MB PS7' 'powershell -NoProfile -File C:\s\fast.ps1' 'events' 131072 0 '' 'PowerShell.7'
} catch { $_ | Out-String; $_.ScriptStackTrace }
