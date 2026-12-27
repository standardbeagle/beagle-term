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
    [switch]$NoBuild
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

# How long an Allow / Deny question waits (UserConsent; ten minutes otherwise, which this can only shorten):
# consent-everywhere.spec.ts lets one lapse.
$env:BEAGLE_CONSENT_SECONDS = '60'

# The start page lists what a spec writes into this folder, never what the box has (StartE2e; ignored on the default
# instance). Absent - the normal case - nothing is found. start-page.spec.ts writes it and removes it; a run killed
# in between leaves it behind, so a backend start clears it.
$startFolder = Join-Path ([IO.Path]::GetTempPath()) "beagleterm-$Instance-start"
Remove-Item -LiteralPath $startFolder -Recurse -Force -ErrorAction SilentlyContinue
$env:BEAGLE_E2E_START_FOLDER = $startFolder

# Every shell the daemons start skips the box's profile and rc files: pwsh -NoProfile, bash --noprofile
# --norc, zsh -f (MinimalShells; ignored on the default instance). A box's own shell setup is not what a run
# tests: one pwsh profile's `conda init` added ~13s to every pwsh start and specs timed out at the prompt.
# The local daemon inherits it from this backend; WSL/SSH daemons are launched with it (RemoteHostLayout).
$env:BEAGLE_E2E_MINIMAL_SHELLS = '1'

# A spec can stand in a fake wsl.exe (one that hangs, or fails with WSL's own error text) by writing its path into
# this control file; the backend re-reads it on every wsl.exe call (WslCli.Executable). Absent — the normal case —
# every call is the real wsl.exe, so no other spec and nothing on the box is affected. wsl-hung-independence.spec.ts
# writes it and deletes it. It cannot be a fake on PATH: Windows resolves wsl.exe from System32 first.
# A run killed mid-spec leaves the file behind; a backend start clears it, so a fake never outlives its batch.
$fakeWslControl = Join-Path ([IO.Path]::GetTempPath()) "beagleterm-$Instance-fake-wsl.txt"
Remove-Item -LiteralPath $fakeWslControl -Force -ErrorAction SilentlyContinue
$env:BEAGLE_TEST_WSL_EXE = '@' + $fakeWslControl

& (Join-Path $PSScriptRoot 'start-backend.ps1') -Port $Port -NoWatch:$NoWatch -NoBuild:$NoBuild `
    -SshTestState -IsolatedRuntime -Instance $Instance -ClaudeMock -AcpMock -FakeTman -FakeClaudeAccounts
exit $LASTEXITCODE
