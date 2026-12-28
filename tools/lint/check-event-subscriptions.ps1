# check-event-subscriptions.ps1 — PowerShell port of check-event-subscriptions.sh
# See check-event-subscriptions.sh and .claude/rules/event-subscriptions.md.
#
# Usage:
#   pwsh tools/lint/check-event-subscriptions.ps1
#   pwsh tools/lint/check-event-subscriptions.ps1 -Inventory   # readable callsite dump
#   pwsh tools/lint/check-event-subscriptions.ps1 -Keys        # regen-ready allowlist keys
#
# Allowlist keys are `<relpath>::<normalized-subscription-text>` — NOT line
# numbers. Line numbers drift on unrelated edits and produce false CI failures /
# silent misses; the normalized subscription text is stable across line shifts.
# See event-subscription-allowlist.txt for the format.

param([switch]$Inventory, [switch]$Keys)

$ErrorActionPreference = 'Stop'
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Resolve-Path (Join-Path $scriptDir '../..')
Set-Location $repoRoot

$allowlistPath = Join-Path $scriptDir 'event-subscription-allowlist.txt'
# Also catch `.Event += (` param-lambda subscriptions, not just `+= identifier`.
# The regex is character-for-character the .sh PATTERN (with [[:space:]] as \s) so the two
# scripts flag the same set: `\w` would also match a leading digit, and `[\w(]` a digit after
# `+=`, neither of which the .sh version accepts. The member name must start with a LETTER:
# a `_`-prefixed member is a private field by convention (events are PascalCase), so
# `other._dropped += _dropped` is counter arithmetic, not a subscription.
$pattern = '\.[A-Za-z][A-Za-z0-9_]*\s*\+=\s*[A-Za-z_(]'

# Tracker wrappers have `() =>` BEFORE the `+=` (`() => X.Event += h`). Only THOSE are
# skipped — a bare `X.Event += () => Refresh()` (handler lambda, `+=` first) is still
# inspected. Matching any line containing `() =>` skipped those, which the .sh did not.
#
# rg honours .gitignore and so never sees src/**/bin and src/**/obj; Get-ChildItem -Recurse
# does, and generated sources under obj/ (e.g. regex/source-generator output) would be flagged
# here and nowhere else. Exclude them explicitly.
$rawMatches = Get-ChildItem -Path src -Recurse -Filter *.cs |
    Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } |
    Select-String -Pattern $pattern |
    Where-Object { $_.Line -notmatch '\(\) =>.*\+=' }

$repoPrefix = (Resolve-Path .).Path + [IO.Path]::DirectorySeparatorChar

$entries = $rawMatches | ForEach-Object {
    $rel = $_.Path.Replace($repoPrefix, '').Replace('\', '/')
    # Normalize: trim + collapse internal whitespace so indentation / reflow
    # never changes the key. Path uses forward slashes on every platform.
    $norm = ($_.Line.Trim() -replace '\s+', ' ')
    [pscustomobject]@{
        Key  = "${rel}::${norm}"
        Line = "${rel}:$($_.LineNumber):$($_.Line.TrimStart())"
    }
}

if ($Inventory) {
    $entries | ForEach-Object { $_.Line }
    ""
    "Total callsites: $($entries.Count)"
    exit 0
}

if ($Keys) {
    # Deterministic, de-duplicated key list for regenerating the allowlist.
    # Ordinal (byte-order) sort so the output is identical to the .sh
    # `--keys` mode (`LC_ALL=C sort -u`), not culture/case-insensitive.
    $unique = [System.Collections.Generic.SortedSet[string]]::new(
        [string[]]($entries | ForEach-Object { $_.Key }),
        [System.StringComparer]::Ordinal)
    $unique | ForEach-Object { $_ }
    exit 0
}

# Allowlist key = everything before the first `  #` (two-space + hash) rationale
# delimiter, trimmed. Normalized keys never contain a literal `  #`, so this is
# unambiguous even though keys contain spaces.
$allowed = @()
if (Test-Path $allowlistPath) {
    $allowed = @(Get-Content $allowlistPath |
        Where-Object { $_ -notmatch '^\s*#' -and $_ -match '\S' } |
        ForEach-Object {
            $idx = $_.IndexOf('  #')
            $key = if ($idx -ge 0) { $_.Substring(0, $idx) } else { $_ }
            $key.Trim()
        })
}

$violations = @($entries | Where-Object { $allowed -notcontains $_.Key } |
    Select-Object -Property Line -Unique)

# An entry that matches no callsite is stale: the code it excused was fixed, moved or renamed.
# Left in place it only grows the list and can silently excuse a NEW subscription that happens
# to reuse the text. The list may only shrink, so a stale entry fails like a violation (the
# test-hygiene allowlist works the same way).
$liveKeys = @($entries | ForEach-Object { $_.Key })
$stale = @($allowed | Where-Object { $liveKeys -notcontains $_ })

$failed = $false
if ($violations.Count -gt 0) {
    Write-Host "ERROR: Unguarded event subscriptions found outside allowlist." -ForegroundColor Red
    Write-Host "       A publisher that outlives its subscriber keeps it: after each reconnect the"
    Write-Host "       event is handled once more, and the old listener is never freed."
    Write-Host "       Wrap them with EventSubscriptionTracker.Track(subscribe, unsubscribe)."
    Write-Host "       An entry whose text you changed is updated in place in"
    Write-Host "       tools/lint/event-subscription-allowlist.txt; the list does not grow."
    Write-Host ""
    $violations | ForEach-Object { Write-Host $_.Line }
    $failed = $true
}

if ($stale.Count -gt 0) {
    if ($failed) { Write-Host "" }
    Write-Host "ERROR: Stale allowlist entries match no callsite. Delete them from" -ForegroundColor Red
    Write-Host "       tools/lint/event-subscription-allowlist.txt:"
    Write-Host ""
    $stale | ForEach-Object { Write-Host $_ }
    $failed = $true
}

# The list's ceiling, as in the .sh: more entries fail, and so do fewer until the number is lowered.
$ceiling = @(if (Test-Path $allowlistPath) {
    Select-String -CaseSensitive -Path $allowlistPath -Pattern '^# max-entries: ([0-9]{1,6})\s*$' | ForEach-Object { [int]$_.Matches[0].Groups[1].Value }
})
if ($ceiling.Count -ne 1) {
    Write-Host "ERROR: tools/lint/event-subscription-allowlist.txt needs exactly one '# max-entries: N' line." -ForegroundColor Red
    $failed = $true
}
elseif ($allowed.Count -gt $ceiling[0]) {
    Write-Host "ERROR: The allowlist holds $($allowed.Count) entries and may hold $($ceiling[0]). It only shrinks:" -ForegroundColor Red
    Write-Host "       wrap the new subscription with EventSubscriptionTracker.Track(subscribe, unsubscribe)."
    $failed = $true
}
elseif ($allowed.Count -lt $ceiling[0]) {
    Write-Host "ERROR: The allowlist shrank to $($allowed.Count) entries. Lower its max-entries line from $($ceiling[0]) to $($allowed.Count)." -ForegroundColor Red
    $failed = $true
}

if ($failed) { exit 1 }

$callsiteCount = $entries.Count
Write-Host "OK: all $callsiteCount event subscription callsites are either tracker-guarded or allowlisted." -ForegroundColor Green
exit 0
