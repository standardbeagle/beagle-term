# Run the tests that can see what you changed — the inner loop between an edit and `tman gate`.
#
#   tman affected                 # uncommitted changes (staged, unstaged, untracked); else HEAD's commit
#   tman affected -Since main     # everything since a ref
#   tman affected -List           # print the plan, run nothing
#   tman affected src/BeagleTerm.Core/PowerShell/HistoryFileReader.cs   # just these files
#
# .NET: every type declared in a changed .cs file is looked up in tests/BeagleTerm.Tests; the test
# classes in files that mention one run through `testf`. A test-tree helper (a file with no
# [Fact]/[Theory]) is followed one hop further, to the test files that use IT. Frontend: changed
# files go to `vitest related`, which follows the import graph itself.
#
# This is a narrowing, not a proof: a test that reaches the change only through DI, reflection or a
# wire message it never names is not selected. It is for the edit-run loop; `tman gate` is still
# the gate. Both halves are recorded by run-tests.ps1 under the label `affected`.
param(
    # Explicit files instead of asking git (repo-relative), as the remaining arguments.
    [Parameter(Position = 0, ValueFromRemainingArguments = $true)]
    [string[]]$Files,
    [string]$Since,
    [switch]$List,
    # Above this many test classes the selection is not narrow; say so instead of running it.
    [int]$MaxClasses = 200
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
Set-Location $repo

function Get-ChangedFiles {
    if ($Files) {
        $files = @($Files | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() -replace '\\', '/' })
    } elseif ($Since) {
        $files = @(git diff --name-only "$Since...HEAD") + @(git diff --name-only HEAD) + @(git ls-files --others --exclude-standard)
    } else {
        $files = @(git diff --name-only HEAD) + @(git ls-files --others --exclude-standard)
        if (-not ($files | Where-Object { $_ })) {
            Write-Host '[affected] no uncommitted changes; using the last commit' -ForegroundColor DarkGray
            $files = @(git diff --name-only 'HEAD~1..HEAD')
        }
    }
    @($files | Where-Object { $_ } | Sort-Object -Unique | Where-Object { Test-Path -LiteralPath $_ })
}

$changed = Get-ChangedFiles
if (-not $changed) { Write-Host '[affected] nothing changed'; exit 0 }

$typeDecl = [regex]'(?m)^\s*(?:(?:public|internal|private|protected|static|sealed|abstract|partial|readonly|file|unsafe)\s+)*(?:record\s+(?:class|struct)|class|record|struct|interface|enum)\s+([A-Za-z_]\w*)'
$testMarker = [regex]'\[(?:Fact|Theory|SkippableFact|SkippableTheory)\b'
function Get-Types([string]$text) { @($typeDecl.Matches($text) | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique) }

# ── .NET ─────────────────────────────────────────────────────────────────────────────────
$testRoot = 'tests/BeagleTerm.Tests'
$testFiles = [ordered]@{}
Get-ChildItem $testRoot -Recurse -Filter *.cs -File |
    Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } |
    ForEach-Object { $testFiles[([IO.Path]::GetRelativePath($repo, $_.FullName) -replace '\\', '/')] = [IO.File]::ReadAllText($_.FullName) }

$csChanged = @($changed | Where-Object { $_ -like '*.cs' })
$classes = [Collections.Generic.HashSet[string]]::new()
$seenTypes = [Collections.Generic.HashSet[string]]::new()
$broad = @()

# Which test files mention which of $types: one alternation regex, one pass per file. (Per-type
# regexes cost ~9s on a wide change; an identifier index built in PowerShell cost over a minute.)
function Find-Mentions([string[]]$types) {
    $hits = @{}
    if (-not $types) { return $hits }
    $re = [regex]('\b(?:' + (($types | ForEach-Object { [regex]::Escape($_) }) -join '|') + ')\b')
    foreach ($path in $testFiles.Keys) {
        foreach ($m in $re.Matches($testFiles[$path])) {
            if (-not $hits.ContainsKey($m.Value)) { $hits[$m.Value] = [Collections.Generic.HashSet[string]]::new() }
            [void]$hits[$m.Value].Add($path)
        }
    }
    $hits
}

# Hop 0: types declared in the changed files. A test file found is run; a helper found (no
# [Fact]/[Theory]) contributes its own types to hop 1, whose test files are run in turn.
$frontier = [Collections.Generic.List[string]]::new()
$direct = [Collections.Generic.List[string]]::new()
foreach ($f in $csChanged) {
    $norm = $f -replace '\\', '/'
    $text = if ($testFiles.Contains($norm)) { $testFiles[$norm] } else { [IO.File]::ReadAllText((Join-Path $repo $f)) }
    if ($testFiles.Contains($norm) -and $testMarker.IsMatch($text)) { $direct.Add($norm); continue }
    foreach ($t in Get-Types $text) { if ($seenTypes.Add($t)) { $frontier.Add($t) } }
}
foreach ($d in $direct) { foreach ($t in Get-Types $testFiles[$d]) { [void]$classes.Add($t) } }

foreach ($hop in 0, 1) {
    $hits = Find-Mentions $frontier.ToArray()
    $next = [Collections.Generic.List[string]]::new()
    foreach ($type in $hits.Keys) {
        if ($hits[$type].Count -gt 60) { $broad += "$type ($($hits[$type].Count) test files)" }
        foreach ($path in $hits[$type]) {
            $text = $testFiles[$path]
            if ($testMarker.IsMatch($text)) {
                foreach ($t in Get-Types $text) { [void]$classes.Add($t) }
            } elseif ($hop -eq 0) {
                foreach ($t in Get-Types $text) { if ($seenTypes.Add($t)) { $next.Add($t) } }
            }
        }
    }
    $frontier = $next
}

# ── Frontend ─────────────────────────────────────────────────────────────────────────────
$feDir = 'src/BeagleTerm.Frontend'
$feChanged = @($changed | Where-Object { $_ -like "$feDir/src/*" -and $_ -match '\.(ts|js|svelte)$' })
$feConfig = @($changed | Where-Object { $_ -like "$feDir/*" -and $_ -match '(package\.json|vite\.config|vitest\.config|tsconfig)' })

# ── Plan ─────────────────────────────────────────────────────────────────────────────────
$e2eChanged = @($changed | Where-Object { $_ -like 'tests/playwright/tests/*.spec.ts' })
$buildChanged = @($changed | Where-Object { $_ -match '\.(csproj|props|targets)$|packages\.lock\.json$' })

Write-Host ("[affected] {0} changed file(s): {1} .cs, {2} frontend" -f $changed.Count, $csChanged.Count, $feChanged.Count) -ForegroundColor Cyan
Write-Host ("[affected] .NET: {0} test class(es)" -f $classes.Count) -ForegroundColor Cyan
if ($broad) { Write-Host "[affected] widely used: $($broad -join ', ')" -ForegroundColor Yellow }
if ($buildChanged) { Write-Host "[affected] build files changed ($($buildChanged -join ', ')): run tman gate" -ForegroundColor Yellow }
if ($feConfig) { Write-Host "[affected] frontend config changed ($($feConfig -join ', ')): run tman vitest" -ForegroundColor Yellow }
foreach ($s in $e2eChanged) { Write-Host "[affected] E2E spec changed: tman e2e1 $($s -replace '^tests/playwright/', '')" -ForegroundColor Yellow }

if ($classes.Count -gt $MaxClasses) {
    Write-Host "[affected] $($classes.Count) test classes is not a narrow selection: run tman gate" -ForegroundColor Yellow
    exit 3
}

# Same exclusions as the gate for what cannot run here (Live hosts, SSH fixtures, perf probes);
# Integration-category tests of the affected code DO run — they are the ones that see it.
$filter = $null
if ($classes.Count -gt 0) {
    $names = @($classes | Sort-Object)
    $filter = '(' + (($names | ForEach-Object { "FullyQualifiedName~.$_." }) -join '|') + ')&Category!=Live&Category!=SshIntegration&Category!=Perf'
    Write-Host ('  ' + ($names -join ' ')) -ForegroundColor DarkGray
}
if ($feChanged) { Write-Host "[affected] vitest related: $($feChanged -join ' ')" -ForegroundColor Cyan }

if ($List) { if ($filter) { Write-Host "`nfilter: $filter" }; exit 0 }

$exit = 0
if ($filter) {
    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'run-tests.ps1') dotnet affected test 'tests/BeagleTerm.Tests/' --filter $filter
    if ($LASTEXITCODE -ne 0) { $exit = $LASTEXITCODE }
}
if ($feChanged) {
    $abs = @($feChanged | ForEach-Object { (Resolve-Path $_).Path })
    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'run-tests.ps1') vitest affected --dir $feDir exec vitest related --run --passWithNoTests @abs
    if ($LASTEXITCODE -ne 0 -and $exit -eq 0) { $exit = $LASTEXITCODE }
}
if (-not $filter -and -not $feChanged) { Write-Host '[affected] no unit tests reach these changes' }
exit $exit
