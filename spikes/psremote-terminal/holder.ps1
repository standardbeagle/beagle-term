# The process that holds the connection. Started by the first front.ps1, outlives it. Its own words go to <tag>.holder.txt.
param($Tag,$Port=5985) . $PSScriptRoot\lib.ps1; $txt="$S\$Tag.holder.txt"; $log="$S\$Tag.holder.bin"
function Note($m){ "[$(Get-Date -f HH:mm:ss.f)] holder: $m" | Add-Content $txt }
try { $r=Connect-R -port $Port; $r.Log=[IO.File]::Open($log,'Create','Write','ReadWrite'); $r.WatchState()
 [void]$r.RunRs("[void][BtTerm]::Start('t','powershell -NoProfile -ExecutionPolicy Bypass -File C:\s\ticker.ps1','C:\',120,30,32MB,`$false)")
 [void]$r.RunRs([Remote]::PumpScript,'t',0,32768,'bt.t',262144); $r.AutoAck('t'); $r.AutoRepump('t'); [Holder]::Serve($r,"bt-$Tag",$log); Note "ready, pid $PID, parent $((Get-Process -Id $PID).Parent.Id)"
 $until=(Get-Date).AddMinutes(20); while(-not [Holder]::VerifyAsked -and (Get-Date) -lt $until){ Start-Sleep -m 500; $r.Notes() | Add-Content $txt }
 Note "$(& $S\verify.ps1 $r)"; $r.Notes() | Add-Content $txt; 'done' | Set-Content "$S\$Tag.verified"; Start-Sleep 20; $r.Dispose()
} catch { Note "$($_ | Out-String) $($_.ScriptStackTrace)"; 'failed' | Set-Content "$S\$Tag.verified" }
[Environment]::Exit(0)
