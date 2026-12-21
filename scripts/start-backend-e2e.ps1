# Start the backend wired for E2E: SSH fixture aliases, isolated instance (own daemon
# socket namespace AND own sessions.db), headless server-replacement auto-approve, and the
# Claude/ACP mocks. See start-backend.ps1 for what each switch does.
#
# This script is the ONE definition of that flag set. It exists because the flags used to
# be inlined in both .tman.kdl (backend-e2e alias) and .agnt.kdl (autostart backend) with a
# "keep them in step" comment — and an agnt-autostarted backend missing them still serves
# the app, so nothing looks wrong until remote E2E specs fail for reasons nowhere in the
# diff. If the flag set changes, change it here; both supervisors pick it up.
#
# Usage: ./scripts/start-backend-e2e.ps1 [-Port 5280] [-Instance e2e] [-FrontendPort 5273] [-NoWatch] [-NoBuild]
# A parallel run's lane N passes -Port 528N -Instance e2e-wN -FrontendPort 527(3+N)
# (tests/playwright/fixtures/lanes.ts). -FrontendPort is added to BEAGLE_FRONTEND_PORT, the
# backend's WebSocket origin allowlist: without it a lane's page (origin :5274) is refused with 403.

param(
    [int]$Port = 5280,
    [string]$Instance = 'e2e',
    [int]$FrontendPort = 0,
    [switch]$NoWatch,
    [switch]$NoBuild,

    # The E2E run's private directory for the fake wsl.exe control (scripts/run-e2e.ps1 makes it, owner-only, per
    # run, and removes it after). Given, a spec can stand in a fake wsl.exe; not given, every wsl.exe call is the real one.
    [string]$FakeWslDir = ''
)

if ($FrontendPort -gt 0) {
    $env:BEAGLE_FRONTEND_PORT = (@("$FrontendPort") + @("$env:BEAGLE_FRONTEND_PORT" -split ',' | Where-Object { $_.Trim() })) -join ','
}

# Start from no UI preferences, as a CI runner's fresh database does (UiPreferencesHandler.ResetForE2eIfAsked;
# ignored on the default instance). The e2e instance outlives every run on a box, so a test that stopped
# half way through a toggle (sidebar.collapsed, dock.hidden) used to poison every later run there.
# run-e2e.ps1 restarts this backend before every batch, so every batch starts clean.
$env:BEAGLE_E2E_RESET_UI_PREFS = '1'

# Lets telemetry-consent.spec.ts reset the usage-statistics answer and run the consent flow in dry-run, which never
# touches the network (TelemetryService.ResetForE2e; refused on the default instance). Without the spec asking,
# nothing changes: an E2E instance is a development build, so statistics stay off and the card never shows.
$env:BEAGLE_E2E_TELEMETRY_HOOK = '1'

# Every shell the daemons start skips the box's profile and rc files: pwsh -NoProfile, bash --noprofile
# --norc, zsh -f (MinimalShells; ignored on the default instance). A box's own shell setup is not what a run
# tests: one pwsh profile's `conda init` added ~13s to every pwsh start and specs timed out at the prompt.
# The local daemon inherits it from this backend; WSL/SSH daemons are launched with it (RemoteHostLayout).
$env:BEAGLE_E2E_MINIMAL_SHELLS = '1'

# A spec can stand in a fake wsl.exe (one that hangs, or fails with WSL's own error text) by writing its path into
# a control file; the backend re-reads it on every wsl.exe call (WslCli.Executable). Absent — the normal case —
# every call is the real wsl.exe, so no other spec and nothing on the box is affected. wsl-hung-independence.spec.ts
# writes it and deletes it. It cannot be a fake on PATH: Windows resolves wsl.exe from System32 first.
#
# The file is <FakeWslDir>/<instance>.txt, in the run's own owner-only directory, named to both sides explicitly
# (this argument; BEAGLE_E2E_FAKE_WSL_DIR for playwright). It used to be a fixed name in %TEMP%, which each side
# computed for itself: a backend and a playwright whose TEMP differed, two runs on one box, or a file a killed run
# left behind each made the spec drive a different WSL than the backend's. Without a directory there is no switch.
if ($FakeWslDir) {
    $env:BEAGLE_TEST_WSL_EXE = '@' + (Join-Path $FakeWslDir "$Instance.txt")
} else {
    Remove-Item Env:BEAGLE_TEST_WSL_EXE -ErrorAction SilentlyContinue
}

& (Join-Path $PSScriptRoot 'start-backend.ps1') -Port $Port -NoWatch:$NoWatch -NoBuild:$NoBuild `
    -SshTestState -IsolatedRuntime -Instance $Instance -ClaudeMock -AcpMock -FakeTman
exit $LASTEXITCODE
