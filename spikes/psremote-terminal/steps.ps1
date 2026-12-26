# How long a link fault may last: one connection per length, stalled and cut, each through a relay of its own. Client settings are the defaults.
param([int[]]$Lengths=@(45,60,90,120,180)) . $PSScriptRoot\lib.ps1
function Say($m){ "[$(Get-Date -f HH:mm:ss.f)] steps: $m" }
# What the product's connect reads to tell the Windows build, on both editions.
foreach($e in 'Microsoft.PowerShell','PowerShell.7'){ try { $v=Invoke-Command -ComputerName 127.0.0.1 -Credential (Cred) -ConfigurationName $e { "BuildVersion='$($PSVersionTable.BuildVersion)' OS='$($PSVersionTable.OS)' Language='$($ExecutionContext.SessionState.LanguageMode)'" }; "PROBE $e $v" } catch { "PROBE $e failed: $($_.Exception.Message.Split("`n")[0])" } }
$port=16300; $run=foreach($mode in 'stall','cut'){ foreach($n in $Lengths){ $port++; $name="$mode$n"
 $a=@('-NoProfile','-File',"$S\gate-client.ps1",'-Tag',$name,'-Group',$name,'-Port',$port)
 [pscustomobject]@{Name=$name;Mode=$mode;Length=$n;File="$S\proxy$port.txt";Back=$false;Proxy=(Start-Proxy 0 $port)
  P=(Start-Process pwsh -PassThru -WindowStyle Hidden -RedirectStandardOutput "$S\$name.out" -RedirectStandardError "$S\$name.err" -ArgumentList $a)} } }
$deadline=(Get-Date).AddMinutes(5); while(($run|?{ -not (Test-Path "$S\$($_.Name).ready") -and -not $_.P.HasExited }) -and (Get-Date) -lt $deadline){ Start-Sleep 1 }
Say "ready: $(@($run|?{ Test-Path "$S\$($_.Name).ready" }).Count) of $($run.Count)"; Start-Sleep 5
$t=[Diagnostics.Stopwatch]::StartNew(); foreach($x in $run){ $x.Mode | Set-Content $x.File }; Say 'links broken'
while($run|?{ -not $_.Back }){ foreach($x in $run){ if(-not $x.Back -and $t.Elapsed.TotalSeconds -ge $x.Length){ 'ok' | Set-Content $x.File; Start-Sleep -m 200; 'ok' | Set-Content "$S\$($x.Name).back"; $x.Back=$true; Say "$($x.Name) works again after $([int]$t.Elapsed.TotalSeconds) s" } }; Start-Sleep -m 200 }
foreach($x in $run){ if(-not $x.P.WaitForExit(480000)){ "$($x.Name) did not end"; $x.P.Kill() } }
foreach($x in $run){ "===== $($x.Name)"; Get-Content "$S\$($x.Name).out","$S\$($x.Name).err" -ea 0; $x.Proxy.Kill() }; Say 'END'
