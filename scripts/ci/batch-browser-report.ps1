# What the browser job of a merge batch says (merge-batch.yml, `browser`), from the run's journal (test-results/e2e/<run>/).
#
#   exit 1   a test failed, also when the run then ran out of time; or the run ended badly and the machine does not explain it:
#            a build that failed, a backend that did not come up, no test in it
#   exit 0   every test passed; or the run could not judge: it did not get the machine or its fixtures, or ran out of time with no
#            failed test. That does not stop a batch and is never called green: the summary's first line says "Not judged", and the
#            step output `not_judged` has the reason. The job's step "Not judged" then says it, where the merge queue reads it.
#
# The step output `ran` has the specs that ran to their end, as JSON: ["tests/dock.spec.ts"]. The job's step "Which specs ran" says
# them. A spec in it that is not among the failures counts as passed, so what is not known to have ended is left out: the
# journal's notRun, a batch that Playwright failed without naming a test, and everything when the run judged nothing.
param([string]$WhyFile, [string]$Runs = (Join-Path $PSScriptRoot '../../test-results/e2e'))
$ErrorActionPreference = 'Stop'
$md = [System.Collections.Generic.List[string]]::new()
$ran = @()
function Stop-Report([int]$Code) { Add-Content $env:GITHUB_OUTPUT "ran=$(ConvertTo-Json -Compress -InputObject $ran)"; Add-Content $env:GITHUB_STEP_SUMMARY $md; $md; exit $Code }

$run = Get-ChildItem $Runs -Directory -ErrorAction SilentlyContinue | Sort-Object Name | Select-Object -Last 1
$journal = if ($run) { Join-Path $run.FullName 'run.json' }
if (-not $journal -or -not (Test-Path $journal)) { $md.Add('### No browser run was made'); Stop-Report 1 }
$j = Get-Content $journal -Raw | ConvertFrom-Json
$log = Join-Path $run.FullName 'batches.jsonl'
$batches = @(if (Test-Path $log) { Get-Content $log | ForEach-Object { $_ | ConvertFrom-Json } })
$sum = { param($k) [int]($batches | Measure-Object $k -Sum).Sum }
$passed = & $sum passed; $failed = & $sum failed; $skipped = & $sum skipped
$minutes = [math]::Round(($batches | Measure-Object minutes -Sum).Sum, 1)

# No exit code, or stopped with no reason: the step's time limit ended the script.
$cutShort = $null -eq $j.exit -or ($j.state -eq 'aborted' -and -not $j.reason)
$notJudged = if ($failed -or $j.exit -in 1, 4) { $null }
    elseif ($cutShort) { 'the step ran out of its time' }
    elseif ($j.notJudged -or $j.notRun) { $j.reason }
$red = -not $notJudged -and ($failed -or $j.exit -ne 0 -or -not $passed)

if (-not $notJudged) {
    $ran = @($batches | Where-Object { $_.exitCode -eq 0 -or $_.failed } | ForEach-Object { $_.specs } |
        Where-Object { $_ -and (Split-Path $_ -Leaf) -notin $j.notRun } | Select-Object -Unique)
}

$counts = if ($passed + $failed) { "$passed passed, $failed failed, $skipped skipped" } else { "no test ran, $skipped skipped" }
$md.Add("### $(if ($notJudged) { "Not judged: $notJudged" } elseif ($red) { 'Failed' } else { 'Passed' })")
$md.Add('')
$md.Add("$counts$(if ($j.notRun) { ', and it did not finish' }).")
$md.Add('')
$md.Add("$($j.state)$(if ($j.reason) { ": $($j.reason)" }) on $($j.host). Waited $($j.waitMinutes) min for the machine, built $($j.buildMinutes), set up $($j.setupMinutes), tests $minutes.")
$failures = @($batches | ForEach-Object { $_.failures })
if ($failures) { $md.AddRange([string[]]@('', '**Failed**', '')); foreach ($f in $failures) { $md.Add("- ``$($f.file)`` $($f.title -replace '[|<>``]', ' '): $($f.error -replace '[|<>``]', ' ')") } }
if ($j.notRun) { $md.Add(''); $md.Add("**Not run, or not to the end:** $($j.notRun -join ', ')") }
$md.AddRange([string[]]@('', '**Specs**', '', '```'))
if ($WhyFile -and (Test-Path $WhyFile)) { Get-Content $WhyFile | ForEach-Object { $md.Add($_) } }
foreach ($b in $batches) { if ($b.seconds) { foreach ($p in $b.seconds.PSObject.Properties) { $md.Add(('{0,5} s  {1}' -f $p.Value, $p.Name)) } } }
$md.Add('```')
if ($notJudged) { Add-Content $env:GITHUB_OUTPUT "not_judged=$($notJudged -replace '\s+', ' ')" }
Stop-Report ([int]$red)
