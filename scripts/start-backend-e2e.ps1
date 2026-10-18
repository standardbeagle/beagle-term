# Start the backend wired for E2E: SSH fixture aliases, isolated instance (own daemon
# socket namespace AND own sessions.db), headless server-replacement auto-approve, and the
# Claude/ACP/Copilot mocks. See start-backend.ps1 for what each switch does.
#
# This script is the ONE definition of that flag set. It exists because the flags used to
# be inlined in both .tman.kdl (backend-e2e alias) and .agnt.kdl (autostart backend) with a
# "keep them in step" comment — and an agnt-autostarted backend missing them still serves
# the app, so nothing looks wrong until remote E2E specs fail for reasons nowhere in the
# diff. If the flag set changes, change it here; both supervisors pick it up.
#
# Usage: ./scripts/start-backend-e2e.ps1 [-Port 5280] [-NoWatch] [-NoBuild]

param(
    [int]$Port = 5280,
    [switch]$NoWatch,
    [switch]$NoBuild
)

& (Join-Path $PSScriptRoot 'start-backend.ps1') -Port $Port -NoWatch:$NoWatch -NoBuild:$NoBuild `
    -SshTestState -IsolatedRuntime -ClaudeMock -AcpMock -CopilotMock
exit $LASTEXITCODE
