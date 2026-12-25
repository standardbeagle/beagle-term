# The Windows .NET suite in shards that run at the same time on different machines (dotnet-tests.yml test-shard).
#
#   test-shards.ps1 -Shard 2 -Part gate -Settings out.runsettings   the filter of one shard's part, as run settings
#   test-shards.ps1 -Verify -List tests.txt -Results dir   every listed test ran in exactly one shard: fails otherwise
#   test-shards.ps1 -Plan a.trx,b.trx [-Shards 4]          writes test-shards.txt from measured class times
#
# A shard runs two parts, each in a process of its own: its share of the fast gate (.tman.kdl's `gate` filter: change both
# together), then its share of the rest. The suite has process-wide state, and the integration tests leave work running behind them:
# in one process with them, PerfTraceGrowthTests counted three samples of theirs (2026-12-22).
#
# test-shards.txt gives a shard to each class or namespace that takes time, one `<shard> <prefix>` a line; the longest prefix that
# matches a test decides, and what no line names is in shard 1. So a new test always runs, without an edit here. The filters are
# each other's complement by construction, and -Verify checks it on every run against the build's own list of tests: a shard that
# lost a test, or ran one twice, is a red `test`.
#
# A class in a DisableParallelization collection runs alone in its process, so it costs its whole time; any other shares the
# threads. -Plan weighs them so, and gives the longest one left to the shard that then ends first.
param(
    [int]$Shard,
    [ValidateSet('gate', 'rest')][string]$Part,
    [string]$Settings,
    [switch]$Verify,
    [string]$List,
    [string]$Results,
    [string]$Ended = 'success',     # what the shards ended as
    [string[]]$Plan,
    [int]$Shards = 4,
    [string]$Map = (Join-Path $PSScriptRoot 'test-shards.txt')
)
$ErrorActionPreference = 'Stop'
$suite = 'Category!=Live&Category!=Perf'     # what `tman test` runs
$outside = 'Category=SshIntegration|Category=Integration|FullyQualifiedName~.Integration.|FullyQualifiedName~.SessionServer.|FullyQualifiedName~.Acp.|FullyQualifiedName~.PowerShell.Git.|FullyQualifiedName~ExecuteAsync_AddsToHistory'
$parts = @{
    rest = "($outside)"
    # every term the other way round, so the two parts are the whole suite and share nothing
    gate = '(' + (($outside -split '\|' | ForEach-Object { if ($_ -match '~') { $_ -replace '~', '!~' } else { $_ -replace '=', '!=' } }) -join '&') + ')'
}

function Read-Map {
    foreach ($line in Get-Content $Map) {
        if ($line -match '^\s*(\d+)\s+(\S+)') { [pscustomobject]@{ Shard = [int]$Matches[1]; Prefix = $Matches[2] } }
    }
}

# `~` is "contains": a prefix starts at BeagleTerm.Tests. and ends with a dot, so it names one class or namespace.
function Get-Filter([int]$n) {
    $rows = @(Read-Map)
    $terms = foreach ($r in $rows | Where-Object Shard -eq $n) {
        $inner = @($rows | Where-Object { $_.Shard -ne $n -and $_.Prefix -ne $r.Prefix -and $_.Prefix.StartsWith($r.Prefix) })
        '(' + ((@("FullyQualifiedName~$($r.Prefix)") + @($inner | ForEach-Object { "FullyQualifiedName!~$($_.Prefix)" })) -join '&') + ')'
    }
    if ($n -eq 1) {
        # everything no line names, plus the lines of shard 1 inside another shard's namespace
        $rest = '(' + ((@($rows | Where-Object Shard -ne 1 | ForEach-Object { "FullyQualifiedName!~$($_.Prefix)" })) -join '&') + ')'
        $terms = @($rest) + @($terms)
    }
    if (-not $terms) { throw "no line of $Map names shard $n" }
    if (-not $Part) { throw '-Part gate or -Part rest' }
    "($suite)&$($parts[$Part])&($($terms -join '|'))"
}

function Read-Trx([string]$path) {
    $x = [xml]::new(); $x.Load((Resolve-Path $path).Path)
    $class = @{}
    foreach ($u in $x.TestRun.TestDefinitions.UnitTest) { $class[$u.id] = $u.TestMethod.className }
    foreach ($r in $x.TestRun.Results.UnitTestResult) {
        [pscustomobject]@{ Class = $class[$r.testId]; Name = $r.testName; Outcome = $r.outcome
            Seconds = if ($r.duration) { [timespan]::Parse($r.duration).TotalSeconds } else { 0.0 } }
    }
}

if ($Plan) {
    $Plan = $Plan -split ','      # pwsh -File hands a comma list over as one string
    $tests = Join-Path $PSScriptRoot '../../tests/BeagleTerm.Tests'
    $alone = @{}; $serial = @{}
    $sources = Get-ChildItem $tests -Recurse -Filter *.cs | Where-Object FullName -notmatch '[\\/](bin|obj)[\\/]'
    $texts = foreach ($f in $sources) { Get-Content $f -Raw }
    foreach ($t in $texts) {
        foreach ($m in [regex]::Matches($t, '(?s)CollectionDefinition\((?:"([^"]+)"|\w+),\s*DisableParallelization\s*=\s*true\)\]\s*(?:public|internal)\s+(?:sealed\s+|static\s+)*class\s+(\w+)')) {
            $serial[$(if ($m.Groups[1].Value) { $m.Groups[1].Value } else { $m.Groups[2].Value })] = $true
        }
    }
    foreach ($t in $texts) {
        $ns = [regex]::Match($t, '(?m)^namespace\s+([\w.]+)').Groups[1].Value
        foreach ($m in [regex]::Matches($t, '(?s)\[Collection\((?:"([^"]+)"|(\w+)(?:\.Name)?)\)\](?:\s*\[[^\]]*\])*\s*(?:public|internal)\s+(?:sealed\s+|partial\s+|abstract\s+)*class\s+(\w+)')) {
            $c = if ($m.Groups[1].Value) { $m.Groups[1].Value } else { $m.Groups[2].Value }
            if ($serial[$c]) { $alone["$ns.$($m.Groups[3].Value)"] = $true }
        }
    }
    # A shard takes: what runs alone, one after another, then the rest over the threads (two are gained on a two-core
    # runner), but never less than its longest class, whose tests run one after another too.
    $time = { param($a, $p, $l) $a + [Math]::Max($p / 2, $l) }
    $solo = [double[]]::new($Shards + 1); $shared = [double[]]::new($Shards + 1); $longest = [double[]]::new($Shards + 1)
    $lines = [System.Collections.Generic.List[string]]::new()
    $classes = $Plan | ForEach-Object { Read-Trx $_ } | Group-Object Class | ForEach-Object {
        [pscustomobject]@{ Name = $_.Name; Seconds = ($_.Group | Measure-Object Seconds -Sum).Sum; Alone = [bool]$alone[$_.Name] } }
    # Classes under three seconds are too many to name, and together a quarter of the time: they go by their namespace, whose line
    # a class's own line overrides.
    $classes = @($classes | Where-Object Seconds -ge 3) + @($classes | Where-Object Seconds -lt 3 |
        Group-Object { ($_.Name -split '\.')[0..2] -join '.' } | Where-Object { ($_.Name -split '\.').Count -eq 3 -and $_.Group[0].Name -ne $_.Name } | ForEach-Object {
            [pscustomobject]@{ Name = $_.Name; Seconds = ($_.Group | Measure-Object Seconds -Sum).Sum; Alone = $false; Many = $true } })
    foreach ($c in $classes | Sort-Object Seconds -Descending) {
        $n = 0; $best = [double]::MaxValue
        for ($i = 1; $i -le $Shards; $i++) {
            $t = if ($c.Alone) { & $time ($solo[$i] + $c.Seconds) $shared[$i] $longest[$i] }
                else { & $time $solo[$i] ($shared[$i] + $c.Seconds) ([Math]::Max($longest[$i], $(if ($c.Many) { 0 } else { $c.Seconds }))) }
            if ($t -lt $best) { $n = $i; $best = $t }
        }
        if ($c.Alone) { $solo[$n] += $c.Seconds } else { $shared[$n] += $c.Seconds; if (-not $c.Many) { $longest[$n] = [Math]::Max($longest[$n], $c.Seconds) } }
        $lines.Add(('{0} {1}.  # {2:n0}s{3}' -f $n, $c.Name, $c.Seconds, $(if ($c.Alone) { ' alone' } elseif ($c.Many) { ' of small classes' } else { '' })))
    }
    $head = @('# Which shard runs what (test-shards.ps1, which writes this file with -Plan; a hand edit is fine too).',
        '# <shard> <prefix, ending in a dot>. What no line names is in shard 1. The seconds are its tests, summed.')
    Set-Content $Map ($head + ($lines | Sort-Object { [int]($_ -split ' ')[0] }))
    for ($i = 1; $i -le $Shards; $i++) { 'shard {0}: {1:n0}s' -f $i, (& $time $solo[$i] $shared[$i] $longest[$i]) }
    return
}

if ($Verify) {
    # The build's list and the results name a test alike up to its arguments: a theory's data may print differently, or be made
    # when it runs, so tests are compared by method and by how many of each there are.
    # (?s): an argument may print with line breaks
    $method = { param($n) ($n -replace '(?s)\(.*$', '').Trim() }
    $want = [System.Collections.Generic.HashSet[string]]::new(); $rowsListed = @{}; $rowsRan = @{}
    foreach ($l in Get-Content $List) { if ($l -match '^\s+(BeagleTerm\.Tests\.\S.*)$') { $m = & $method $Matches[1]; [void]$want.Add($m); $rowsListed[$m]++ } }
    if ($want.Count -lt 1000) { throw "$List names $($want.Count) tests: not the suite's list" }
    $files = @(Get-ChildItem $Results -Recurse -Filter 'shard-*.trx' -ErrorAction SilentlyContinue)     # no shard uploaded any: no folder
    $expect = 2 * $Shards     # a gate and a rest part of each
    if ($files.Count -lt $expect -and $Ended -ne 'success') {
        "::warning::$($files.Count) result files of ${expect}: a shard ended without results, so what ran cannot be checked (that shard is red)"
        return
    }
    if ($files.Count -ne $expect) { throw "$($files.Count) result files of ${expect}: $($files.Name -join ', ')" }
    $where = @{}; $ran = [System.Collections.Generic.HashSet[string]]::new(); $twice = @(); $total = 0; $outcomes = @{}
    foreach ($f in $files) {
        $rows = @(Read-Trx $f.FullName)
        '{0}: {1} tests, {2:n0}s summed' -f $f.BaseName, $rows.Count, ($rows | Measure-Object Seconds -Sum).Sum | Out-Host
        $total += $rows.Count
        foreach ($r in $rows) {
            $m = & $method $r.Name
            [void]$ran.Add($m); $rowsRan[$m]++; $outcomes[$r.Outcome]++
            if ($where.ContainsKey($m) -and $where[$m] -ne $f.BaseName) { $twice += $m }
            $where[$m] = $f.BaseName
        }
    }
    # fewer rows than listed: a theory lost some of its data
    $lost = @($want | Where-Object { [int]$rowsRan[$_] -lt $rowsListed[$_] } | ForEach-Object { "$_ ($([int]$rowsRan[$_]) of $($rowsListed[$_]))" })
    $extra = @($ran | Where-Object { -not $want.Contains($_) })
    "$total tests in $($files.Count) shards, $($ran.Count) methods of $($want.Count) listed; $(($outcomes.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Name) $($_.Value)" }) -join ', ')"
    foreach ($l in $lost | Select-Object -First 20) { "::error::no shard ran $l" }
    foreach ($l in $extra | Select-Object -First 20) { "::error::a shard ran $l, which the build did not list" }
    foreach ($l in $twice | Sort-Object -Unique | Select-Object -First 20) { "::error::two shards ran $l" }
    if ($lost -or $extra -or $twice) { exit 1 }
    return
}

$filter = [System.Security.SecurityElement]::Escape((Get-Filter $Shard))
Set-Content $Settings "<?xml version=`"1.0`" encoding=`"utf-8`"?>`n<RunSettings><RunConfiguration><TestCaseFilter>$filter</TestCaseFilter></RunConfiguration></RunSettings>"
"shard $Shard $Part : $($filter.Length) characters of filter in $Settings"
