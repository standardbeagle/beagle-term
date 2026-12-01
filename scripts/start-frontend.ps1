# Start the Vite dev server for one E2E lane: its own port, proxying /ws, /session-file and
# /plugins to its own backend (vite.config.ts reads BACKEND_PORT). Lane 0 is the plain `frontend`
# alias (5273 -> 5280); lane N is 5273+N -> 5280+N (tests/playwright/fixtures/lanes.ts).
#
# Binds 127.0.0.1 on purpose, as the `frontend` alias does: bare `pnpm dev` binds ::1 and the
# specs' http://127.0.0.1:<port> then reaches nothing (AGENTS.md).
#
# Usage: ./scripts/start-frontend.ps1 -Port 5274 -BackendPort 5281

param(
    [int]$Port = 5273,
    [int]$BackendPort = 5280
)

$env:BACKEND_PORT = "$BackendPort"
# Its own optimizer cache (vite.config.ts): lanes start together, and a shared node_modules/.vite
# rewritten by two servers at once serves one of them 504 "Outdated Optimize Dep".
if ($Port -ne 5273) { $env:BEAGLE_VITE_CACHE_DIR = "node_modules/.vite-$Port" }
Write-Host "Frontend on 127.0.0.1:$Port, proxying to the backend on :$BackendPort" -ForegroundColor Gray
pnpm --dir ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\src\BeagleTerm.Frontend'))) dev --host 127.0.0.1 --port $Port
exit $LASTEXITCODE
