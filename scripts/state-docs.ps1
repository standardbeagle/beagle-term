#!/usr/bin/env pwsh
# The state documentation (docs/states/), generated from the state models in tests/Statewalk/models (driven against the
# daemon), models/window (driven against the window), models/browser and models/browser/acp (driven against the chat panels in a browser) and models/checked (checked alone) by statewalk. A page is named for its model, wherever it is.
#
#   tman state-docs              write every page and the index (docs/states/index.md)
#   tman state-docs -Check       write nothing; exit 1 when a page differs from what its model generates now
#
# A page is what the model says: its header comment, one Mermaid diagram per machine (`statewalk check`), what each state
# looks like from outside, the actions with their refusals and the rules (`statewalk contract`), and, for each variant the model
# declares, the shortest way its rule breaks without the protection. A model that fails its check, or a variant that does not
# break the rule it names, stops the run.
#
# Every page's first line records the model's hash and its own. StateDocsTests (fast gate) compares them without
# statewalk, so an edited model with its old page, or a page edited by hand, fails there. The index lists no models: a
# list in one file, generated or not, made every two branches that each added a model conflict there, and the queue
# could not merge either until someone merged by hand. GitHub's folder view and the docs site's sidebar list the pages.
# Needs statewalk on PATH: dotnet tool install -g Statewalk
[CmdletBinding()]
param([switch]$Check)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$root = Split-Path -Parent $PSScriptRoot
# Each directory of models, as the repository spells it.
$modelDirs = @('tests/Statewalk/models', 'tests/Statewalk/models/window', 'tests/Statewalk/models/browser', 'tests/Statewalk/models/browser/acp', 'tests/Statewalk/models/checked')
$pagesDir = Join-Path $root 'docs/states'
if (-not (Get-Command statewalk -ErrorAction SilentlyContinue)) {
    Write-Error 'statewalk is not on PATH: dotnet tool install -g Statewalk' -ErrorAction Continue
    exit 2
}
$temp = Join-Path ([IO.Path]::GetTempPath()) ('state-docs-' + [Guid]::NewGuid().ToString('N'))

function Read-Text([string]$path) { [IO.File]::ReadAllText($path).Replace("`r`n", "`n") }

function Get-Hash([string]$text) {
    $bytes = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text))
    [Convert]::ToHexString($bytes).ToLowerInvariant().Substring(0, 16)
}

# Text of a model, safe in Markdown: `<` starts no tag, outside code.
function Format-Text([string]$text) {
    $parts = $text -split '(`[^`]*`)'
    for ($i = 0; $i -lt $parts.Count; $i += 2) { $parts[$i] = $parts[$i].Replace('<', '&lt;').Replace('*', '\*') }
    -join $parts
}
function Format-Cell([string]$text) { (Format-Text $text).Replace('|', '\|').Replace("`n", ' ') }
function Format-Code([string]$text) { '`' + $text.Replace('|', '\|') + '`' }

# The model's leading comment, without its slashes.
function Get-Header([string]$source) {
    $lines = [Collections.Generic.List[string]]::new()
    foreach ($line in $source -split "`n") {
        if ($line -notmatch '^//') { break }
        $lines.Add(($line -replace '^// ?', ''))
    }
    $lines -join "`n"
}

# The models of a directory in ordinal order, the same on every OS.
function Get-Models([string]$directory) {
    $files = [IO.FileInfo[]]@(Get-ChildItem $directory -File -Filter '*.kdl')
    [Array]::Sort([string[]]@($files.BaseName), $files, [StringComparer]::Ordinal)
    $files
}

function Invoke-Statewalk([string]$command, [string]$model) {
    $arguments = @($command, $model, '--json')
    if ($command -eq 'check') { $arguments += @('--variants', '--out', $temp) }
    $json = (& statewalk @arguments 2>$null) -join "`n"
    if (-not $json) { throw "statewalk $command $model printed nothing (exit $LASTEXITCODE)" }
    $result = $json | ConvertFrom-Json
    if ($result.schema -like 'statewalk.error/*') { throw "statewalk $command ${model}: $($result.message)" }
    $result
}

# The contract says "every other X" for every machine-wide effect; only the acting machine has an "other".
function Format-Effect([string]$effect, [string]$machine) {
    if ($effect -notlike "every other $machine in *") { $effect = $effect -replace '^every other ', 'every ' }
    $effect.Replace('->', '→')
}

function Format-Refusal($refusal) {
    $text = Format-Code $refusal.code
    $when = @()
    if ($refusal.role) { $when += "for $($refusal.role)" }
    if ($refusal.from) { $when += 'when ' + (@($refusal.from) -join ', ') }
    if (-not $when -and $refusal.reason -eq 'guard') { $when += 'when its condition does not hold' }
    if ($when) { $text += ' ' + ($when -join ', ') }
    if ($refusal.text) { $text += ': "' + (Format-Cell $refusal.text) + '"' }
    $text
}

function Format-Page([string]$dir, [IO.FileInfo]$file, $contract, $explored, [string[]]$diagrams) {
    $name = $file.BaseName
    $md = [Collections.Generic.List[string]]::new()
    $md.Add("# States: $name")
    $md.Add('')
    $md.Add("Generated from [``$dir/$name.kdl``](../../$dir/$name.kdl) by ``tman state-docs``. Change the model, not this page.")
    $md.Add('')
    $md.Add((Format-Text (Get-Header (Read-Text $file.FullName))).TrimEnd())
    $md.Add('')
    $size = "$($explored.states) states reached, $($explored.steps) steps between them"
    $md.Add("statewalk explores every reachable combination of the machines below: $size.")
    for ($i = 0; $i -lt $contract.machines.Count; $i++) {
        $machine = $contract.machines[$i]
        $md.AddRange([string[]]@('', "## $($machine.name)", ''))
        $md.Add('In the model: ' + ((@($machine.instances) | ForEach-Object { Format-Code $_ }) -join ', ') + '.')
        $md.AddRange([string[]]@('', '```mermaid', $diagrams[$i].Trim(), '```', ''))
        $md.AddRange([string[]]@('| State | Seen from outside as |', '|---|---|'))
        foreach ($state in $machine.states) {
            $notes = @()
            if ($state.unborn) { $notes += 'not created yet' }
            if ($state.terminal) { $notes += 'may be the end' }
            $seen = if ($state.observe) { Format-Cell $state.observe } else { '(not stated in the model)' }
            if ($state.description) { $seen += '. ' + (Format-Cell $state.description) }
            if ($notes) { $seen += ' (' + ($notes -join ', ') + ')' }
            $md.Add("| $(Format-Code $state.name) | $seen |")
        }
        if ($machine.fields) {
            $md.AddRange([string[]]@('', '| Data | Type | Starts as | Seen from outside as |', '|---|---|---|---|'))
            foreach ($f in $machine.fields) {
                $md.Add("| $(Format-Code $f.name) | $($f.type) | $(Format-Cell "$($f.initial)") | $(Format-Cell "$($f.observe)") |")
            }
        }
        if ($machine.actions) {
            $md.AddRange([string[]]@('', '| Action | By | From → to | Only when | Also changes | Refused |', '|---|---|---|---|---|---|'))
            foreach ($a in $machine.actions) {
                $what = Format-Code $a.name
                if ($a.description) { $what += ': ' + (Format-Cell $a.description) }
                $moves = @($a.moves | ForEach-Object {
                    $move = "$($_.from) → $($_.to)"
                    if ($_.effects) { $move += ' (' + (Format-Cell ((@($_.effects) -join '; ').Replace('->', '→'))) + ')' }
                    $move
                }) -join '<br>'
                $when = if ($a.requires) { Format-Code $a.requires } else { '' }
                $also = @(@($a.effects) + @($a.data) | Where-Object { $_ } | ForEach-Object { Format-Cell (Format-Effect $_ $machine.name) })
                if ($a.clock) { $also += 'time passes: ' + (Format-Cell "$($a.clock | ConvertTo-Json -Compress -Depth 5)".Trim('"')) }
                $refused = @($a.refusals | Where-Object { $_ } | ForEach-Object { Format-Refusal $_ }) -join '<br>'
                $md.Add("| $what | $(@($a.roles) -join ', ') | $moves | $when | $($also -join '<br>') | $refused |")
            }
        }
        foreach ($rule in $machine.invariants) { $md.AddRange([string[]]@('', "Always, for each: ``$($rule.text)`` ($($rule.name)).")) }
    }
    if ($contract.invariants) {
        $md.AddRange([string[]]@('', '## What always holds', ''))
        foreach ($rule in $contract.invariants) { $md.Add("- ``$($rule.name)``: ``$($rule.text)``") }
    }
    if ($explored.variants) {
        $md.AddRange([string[]]@('', '## Without the protection', ''))
        $md.Add('The model declares what happens when a protection is taken out. statewalk finds the shortest way each of these goes wrong.')
    }
    foreach ($v in $explored.variants) {
        # Where a rule breaks and the model also gets stuck, the rule says more.
        $violation = @($v.violations | Where-Object { $_.kind -ne 'deadlock' -and $v.expect -contains $_.rule })[0]
        if (-not $violation) { $violation = @($v.violations | Where-Object { $_.kind -eq 'deadlock' })[0] }
        $rule = if ($violation.kind -eq 'deadlock') { 'deadlock' } else { $violation.rule }
        $md.AddRange([string[]]@('', "### $($v.name)", ''))
        if ($v.description) { $md.AddRange([string[]]@("$(Format-Text $v.description).", '')) }
        $n = 0
        foreach ($step in $violation.path) { $n++; $md.Add("$n. ``$step``") }
        $md.AddRange([string[]]@('', "That breaks ``$rule``, in ``$($violation.state)``."))
    }
    ($md -join "`n") + "`n"
}

function Add-Stamp([string]$source, [string]$modelHash, [string]$body) {
    "<!-- Generated by scripts/state-docs.ps1; do not edit. source $source $modelHash page $(Get-Hash $body) -->`n$body"
}

$pages = [ordered]@{}
try {
    New-Item -ItemType Directory -Path $temp | Out-Null
    foreach ($dir in $modelDirs) {
        $modelsDir = Join-Path $root $dir
        foreach ($file in Get-Models $modelsDir) {
            if ($pages.Contains("$($file.BaseName).md")) { throw "$dir/$($file.Name): another directory has a model of that name, and both would be docs/states/$($file.BaseName).md" }
            $explored = Invoke-Statewalk check $file.FullName
            if (-not $explored.ok) { throw "$($file.Name) does not pass statewalk check --variants; fix the model first" }
            $contract = Invoke-Statewalk contract $file.FullName
            $mermaid = Read-Text (@($explored.files) -like '*.mmd' | Select-Object -First 1)
            $diagrams = @($mermaid -split '(?m)^(?=stateDiagram-v2)' | Where-Object { $_.Trim() })
            if ($diagrams.Count -ne $contract.machines.Count) { throw "$($file.Name): $($diagrams.Count) diagrams for $($contract.machines.Count) machines" }
            $body = Format-Page $dir $file $contract $explored $diagrams
            $pages["$($file.BaseName).md"] = Add-Stamp "$dir/$($file.Name)" (Get-Hash (Read-Text $file.FullName)) $body
        }
    }
}
finally { Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue }

$index = @(
    '# States', '',
    'How the session server''s lifecycles work, state by state. Each page is generated from a statewalk model that is also',
    'a test: statewalk searches every state the model can reach, and a model with a driver is then run against the daemon''s own',
    'handlers, the window''s own code or the app in a browser, with each state compared after every step ([how](../../tests/Statewalk/README.md)). The page of such a model says what the product does.',
    'One whose text has a line that begins "Checked only:" or "Check and TLC only:" has no driver: its page says what the product should do, or, for a concept, what a design would do.', '',
    'Do not edit a page. Change the model in `tests/Statewalk/models` (or `models/window`, `models/browser`, `models/browser/acp`; `models/checked` has the models checked alone), run',
    '`tman state-docs`, and commit both. The fast gate',
    'fails when a page and its model are out of step.', '',
    'There is one page per model, named for it, in this folder: the folder''s listing (or the sidebar) is the index. A',
    'list of them here would be one file that every branch adding a model edits, so two of them could never merge alone.')
$pages['index.md'] = "<!-- Generated by scripts/state-docs.ps1; do not edit. -->`n" + ($index -join "`n") + "`n"

$existing = @(if (Test-Path $pagesDir) { Get-ChildItem $pagesDir -File | ForEach-Object Name })
$stale = @($existing | Where-Object { -not $pages.Contains($_) })
$differ = @($pages.Keys | Where-Object { $_ -notin $existing -or (Read-Text (Join-Path $pagesDir $_)) -cne $pages[$_] })
if ($Check) {
    foreach ($name in $differ) { Write-Host "docs/states/${name}: not what its model generates" }
    foreach ($name in $stale) { Write-Host "docs/states/${name}: no model generates it" }
    if ($differ -or $stale) { Write-Host 'Run `tman state-docs` and commit the pages.'; exit 1 }
    Write-Host "docs/states: $($pages.Count) pages match their models"
    exit 0
}
New-Item -ItemType Directory -Force -Path $pagesDir | Out-Null
foreach ($name in $differ) { [IO.File]::WriteAllText((Join-Path $pagesDir $name), $pages[$name], [Text.UTF8Encoding]::new($false)) }
foreach ($name in $stale) { Remove-Item -LiteralPath (Join-Path $pagesDir $name) }
Write-Host "docs/states: $($pages.Count) pages, $($differ.Count) written, $($stale.Count) removed"
