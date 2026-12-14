# ceiling: the same program in a ConPTY on the target itself, read with no remoting
Add-Type -TypeDefinition (Get-Content -Raw C:\s\BtTerm.cs)
foreach($c in 'powershell -NoProfile -File C:\s\fast.ps1','cmd /c dir /s C:\Windows\System32'){ $sw=[Diagnostics.Stopwatch]::StartNew(); $t=[BtTerm]::Start("l$c",$c,'C:\',120,30,4MB,$false); $o=0L; while($true){ $r=$t.Read($o,131072,1000); if(!$r){continue}; if($r[0] -eq 'e'){break}; if($r[0] -eq 'g'){$o=[long]$r.Substring(4);continue}; $o+=[BtTerm]::Length($r)}; "{0}: {1:F1} MB out in {2:F1}s" -f $c,($o/1MB),$sw.Elapsed.TotalSeconds }
