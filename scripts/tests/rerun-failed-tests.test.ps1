# scripts/ci/rerun-failed-tests.ps1 against a stand-in for `dotnet`, which writes the results a case says: what turns a red job green,
# what never does, and that no test that needed a second run goes unsaid.
$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot '../ci/rerun-failed-tests.ps1'
$temp = Join-Path ([IO.Path]::GetTempPath()) "rerun-tests-$PID"
$bad = 0; $ran = 0
$fail = 'fail'; $pass = 'pass'; $skip = 'skip'

function Write-Trx([string]$path, $rows, [string]$note) {
    $defs = ''; $results = ''; $errors = ''; $i = 0
    foreach ($name in $rows.Keys) {
        $i++; $x = [System.Security.SecurityElement]::Escape($name); $method = ($name -replace '(?s)\(.*$', '') -replace '^.*\.', ''
        $defs += "<UnitTest name=`"$x`" id=`"$i`"><TestMethod className=`"T.C`" name=`"$method`" /></UnitTest>"
        $outcome = @{ fail = 'Failed'; pass = 'Passed'; skip = 'NotExecuted' }[$rows[$name]]
        $why = if ($outcome -eq 'Failed') { '<Output><StdOut>said this</StdOut><ErrorInfo><Message>went &lt;wrong&gt;</Message><StackTrace>at T.C</StackTrace></ErrorInfo></Output>' }
        $results += "<UnitTestResult testId=`"$i`" testName=`"$x`" outcome=`"$outcome`">$why</UnitTestResult>"
        if ($outcome -eq 'Failed') { $errors += "<RunInfo outcome=`"Error`"><Text>[xUnit.net 00:00:01.20]     $x [FAIL]</Text></RunInfo>" }
    }
    if ($note) { $errors += "<RunInfo outcome=`"Error`"><Text>$note</Text></RunInfo>" }
    Set-Content $path "<TestRun xmlns=`"http://microsoft.com/schemas/VisualStudio/TeamTest/2010`"><Results>$results</Results><TestDefinitions>$defs</TestDefinitions><ResultSummary outcome=`"x`"><RunInfos>$errors</RunInfos></ResultSummary></TestRun>"
}

# $first: the job's own run, one table of tests a part; $again: what each run after it says, $null for one that leaves no results.
function Test-Case([string]$name, $first, $again, [bool]$green, [string[]]$flakes, [int]$runs, [string]$note, $codes, [switch]$NoFile) {
    $script:ran++
    $dir = Join-Path $temp $script:ran; New-Item -ItemType Directory -Force $dir | Out-Null
    $global:answers = $again; $global:asked = [System.Collections.Generic.List[string]]::new()
    $files = @(); $exits = @()
    foreach ($part in $first) {
        $f = Join-Path $dir "part-$($files.Count).trx"; $files += $f
        if (-not $NoFile) { Write-Trx $f $part $note }
        $exits += [int](($part.Values -contains 'fail') -or [bool]$note)
    }
    if ($null -ne $codes) { $exits = $codes }
    # what `dotnet test` does with a filter: only that method, its results in the file it is told
    function global:Fake-Dotnet {
        $line = $args -join ' '; $global:asked.Add($line)
        $to = Join-Path $args[$args.IndexOf('--results-directory') + 1] ([regex]::Match($line, 'LogFileName=(\S+)').Groups[1].Value)
        $a = $global:answers[$global:asked.Count - 1]
        if ($null -eq $a) { $global:LASTEXITCODE = 1; return }
        Write-Trx $to $a
        $global:LASTEXITCODE = [int]($a.Values -contains 'fail')
    }
    $env:GITHUB_OUTPUT = Join-Path $dir 'output'; $env:GITHUB_STEP_SUMMARY = Join-Path $dir 'summary.md'
    $log = & $script -Trx $files -ExitCode $exits -Dll x.dll -Results $dir -Runner Fake-Dotnet 6>&1 | Out-String
    $isGreen = $LASTEXITCODE -eq 0
    $told = if (Test-Path $env:GITHUB_OUTPUT) { [int]((Get-Content $env:GITHUB_OUTPUT) -replace '^flakes=', '') } else { 0 }
    $said = @()
    if ($told) {
        $said = @(& $script -Record -Expect $told -Results $dir -Job 'a job' | Where-Object { $_ -match '^flake-json: ' } | ForEach-Object { ($_ -replace '^flake-json: ' | ConvertFrom-Json).name })
        $summary = Get-Content $env:GITHUB_STEP_SUMMARY -Raw
        if ($summary -notmatch 'went <wrong>' -or $summary -notmatch 'said this') { $said += 'the summary has no message or output' }
    }
    $wrong = @(
        if ($isGreen -ne $green) { "green is $isGreen" }
        if ("$said" -cne "$flakes") { "flakes said: '$said'" }
        if ($global:asked.Count -ne $runs) { "$($global:asked.Count) runs" }
        if ($global:asked | Where-Object { $_ -notmatch '--filter FullyQualifiedName=T\.C\.\w+ ' }) { "asked: $($global:asked)" }
    )
    if ($wrong) { $script:bad++; "FAIL ${name}: $($wrong -join '; ')`n$log" } else { "ok   $name" }
}

try {
    Test-Case 'nothing failed' @(@{ 'T.C.A' = $pass }) @() $true @() 0
    Test-Case 'fails once, passes when run again' @(@{ 'T.C.A' = $fail; 'T.C.B' = $pass }) @(@{ 'T.C.A' = $pass }) $true @('T.C.A') 1
    Test-Case 'fails again: red, and no third try' @(@{ 'T.C.A' = $fail }) @(@{ 'T.C.A' = $fail }, @{ 'T.C.A' = $pass }) $false @() 1
    Test-Case 'one of each part, a process of its own for each' @(@{ 'T.C.A' = $fail }, @{ 'T.C.B' = $fail }) @(@{ 'T.C.A' = $pass }, @{ 'T.C.B' = $pass }) $true @('T.C.A', 'T.C.B') 2
    Test-Case 'one passes and one fails again: red, and the first is still said' @(@{ 'T.C.A' = $fail }, @{ 'T.C.B' = $fail }) @(@{ 'T.C.A' = $pass }, @{ 'T.C.B' = $fail }) $false @('T.C.A') 2
    Test-Case 'five are run again' @([ordered]@{ 'T.C.A' = $fail; 'T.C.B' = $fail; 'T.C.C' = $fail; 'T.C.D' = $fail; 'T.C.E' = $fail }) `
        @(@{ 'T.C.A' = $pass }, @{ 'T.C.B' = $pass }, @{ 'T.C.C' = $pass }, @{ 'T.C.D' = $pass }, @{ 'T.C.E' = $pass }) $true @('T.C.A', 'T.C.B', 'T.C.C', 'T.C.D', 'T.C.E') 5
    Test-Case 'six are not, over both parts' @(@{ 'T.C.A' = $fail; 'T.C.B' = $fail; 'T.C.C' = $fail }, @{ 'T.C.D' = $fail; 'T.C.E' = $fail; 'T.C.F' = $fail }) @() $false @() 0
    Test-Case 'a crash of the test host beside a failed test' @(@{ 'T.C.A' = $fail }) @(@{ 'T.C.A' = $pass }) $false @() 0 'The active test run was aborted. Reason: Test host process crashed'
    Test-Case 'a clean-up that failed beside a failed test' @(@{ 'T.C.A' = $fail }) @(@{ 'T.C.A' = $pass }) $false @() 0 '[xUnit.net 00:00:09.01] [Test Class Cleanup Failure (T.C)] System.Exception'
    Test-Case 'a run that ended badly with no failed test' @(@{ 'T.C.A' = $pass }) @() $false @() 0 -codes @(1)
    Test-Case 'a failed test in a run that ended well' @(@{ 'T.C.A' = $fail }) @() $false @() 0 -codes @(0)
    Test-Case 'no results at all: a build fault' @(@{ 'T.C.A' = $fail }) @() $false @() 0 -NoFile
    Test-Case 'a row of a theory, by its whole name' @([ordered]@{ 'T.C.A(x: "<1>")' = $fail; 'T.C.A(x: "2")' = $pass }) @([ordered]@{ 'T.C.A(x: "<1>")' = $pass; 'T.C.A(x: "2")' = $pass }) $true @('T.C.A(x: "<1>")') 1
    Test-Case 'another row fails: once more, and both are said' @([ordered]@{ 'T.C.A(x: 1)' = $fail; 'T.C.A(x: 2)' = $pass }) `
        @([ordered]@{ 'T.C.A(x: 1)' = $pass; 'T.C.A(x: 2)' = $fail }, [ordered]@{ 'T.C.A(x: 1)' = $pass; 'T.C.A(x: 2)' = $pass }) $true @('T.C.A(x: 1)', 'T.C.A(x: 2)') 2
    Test-Case 'the other row fails again: red' @([ordered]@{ 'T.C.A(x: 1)' = $fail; 'T.C.A(x: 2)' = $pass }) `
        @([ordered]@{ 'T.C.A(x: 1)' = $pass; 'T.C.A(x: 2)' = $fail }, [ordered]@{ 'T.C.A(x: 1)' = $pass; 'T.C.A(x: 2)' = $fail }) $false @() 2
    Test-Case 'a third row fails only in the last try: red' @([ordered]@{ 'T.C.A(x: 1)' = $fail; 'T.C.A(x: 2)' = $pass; 'T.C.A(x: 3)' = $pass }) `
        @([ordered]@{ 'T.C.A(x: 1)' = $pass; 'T.C.A(x: 2)' = $fail; 'T.C.A(x: 3)' = $pass }, [ordered]@{ 'T.C.A(x: 1)' = $pass; 'T.C.A(x: 2)' = $pass; 'T.C.A(x: 3)' = $fail }) $false @() 2
    $rows = [ordered]@{}; $worse = [ordered]@{}; 1..6 | ForEach-Object { $rows["T.C.A(x: $_)"] = $pass; $worse["T.C.A(x: $_)"] = $fail }
    $rows['T.C.A(x: 0)'] = $fail; $worse['T.C.A(x: 0)'] = $pass
    Test-Case 'six more rows fail when it is run again: too many' @($rows) @($worse, @{ 'T.C.A(x: 0)' = $pass }) $false @() 1
    Test-Case 'no results of the second run: once more' @(@{ 'T.C.A' = $fail }) @($null, @{ 'T.C.A' = $pass }) $true @('T.C.A') 2
    Test-Case 'skipped twice is not passed' @(@{ 'T.C.A' = $fail }) @(@{ 'T.C.A' = $skip }, @{ 'T.C.A' = $skip }) $false @() 2
    Test-Case 'a filter that finds nothing is not passed' @(@{ 'T.C.A' = $fail }) @(@{ 'T.C.B' = $pass }, @{ 'T.C.B' = $pass }) $false @() 2

    # the step that says them is red when one is missing
    $ran++
    $dir = Join-Path $temp 'lost'; New-Item -ItemType Directory -Force $dir | Out-Null
    Set-Content (Join-Path $dir 'flakes.json') '[{"name":"T.C.A","message":"m","stack":"s","output":"","log":"rerun-1.trx"}]'
    try { & $script -Record -Expect 2 -Results $dir -Job 'a job' | Out-Null; $bad++; 'FAIL a flake that is not said passes' } catch { 'ok   a flake that is not said is red' }
}
finally { Remove-Item -Recurse -Force $temp -ErrorAction SilentlyContinue }
"$ran cases, $bad failed"
exit [int]($bad -gt 0)
