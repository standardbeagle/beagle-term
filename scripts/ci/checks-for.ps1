#!/usr/bin/env pwsh
# Which checks a change needs, from scripts/ci/checks.txt.
#
#   checks-for.ps1 -PathsFrom files.txt   the names of the checks that apply to these paths, one a line (the workflows)
#   checks-for.ps1 -RulesFilter           the `dotnet test` filter of the rules over the whole tree (hygiene.yml)
#   & checks-for.ps1 -Paths $files        every check as an object: Name, Applies, Run, Needs, Left (scripts/test-affected.ps1)
#
# Anything it cannot read is an error, never a shorter answer: a workflow then runs everything.
[CmdletBinding(DefaultParameterSetName = 'Objects')]
param(
    [Parameter(ParameterSetName = 'Objects', Mandatory)][AllowEmptyCollection()][string[]]$Paths,
    [Parameter(ParameterSetName = 'Names', Mandatory)][string]$PathsFrom,
    [Parameter(ParameterSetName = 'Filter', Mandatory)][switch]$RulesFilter
)

$ErrorActionPreference = 'Stop'
$checks = [ordered]@{}
$n = 0
foreach ($line in [IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'checks.txt'))) {
    $n++
    if ($line -match '^\s*(#|$)') { continue }
    $kind, $name, $rest = $line.Trim() -split '\s+', 3
    if ($kind -ceq 'decides') { continue }
    if ($kind -ceq 'check' -and -not $checks.Contains($name)) {
        $checks[$name] = [pscustomobject]@{ Name = $name; Applies = $false; When = @(); Tests = ''; Run = ''; Needs = ''; Left = '' }
        continue
    }
    if (-not $rest -or $kind -cnotin 'when', 'tests', 'run', 'needs', 'left' -or -not $checks.Contains($name)) {
        throw "scripts/ci/checks.txt line ${n}: cannot read '$line'"
    }
    if ($kind -ceq 'when') { $checks[$name].When += $rest -split '\s+' } else { $checks[$name].$kind = $rest }
}
if ($checks.Count -eq 0) { throw 'scripts/ci/checks.txt names no check' }

if ($RulesFilter) {
    $scans = @([IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'dotnet-suite-reads.txt')) |
        Where-Object { $_ -match '^scan\s+\S+\s+(\S+)' } | ForEach-Object { ".$($Matches[1])" })
    $rules = @($checks.Values.Tests | Where-Object { $_ })
    if (-not $scans -or -not $rules) { throw 'no scan line in dotnet-suite-reads.txt, or no tests line in checks.txt' }
    (@($rules + $scans) | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
    exit 0
}

if ($PathsFrom) { $Paths = @([IO.File]::ReadAllLines((Resolve-Path -LiteralPath $PathsFrom)) | Where-Object { $_ }) }
foreach ($check in $checks.Values) {
    $check.Applies = -not $check.When -or [bool]($Paths | Where-Object { $path = $_; $check.When | Where-Object { $path -clike $_ } })
}
if ($PathsFrom) { $checks.Values | Where-Object Applies | ForEach-Object Name } else { $checks.Values }
