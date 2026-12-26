# Runs the few tests a .NET job failed once more, at once and in the same job (dotnet-tests.yml test-shard, test-linux-integration).
# A rare failure cost a merge batch a second run of the whole job, 12 to 14 minutes for one test (batch 183, 2026-12-25: three times).
#
#   rerun-failed-tests.ps1 -Trx a.trx,b.trx -ExitCode 1,0 -Dll <test assembly> -Results <dir>    exit 0: every test has passed
#   rerun-failed-tests.ps1 -Record -Expect 2 -Results <dir> -Job <name>                          says which passed only the second time
#
# It is the merge queue's own rule (merge-batch.py, "red"), without the wait for the whole job:
#   passes when run again        a flake: written to flakes.json, and -Record puts it in the job's log and summary, where the queue reads it
#   fails again                  red. A test that failed twice is never tried a third time
#   neither                      no result for it, skipped, or another row of the same theory failed for the first time: run once more, then red
# Red at once, with nothing run again: more than -Most failures, a result file that is not there (a build fault), an end of the test
# host that no failed test explains (a crash, a hang, a failed clean-up), or an error in the results that is not a test's.
# Each test runs in a process of its own. A theory runs with all its rows: the filter cannot name one.
param(
    [string[]]$Trx,
    [string[]]$ExitCode,
    [string]$Dll,
    [Parameter(Mandatory)][string]$Results,
    [int]$Most = 5,
    [string]$Runner = 'dotnet',
    [switch]$Record,
    [int]$Expect,
    [string]$Job
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false     # a test run that fails is an answer here, not an error
$flakesFile = Join-Path $Results 'flakes.json'

if ($Record) {
    # A flake nobody hears of is worse than a red job, so this step is red when it cannot say every one of them.
    $flakes = @(Get-Content $flakesFile -Raw | ConvertFrom-Json)
    if ($Expect -lt 1 -or $flakes.Count -ne $Expect) { throw "$flakesFile names $($flakes.Count) tests, and $Expect passed only when run again" }
    $md = [System.Collections.Generic.List[string]]::new()
    $md.Add("### ${Job}: $($flakes.Count) passed only when run again"); $md.Add('')
    foreach ($f in $flakes) {
        $fence = '`' * 4
        $md.AddRange([string[]]@("- **$($f.name -replace '([\\`*_<>])', '\$1')**", '', $fence, $f.message, $f.stack, $f.output, $fence, "Its results: ``$($f.log)`` in this job's test results.", ''))
    }
    Add-Content $env:GITHUB_STEP_SUMMARY $md
    # last, when nothing can fail any more: merge-batch.py reads these lines (FLAKE_LINE)
    foreach ($f in $flakes) { "flake-json: $(ConvertTo-Json -Compress ([ordered]@{ name = $f.name; message = $f.message; log = $f.log }))" }
    exit 0
}

$Trx = @($Trx -split ',' | Where-Object { $_ }); $codes = @($ExitCode -split ',' | Where-Object { $_ -ne '' } | ForEach-Object { [int]$_ })     # pwsh -File hands a list over as one string
if ($Trx.Count -lt 1 -or $Trx.Count -ne $codes.Count) { throw "$($Trx.Count) result files and $($codes.Count) exit codes" }

function Limit([string]$text, [int]$most) { if ($text.Length -gt $most) { $text.Substring(0, $most) + ' ...' } else { $text } }

# Every row of the results, and what in them is an error of the run rather than of a test.
function Read-Results([string]$path) {
    $x = [xml]::new(); $x.Load((Resolve-Path $path).Path)
    $ns = [System.Xml.XmlNamespaceManager]::new($x.NameTable); $ns.AddNamespace('t', $x.DocumentElement.NamespaceURI)
    $method = @{}
    foreach ($u in $x.SelectNodes('//t:TestDefinitions/t:UnitTest', $ns)) {
        $m = $u.SelectSingleNode('t:TestMethod', $ns)
        $method[$u.GetAttribute('id')] = $m.GetAttribute('className') + '.' + ($m.GetAttribute('name') -replace '(?s)\(.*$', '')
    }
    $text = { param($node, $path) $n = $node.SelectSingleNode($path, $ns); if ($n) { $n.InnerText.Trim() } else { '' } }
    $rows = @(foreach ($r in $x.SelectNodes('//t:Results/t:UnitTestResult', $ns)) {
        $failed = $r.GetAttribute('outcome') -notin 'Passed', 'NotExecuted'
        [pscustomobject]@{ Name = $r.GetAttribute('testName'); Method = $method[$r.GetAttribute('testId')]; Passed = $r.GetAttribute('outcome') -eq 'Passed'; Failed = $failed
            Message = if ($failed) { & $text $r 't:Output/t:ErrorInfo/t:Message' }; Stack = if ($failed) { & $text $r 't:Output/t:ErrorInfo/t:StackTrace' }
            Output = if ($failed) { & $text $r 't:Output/t:StdOut' } }
    })
    $errors = @($x.SelectNodes('//t:ResultSummary/t:RunInfos/t:RunInfo[@outcome="Error"]/t:Text', $ns) | ForEach-Object { $_.InnerText.Trim() } |
        Where-Object { $_ -notmatch '(?s)^\[xUnit\.net [\d:.]+\].*\[FAIL\]$' })
    [pscustomobject]@{ Rows = $rows; Errors = $errors }
}

function Stop-Red([string]$why, [int]$code = 1) {
    Write-Host "::error::The failed tests are not run again: $why"
    exit ($code ? $code : 1)
}

$red = @($codes | Where-Object { $_ -ne 0 }) | Select-Object -First 1
$failures = @()
for ($i = 0; $i -lt $Trx.Count; $i++) {
    $name = Split-Path $Trx[$i] -Leaf
    if (-not (Test-Path $Trx[$i])) { Stop-Red "there is no $name (exit $($codes[$i])): the build or the test host failed" $red }
    $r = Read-Results $Trx[$i]
    $bad = @($r.Rows | Where-Object Failed)
    if ($r.Rows.Count -eq 0) { Stop-Red "$name has no test in it" $red }
    if ($codes[$i] -ne 0 -and $r.Errors) { Stop-Red "${name}: $(Limit $r.Errors[0] 300)" $red }
    if (($codes[$i] -ne 0) -ne ($bad.Count -gt 0)) { Stop-Red "$name has $($bad.Count) failed tests and the run ended with exit $($codes[$i])" $red }
    $failures += $bad
}
if (-not $failures) { 'Every test passed.'; exit 0 }
if ($failures.Count -gt $Most) { Stop-Red "$($failures.Count) tests failed, and more than $Most are no rare failures" $red }
if ($failures | Where-Object { -not $_.Method }) { Stop-Red 'a failed test has no method in the results' $red }

$flakes = @(); $still = @(); $n = 0; $count = $failures.Count
foreach ($g in $failures | Group-Object Method) {
    $open = @($g.Group); $seen = @($open | ForEach-Object Name)
    foreach ($try in 1, 2) {
        $n++
        $file = "rerun-$n.trx"
        Write-Host "::group::Run again ($try): $($g.Name)"
        $began = [datetime]::UtcNow
        & $Runner test $Dll --filter "FullyQualifiedName=$($g.Name)" --blame-hang-timeout 4m --blame-hang-dump-type none --logger "trx;LogFileName=$file" --results-directory $Results | Out-Host
        $code = $LASTEXITCODE
        Write-Host "::endgroup::"
        $path = Join-Path $Results $file
        $again = if (Test-Path $path) { Read-Results $path } else { [pscustomobject]@{ Rows = @(); Errors = @() } }
        $clean = $code -eq 0 -and -not ($again.Rows | Where-Object Failed)
        $left = @()
        foreach ($f in $open) {
            $same = @($again.Rows | Where-Object Name -CEQ $f.Name)
            if ($same | Where-Object Failed) { $still += $f; Write-Host "failed again: $($f.Name)" }
            elseif ($clean -and $same.Count -and -not ($same | Where-Object { -not $_.Passed })) {
                Write-Host ('passed when run again, after {0:n0}s: {1}' -f ([datetime]::UtcNow - $began).TotalSeconds, $f.Name)
                $flakes += [ordered]@{ name = $f.Name; message = Limit $f.Message 600; stack = Limit $f.Stack 3000; output = Limit $f.Output 3000; log = $file }
            }
            else { $left += $f; Write-Host "no answer (exit $code): $($f.Name)" }
        }
        # a row that fails only now has failed once too: it has to pass the next try, and is said then
        $new = @($again.Rows | Where-Object { $_.Failed -and $_.Name -cnotin $seen })
        $seen += @($new | ForEach-Object Name)
        $open = @($left) + $new
        $count += $new.Count
        if ($count -gt $Most) { Write-Host "$count tests have failed by now, and more than $Most are no rare failures"; $still += $open }
        if (-not $open -or $still) { break }
    }
    $still += $open
    # one that stays red decides it: the rest would only make the job longer
    if ($still) { break }
}
# Written, and its number told, also when another test stays red: a rerun of the job must not be the first to hear of them.
if ($flakes) {
    ConvertTo-Json -Depth 3 -InputObject @($flakes) | Set-Content $flakesFile
    Add-Content $env:GITHUB_OUTPUT "flakes=$($flakes.Count)"
}
if ($still) {
    Write-Host "::error::Failed again, or gave no answer twice: $(($still | ForEach-Object Name | Sort-Object -Unique) -join ', ')"
    exit $red
}
"$($flakes.Count) of $($failures.Count) failed tests passed when run again."
exit 0
