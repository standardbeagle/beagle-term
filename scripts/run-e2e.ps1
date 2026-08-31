# Playwright E2E against the ALREADY-RUNNING dev servers.
#
# Usage (prefer via tman, which also sweeps orphaned daemons):
#   tman e2e                                  # full suite
#   tman e2e1 -- tests/pty.spec.ts            # one spec
#   tman e2e1 -- --grep "keeps its cwd"       # filtered
#
# Any arguments are forwarded verbatim to `playwright test`.
#
# BEAGLE_SKIP_SESSION_SERVER_BUILD bypasses the pre-existing global-setup NU1403 —
# the backend is already built from current source. BASE_URL pins IPv4 so `localhost`
# does not resolve to ::1 (Vite binds IPv6 too, and the mismatch shows up as a
# connection refused that looks like a dead frontend).
#
# No param() block on purpose: with `-File`, PowerShell would try to bind leading
# `--flag` arguments as parameter names ("A positional parameter cannot be found..."),
# which breaks forwarding things like `--grep "..."`. With no param block every
# argument lands in $args untouched.

$env:BEAGLE_SKIP_SESSION_SERVER_BUILD = 'true'
$env:BASE_URL = 'http://127.0.0.1:5273'

$repo = Split-Path $PSScriptRoot -Parent

# The Claude specs gate on BEAGLE_CLAUDE_PATH — it is how they know a deterministic CLI is
# in place rather than a real, possibly unauthenticated, `claude`. The value must match what
# `backend-e2e` was started with; the backend is what actually spawns the mock, this only
# tells the test process that it did. Set it here (not exported by the user) so the specs
# run by default instead of quietly skipping.
if (-not $env:BEAGLE_CLAUDE_PATH) {
    $mock = [IO.Path]::GetFullPath((Join-Path $repo 'tests\playwright\fixtures\mock-claude.js'))
    $env:BEAGLE_CLAUDE_PATH = "node $mock"
}

# Same contract for /acp: the specs gate on BEAGLE_ACP_COMMAND to know a deterministic agent
# is on the other end of the pipe. Must match what `backend-e2e` was started with.
if (-not $env:BEAGLE_ACP_COMMAND) {
    $acpMock = [IO.Path]::GetFullPath((Join-Path $repo 'tests\BeagleTerm.Tests\Fixtures\mock-acp.js'))
    $env:BEAGLE_ACP_COMMAND = "node $acpMock"
}

Set-Location (Join-Path $repo 'tests\playwright')

$pnpm = (Get-Command pnpm -ErrorAction SilentlyContinue)?.Source
if (-not $pnpm) { $pnpm = 'C:\Program Files\nodejs\pnpm.cmd' }

# ── Backend health, and restarting it between batches ────────────────────────────────────
#
# The dev backend degrades as a run proceeds: PowerShell runspaces accumulate and session
# construction eventually stops working, while /health still answers 200. Past ~70 tests that
# produces failures that have nothing to do with the code under test — a full suite ended with
# smoke, theme and viewer failing at 1-2ms each, all of which pass on a fresh backend. AGENTS.md
# has recorded 'restart the backend between large test runs' as advice for a while; nothing
# enforced it, so every long run has been reporting a tail of failures it manufactured itself.
#
# The restart happens BETWEEN playwright processes, never inside one. Many specs hold a
# worker-scoped page with a live remote session in beforeAll; restarting under them would break
# tests for the very reason this exists to prevent. Batching by file gives a safe seam: each
# process re-establishes its own state from scratch.

$healthUrl   = 'http://127.0.0.1:5280/health/session-capacity'
$batchSize   = if ($env:BEAGLE_E2E_BATCH)          { [int]$env:BEAGLE_E2E_BATCH }          else { 8 }

function Get-BackendCapacity {
    try {
        $r = Invoke-WebRequest $healthUrl -TimeoutSec 5 -UseBasicParsing -ErrorAction Stop
        return ($r.Content | ConvertFrom-Json)
    } catch {
        # A 503 carries the same JSON body and is exactly the 'degraded' case we act on.
        try { return ($_.Exception.Response | ForEach-Object { (New-Object IO.StreamReader($_.GetResponseStream())).ReadToEnd() } | ConvertFrom-Json) }
        catch { return $null }
    }
}

function Restart-Backend {
    param([string]$Why)
    Write-Host "[e2e] restarting backend: $Why" -ForegroundColor Yellow
    Start-Process tman -ArgumentList 'run','--name','backend','--replace','--alias','backend-e2e' -WindowStyle Hidden
    $deadline = (Get-Date).AddSeconds(300)
    do {
        Start-Sleep -Seconds 5
        $ok = $false
        try { $ok = (Invoke-WebRequest 'http://127.0.0.1:5280/health' -TimeoutSec 3 -UseBasicParsing).StatusCode -eq 200 } catch { }
    } while (-not $ok -and (Get-Date) -lt $deadline)
    if (-not $ok) { Write-Host '[e2e] backend did not come back healthy' -ForegroundColor Red }
    return $ok
}

# Restart between EVERY batch, not only when a health signal fires.
#
# The first version of this gated on /health/session-capacity — status != ok, or sessions past a
# cap. Measured against the real suite, that gate never fired and the backend degraded anyway:
# batch wall time grew 3.9min -> 7.5min -> 9.6min across the first three batches while status
# stayed "ok" and the session count stayed well under the cap. Meanwhile specs began failing in
# 1.2-1.4s with "wsl session manager was not available" — a failed beforeAll, which is the
# signature of a backend that can no longer build sessions.
#
# So the health endpoint reports liveness, not capacity to do more work, and it is not a usable
# trigger on its own. A restart costs ~20-30s against batches that were taking minutes and
# growing, so it is cheaper to pay it every time than to keep guessing when it is needed. The
# capacity probe is still consulted, purely to say WHY in the log.
function Restart-BetweenBatches {
    if ($env:BEAGLE_E2E_NO_RESTART) { return }
    $cap = Get-BackendCapacity
    $why = if ($null -eq $cap) { 'health endpoint unreachable' }
           elseif ($cap.status -ne 'ok') { "status=$($cap.status)" }
           else { "sessions=$($cap.sessions) handles=$($cap.processHandleCount)" }
    Restart-Backend $why | Out-Null
}

if ($args.Count -gt 0) {
    # A targeted run is short and its results are read directly; batching would only obscure
    # them. Behaviour here is unchanged.
    & $pnpm exec playwright test --reporter=list @args
    exit $LASTEXITCODE
}

if ($env:BEAGLE_E2E_NO_RESTART) {
    & $pnpm test
    exit $LASTEXITCODE
}

$specs = Get-ChildItem (Join-Path (Join-Path $repo 'tests') (Join-Path 'playwright' 'tests')) -Filter '*.spec.ts' |
         Sort-Object Name | ForEach-Object { "tests/$($_.Name)" }

if ($specs.Count -eq 0) { Write-Host '[e2e] no spec files found'; exit 1 }

Write-Host "[e2e] $($specs.Count) spec files, batches of $batchSize, restarting the backend between each" -ForegroundColor Cyan

$failed = 0
for ($i = 0; $i -lt $specs.Count; $i += $batchSize) {
    $batch = $specs[$i..([Math]::Min($i + $batchSize - 1, $specs.Count - 1))]
    if ($i -gt 0) { Restart-BetweenBatches }
    Write-Host "[e2e] batch $([int]($i / $batchSize) + 1): $($batch -join ' ')" -ForegroundColor Cyan
    & $pnpm exec playwright test --reporter=list @batch
    if ($LASTEXITCODE -ne 0) { $failed++ }
}

if ($failed -gt 0) {
    Write-Host "[e2e] $failed of $([Math]::Ceiling($specs.Count / $batchSize)) batches failed" -ForegroundColor Red
    exit 1
}
exit 0
