# Scripted demo / verification runs against the ALREADY-RUNNING dev servers: one video and
# trace per scenario, annotated step screenshots, report.html / report.pdf and results.json
# under demo-results/<timestamp>/. See tools/demo/README.md.
#
# Usage (prefer via tman, which also sweeps orphaned daemons):
#   tman demo --list
#   tman demo --all
#   tman demo --scenario wrong-tab-command --scenario escape-scoped-viewer --headed
#   tman demo --all --out demo-results/review --slowmo 150
#
# It never starts a server or a build: if the backend (:5280) or the frontend (:5273) is down
# it stops and names the tman command that starts it.
#
# No param() block on purpose (same as run-e2e.ps1): with `-File`, PowerShell would try to bind
# leading `--flag` arguments as parameter names. With no param block every argument lands in
# $args untouched and is forwarded verbatim.

$repo = Split-Path $PSScriptRoot -Parent
Set-Location $repo

# The runner resolves Playwright, typescript and ws from the E2E install — there is no second
# node_modules. launch.cjs sets this too; exporting it here covers anything node loads first.
$modules = Join-Path $repo 'tests\playwright\node_modules'
$env:NODE_PATH = if ($env:NODE_PATH) { "$modules$([IO.Path]::PathSeparator)$env:NODE_PATH" } else { $modules }

$node = (Get-Command node -ErrorAction SilentlyContinue)?.Source
if (-not $node) {
    Write-Host '[demo] node is not on PATH' -ForegroundColor Red
    exit 2
}

& $node (Join-Path $repo 'tools\demo\launch.cjs') @args
exit $LASTEXITCODE
