#!/usr/bin/env pwsh
# The type check of everything written in TypeScript: the app (svelte-check) and the browser tests (tsc).
#
#   tman check        this script; the `frontend` job of fast-checks.yml runs the same one
#
# One command for both, because they drifted: CI also checked the browser tests and `tman check` did not, so a change to a
# spec passed here and failed there. Playwright strips the specs' types and runs them, so nothing else checks them.
#
# Both checks run even when the first one fails: one run then shows every error. Each prints how long it took.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$failed = @()

function Invoke-Check([string]$Name, [scriptblock]$Run) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    & $Run
    $code = $LASTEXITCODE
    Write-Host ('{0}: {1} in {2:0.0}s' -f $Name, ($code -eq 0 ? 'ok' : "failed (exit $code)"), $watch.Elapsed.TotalSeconds)
    if ($code -ne 0) { $script:failed += $Name }
}

Invoke-Check 'app types' { pnpm --dir (Join-Path $repo 'src/BeagleTerm.Frontend') check }

Invoke-Check 'browser test types' {
    $specs = Join-Path $repo 'tests/playwright'
    # Up to date in about a second. --ignore-scripts: the package's install script downloads Chromium, which a type check
    # does not need.
    pnpm --dir $specs install --frozen-lockfile --ignore-scripts
    if ($LASTEXITCODE -eq 0) { pnpm --dir $specs typecheck }
}

if ($failed) {
    Write-Host "Type check failed: $($failed -join ', ')"
    exit 1
}
