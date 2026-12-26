# Before a VM starts: every script parses and the client half compiles.
$ErrorActionPreference='Stop'; $bad=0
foreach($f in Get-ChildItem $PSScriptRoot -Filter *.ps1){ $e=$null; [void][Management.Automation.Language.Parser]::ParseFile($f.FullName,[ref]$null,[ref]$e); foreach($x in $e){ $bad++; "$($f.Name):$($x.Extent.StartLineNumber) $($x.Message)" } }
Add-Type -Path "$PSScriptRoot/Client.cs","$PSScriptRoot/Holder.cs"; Add-Type -Path "$PSScriptRoot/Proxy.cs"
if($bad){ exit 1 }; 'check: scripts parse, client compiles'
