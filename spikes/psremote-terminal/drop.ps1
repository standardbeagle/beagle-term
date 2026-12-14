param($Case) . $PSScriptRoot\lib.ps1
$port=16100+[int][char]$Case[0]; $p=Start-Proxy 0 $port; $f="$S\proxy$port.txt"; $c="pwsh -NoProfile -File $S\sess.ps1 -Port $port -Tag $Case"
function Child([string[]]$a){ & pwsh -NoProfile -File "$S\sess.ps1" -Port $port -Tag $Case @a }
switch($Case){
 'A-crash'      { Child '-Phase','start','-Run','6','-Keys','abc','-End','crash'; "[$(Get-Date -f HH:mm:ss.f)] client is dead; new process starts"; Child '-Phase','resume','-Run','6','-Keys','def','-End','verify' }
 'B-disconnect' { Child '-Phase','start','-Run','6','-Keys','abc','-End','disconnect'; Start-Sleep 60; Child '-Phase','resume','-Run','6','-Keys','def','-End','verify' }
 'C-stall30'    { $j=Start-Job { param($f) Start-Sleep 20; 'stall'|Set-Content $f; Start-Sleep 30; 'ok'|Set-Content $f } -Arg $f; Child '-Phase','start','-Run','75','-Keys','abc','-End','verify' }
 'D-cut30'      { $j=Start-Job { param($f) Start-Sleep 20; 'cut'|Set-Content $f; Start-Sleep 30; 'ok'|Set-Content $f } -Arg $f; Child '-Phase','start','-Run','75','-Keys','abc','-End','verify' }
 'G-crashQuiet' { Child '-Phase','start','-Run','6','-Keys','abc','-End','crash'; Child '-Phase','resume','-Quiet','215','-Run','6','-Keys','def','-End','verify' }
 'E-stall330'   { $j=Start-Job { param($f) Start-Sleep 20; 'stall'|Set-Content $f; Start-Sleep 330; 'ok'|Set-Content $f } -Arg $f; Child '-Phase','start','-Run','420','-Keys','abc','-End','verify' }
 'F-crashPS7'  { Child '-Phase','start','-Run','6','-Keys','abc','-End','crash','-Config','PowerShell.7'; Child '-Phase','resume','-Run','6','-Keys','def','-End','verify','-Config','PowerShell.7' }
}
$p.Kill()
