# Runs ON THE CLIENT VM. Q1: does ConPTY work inside wsmprovhost?
param($Target, $Cred="admin", $Config='Microsoft.PowerShell')
$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'
$cred=Import-Clixml "$PSScriptRoot\$Cred.clixml"
$src=Get-Content -Raw $PSScriptRoot\BtTerm.cs
$s=New-PSSession -ComputerName $Target -Credential $cred -ConfigurationName $Config
Invoke-Command $s -ArgumentList $src {
  param($src)
  $sw=[Diagnostics.Stopwatch]::StartNew(); Add-Type -TypeDefinition $src; "Add-Type $($sw.ElapsedMilliseconds) ms"
  $p=Get-Process -Id $PID; "host=$($p.ProcessName) session=$($p.SessionId) ps=$($PSVersionTable.PSVersion) os=$([Environment]::OSVersion.Version) lang=$($ExecutionContext.SessionState.LanguageMode)"
  $sw.Restart(); $t=[BtTerm]::Start('a','cmd.exe','C:\',100,30,1MB,$false); "Start $($sw.ElapsedMilliseconds) ms pid=$($t.Pid)"
  Start-Sleep 1; [void]$t.Write(1,[Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("mode con`r"))); Start-Sleep 1
  $t.Resize(132,43); Start-Sleep -m 300; [void]$t.Write(2,[Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("mode con`r"))); Start-Sleep 1
  [void]$t.Write(2,[Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("DUPLICATE`r")))
  [void]$t.Write(3,[Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("exit 7`r"))); Start-Sleep 1
  $o=0; while($r=$t.Read($o,60000,500)){ if($r -match '^\d'){ [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($r.Split(' ')[1])) -replace "`e|$([char]27)",'^['; $o+=[BtTerm]::Length($r)} else {$r; break} }
  $t.Status()
}
Remove-PSSession $s
