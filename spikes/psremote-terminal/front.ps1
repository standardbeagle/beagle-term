# What stands for the BeagleTerm server: it is killed, and a new one attaches to the holder's pipe at the last byte it saved.
param($Tag,[switch]$First,$Keys='',$End='crash') . $PSScriptRoot\lib.ps1; $bin="$S\$Tag.front.bin"
function Say($m){ "[$(Get-Date -f HH:mm:ss.f)] server $PID`: $m" }
try { if($First){ [void](Start-Process pwsh -PassThru -WindowStyle Hidden -ArgumentList '-NoProfile','-File',"$S\holder.ps1",'-Tag',$Tag) }
 $t0=Get-Date; $f=[Front]::new("bt-$Tag",$bin,120000); Say "attached after $([int]((Get-Date)-$t0).TotalMilliseconds) ms, had $((Get-Item $bin).Length) bytes, last key number $($f.LastSeq)"
 foreach($k in $Keys.ToCharArray()){ Say "key $k -> $($f.Key("$k"))"; Start-Sleep 1 }
 Start-Sleep 5; Say "received $($f.Received) bytes $($f.Error)"
 if($End -eq 'crash'){ Say 'killing this server process'; [Console]::Out.Flush(); [Diagnostics.Process]::GetCurrentProcess().Kill() }
 $f.Verify(); for($i=0;$i -lt 180 -and -not (Test-Path "$S\$Tag.verified");$i++){ Start-Sleep 1 }; Start-Sleep 3
 function Bytes($p){ $x=[IO.File]::Open($p,'Open','Read','ReadWrite'); try { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($x)) + " $($x.Length)" } finally { $x.Dispose() } }
 $a=Bytes $bin; $b=Bytes "$S\$Tag.holder.bin"; Say "VERIFY server and holder hold the same bytes: $($a -eq $b) ($a / $b)"
} catch { $_ | Out-String; $_.ScriptStackTrace }
[Environment]::Exit(0)
