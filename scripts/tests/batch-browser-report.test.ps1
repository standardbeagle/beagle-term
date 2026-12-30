# scripts/ci/batch-browser-report.ps1 against journals as run-e2e-linux.ps1 writes them: what stops a merge batch, what does not, that
# a run that judged nothing never looks like one that passed, and which specs it says ran to their end.
$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot '../ci/batch-browser-report.ps1'
$temp = Join-Path ([IO.Path]::GetTempPath()) "batch-browser-report-$PID"
$bad = 0; $ran = 0
$held = 'another E2E stack still holds this machine after 10 min (pid 1)'

function Batch([int]$passed, [int]$failed = 0, [int]$skipped = 0, [string[]]$specs = @('dock.spec.ts'), [int]$exitCode = [int]($failed -gt 0)) {
    [ordered]@{ batch = 1; specs = @($specs | ForEach-Object { "tests/$_" }); exitCode = $exitCode; minutes = 1.5; passed = $passed; failed = $failed; skipped = $skipped
        failures = @(if ($failed) { @{ file = 'dock.spec.ts'; title = 'keeps its <place>'; error = 'Error: gone' } }); seconds = @{ 'dock.spec.ts' = 41 } }
}

# $run: what run.json has beside the usual, $null for no run at all. $says: the reason in `Not judged`, or nothing. $ran: the specs it says ran.
function Test-Case([string]$name, $run, $batches, [int]$exit, [string]$head, [string]$says, [string[]]$ran = @()) {
    $script:ran++
    $dir = Join-Path $temp $script:ran; New-Item -ItemType Directory -Force "$dir/runs" | Out-Null
    if ($run) {
        New-Item -ItemType Directory "$dir/runs/20261229-100000" | Out-Null
        $all = [ordered]@{ state = 'done'; reason = $null; host = 'runner'; waitMinutes = 0; buildMinutes = 2; setupMinutes = 1; notRun = @(); notJudged = $false; exit = 0 }
        foreach ($k in $run.Keys) { $all[$k] = $run[$k] }
        $all | ConvertTo-Json | Set-Content "$dir/runs/20261229-100000/run.json"
        foreach ($b in $batches) { $b | ConvertTo-Json -Compress -Depth 5 | Add-Content "$dir/runs/20261229-100000/batches.jsonl" }
    }
    $env:GITHUB_OUTPUT = "$dir/output"; $env:GITHUB_STEP_SUMMARY = "$dir/summary.md"
    $log = & $script -Runs "$dir/runs" | Out-String
    $code = $LASTEXITCODE
    $first = @(Get-Content $env:GITHUB_STEP_SUMMARY)[0]
    $output = @(Get-Content $env:GITHUB_OUTPUT)
    $told = "$($output -match '^not_judged=')" -replace '^not_judged=', ''
    $ranLine = "$($output -match '^ran=')"
    $ranWanted = 'ran=[' + (@($ran | ForEach-Object { '"tests/' + $_ + '"' }) -join ',') + ']'
    $wrong = @(
        if ($code -ne $exit) { "exit $code" }
        if ($first -cne "### $head") { "it begins with: $first" }
        if ($told -cne $says) { "not_judged: '$told'" }
        if ($ranLine -cne $ranWanted) { "$ranLine, not $ranWanted" }
        if ($batches.failures -and $log -notmatch 'dock\.spec\.ts` keeps its  place : Error: gone') { 'the failed test is not named' }
    )
    if ($wrong) { $script:bad++; "FAIL ${name}: $($wrong -join '; ')`n$log" } else { "ok   $name" }
}

try {
    $late = 'out of time after 10 min; not run, or not to the end: b.spec.ts'
    Test-Case 'every test passed' @{} @((Batch 5), (Batch 2 -specs 'a.spec.ts', 'b.spec.ts')) 0 'Passed' '' 'dock.spec.ts', 'a.spec.ts', 'b.spec.ts'
    Test-Case 'a failed test' @{ exit = 1 } @((Batch 5 -specs 'a.spec.ts'), (Batch 3 1)) 1 'Failed' '' 'a.spec.ts', 'dock.spec.ts'
    Test-Case 'a failed test, then out of time' @{ exit = 1; notRun = @('b.spec.ts'); reason = $late } @((Batch 3 1), (Batch 1 0 2 'b.spec.ts' 1)) 1 'Failed' '' 'dock.spec.ts'
    Test-Case 'a failed test in the batch the limit cut off' @{ exit = 1; notRun = @('dock.spec.ts', 'b.spec.ts'); reason = $late } @((Batch 5 -specs 'a.spec.ts'), (Batch 3 1 2 'dock.spec.ts', 'b.spec.ts')) 1 'Failed' '' 'a.spec.ts'
    Test-Case 'a failed test, then the step was ended' @{ state = 'running'; exit = $null } @(Batch 3 1) 1 'Failed' '' 'dock.spec.ts'
    Test-Case 'a failed test, then the machine failed' @{ state = 'aborted'; exit = 2; notJudged = $true; reason = 'docker is gone' } @(Batch 3 1) 1 'Failed' '' 'dock.spec.ts'
    Test-Case 'playwright failed and named no test' @{ exit = 1 } @((Batch 5 -specs 'a.spec.ts'), (Batch 0 -exitCode 1)) 1 'Failed' '' 'a.spec.ts'
    Test-Case 'the build failed' @{ state = 'build failed'; exit = 4 } @() 1 'Failed' ''
    Test-Case 'the backend did not come up' @{ state = 'aborted'; exit = 2; reason = 'the backend did not come up before batch 1' } @() 1 'Failed' ''
    Test-Case 'every test was skipped' @{} @(Batch 0 0 4) 1 'Failed' '' 'dock.spec.ts'
    Test-Case 'no run at all' $null @() 1 'No browser run was made' ''
    Test-Case 'out of time, no failed test' @{ exit = 2; notRun = @('b.spec.ts'); reason = $late } @(Batch 3 0 2) 0 "Not judged: $late" $late
    Test-Case 'another run had the machine' @{ state = 'aborted'; exit = 2; notJudged = $true; reason = $held } @() 0 "Not judged: $held" $held
    Test-Case 'the fixtures did not start' @{ state = 'aborted'; exit = 2; notJudged = $true; reason = 'ssh fixture setup failed (exit 1)' } @() 0 'Not judged: ssh fixture setup failed (exit 1)' 'ssh fixture setup failed (exit 1)'
    foreach ($state in 'running', 'aborted') {
        Test-Case "the step was ended ($state), no failed test" @{ state = $state; exit = $(if ($state -eq 'aborted') { 2 }) } @(Batch 3) 0 'Not judged: the step ran out of its time' 'the step ran out of its time'
    }
}
finally { Remove-Item -Recurse -Force $temp -ErrorAction SilentlyContinue }
"$ran cases, $bad failed"
exit [int]($bad -gt 0)
