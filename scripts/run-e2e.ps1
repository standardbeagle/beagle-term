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

if ($args.Count -gt 0) {
    & $pnpm exec playwright test --reporter=list @args
} else {
    & $pnpm test
}

exit $LASTEXITCODE
