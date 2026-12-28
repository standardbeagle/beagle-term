# The summary of one "Batch browser (trial)" run, from its journal (test-results/e2e/<run>/). Markdown on stdout.
# Exit 1 when no test ran: a run that looked at nothing is not a green one.
param([string]$WhyFile)
$run = Get-ChildItem (Join-Path $PSScriptRoot '../../test-results/e2e') -Directory -ErrorAction SilentlyContinue | Sort-Object Name | Select-Object -Last 1
$j = if ($run) { Get-Content (Join-Path $run.FullName 'run.json') -Raw | ConvertFrom-Json }
if (-not $j) { '### No browser run was made'; exit 1 }
$log = Join-Path $run.FullName 'batches.jsonl'
$batches = @(if (Test-Path $log) { Get-Content $log | ForEach-Object { $_ | ConvertFrom-Json } })
$sum = { param($k) [int]($batches | Measure-Object $k -Sum).Sum }
$minutes = [math]::Round(($batches | Measure-Object minutes -Sum).Sum, 1)
$ran = (& $sum passed) + (& $sum failed)
$head = if (-not $ran) { "No test ran, $(& $sum skipped) skipped" } else { "$(& $sum passed) passed, $(& $sum failed) failed, $(& $sum skipped) skipped" }
"### $head$(if ($j.notRun) { ', and it did not finish' })"
''
"$($j.state)$(if ($j.reason) { ": $($j.reason)" }) on $($j.host). Waited $($j.waitMinutes) min for the machine, built $($j.buildMinutes), set up $($j.setupMinutes), tests $minutes."
$failures = @($batches | ForEach-Object { $_.failures })
if ($failures) { ''; '**Failed**'; '' ; foreach ($f in $failures) { "- ``$($f.file)`` $($f.title -replace '[|<>``]', ' '): $($f.error -replace '[|<>``]', ' ')" } }
if ($j.notRun) { ''; "**Out of time, not run or not to the end:** $($j.notRun -join ', ')" }
''
'**Specs**'
''
'```'
if ($WhyFile -and (Test-Path $WhyFile)) { Get-Content $WhyFile }
foreach ($b in $batches) { foreach ($p in $b.seconds.PSObject.Properties) { '{0,5} s  {1}' -f $p.Value, $p.Name } }
'```'
if (-not $ran) { exit 1 }
