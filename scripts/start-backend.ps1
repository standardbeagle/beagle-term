# Start backend dev server from PowerShell
# Usage: ./scripts/start-backend.ps1 [-Port 5280] [-NoWatch] [-SshTestState]

param(
    [int]$Port = 5280,
    [switch]$NoWatch,
    # Point the app at tests/playwright/.ssh-test-state so the `beagle-test-ssh*`
    # host aliases resolve to the Docker fixtures. Required for SSH E2E against a
    # hand-started backend: playwright.config.ts only injects these for the backend
    # IT starts (CI webServer), so a dev-started one cannot see the fixtures.
    # Off by default — enabling it would shadow the developer's own SSH config.
    # Never writes to user/system SSH files (see AGENTS.md security requirement 4).
    [switch]$SshTestState,

    # Put the local SessionServer daemon in its own INSTANCE: socket namespace AND database.
    #
    # SocketPathBuilder falls back to {Temp}/beagle-term-{UID|UserName}, so by default every
    # BeagleTerm on the machine — dev backend, an INSTALLED app, another checkout — shares one
    # discovery file and therefore one daemon. During E2E that means the tests can silently be
    # driving a daemon spawned by the installed Release build instead of the dev tree, which
    # shows up as tests that fail differently on each run. playwright.config.ts sets the same
    # BEAGLETERM_INSTANCE=e2e for the backend it starts in CI (it used to set only UID, which
    # isolated the sockets and left CI writing the runner's real sessions.db).
    [switch]$IsolatedRuntime,

    # Substitute tests/playwright/fixtures/mock-claude.js for the real Claude CLI, so the
    # /claude E2E tests are deterministic and need neither an API key nor network access.
    # The session server reads BEAGLE_CLAUDE_PATH at spawn time (SessionServer/AiCliOverride.cs)
    # and the local daemon inherits this process's environment.
    [switch]$ClaudeMock,

    # Point BEAGLE_ACP_COMMAND at the mock ACP agent so the /acp E2E tests have a
    # deterministic agent on the other end of the pipe. AcpService.ResolveAgentCommand reads
    # it as the default agent; `/acp <cli>` still overrides it per session.
    [switch]$AcpMock,

    # Point BEAGLE_COPILOT_PATH at the mock Copilot CLI server so the /pilot E2E tests are
    # deterministic and need neither GitHub auth nor network. The Copilot SDK spawns whatever
    # that path names with --headless and connects to it over TCP (mock-copilot.js).
    [switch]$CopilotMock
)

# PSHOME is deliberately NOT set here. The GUI sets it to its own AppContext.BaseDirectory
# unconditionally (Program.cs), because the PowerShell SDK it ships is the one it must load;
# pre-setting it to the installed pwsh made the dev backend load a different module set than
# the published app.

if ($SshTestState) {
    $stateDir = Join-Path $PSScriptRoot '..\tests\playwright\.ssh-test-state'
    $stateDir = [IO.Path]::GetFullPath($stateDir)
    if (-not (Test-Path $stateDir)) {
        Write-Host "SSH test state missing: $stateDir" -ForegroundColor Yellow
        Write-Host "Run 'tman fixtures' first." -ForegroundColor Yellow
    }
    $env:BEAGLETERM_SSH_CONFIG = Join-Path $stateDir 'config.windows'
    $env:BEAGLETERM_SSH_KNOWN_HOSTS = Join-Path $stateDir 'known_hosts'
    Write-Host "SSH fixtures: $env:BEAGLETERM_SSH_CONFIG" -ForegroundColor Gray
}

if ($IsolatedRuntime) {
    # A named instance isolates BOTH halves: its own socket namespace AND its own database.
    # Setting only $env:UID isolated the sockets and left E2E writing the developer's real
    # desktops — the same half-measure that let the test suite migrate a live database.
    # Stable (not per-pid) so a restart reattaches to the same daemon rather than orphaning it.
    $env:BEAGLETERM_INSTANCE = 'e2e'
    $env:UID = 'beagle-e2e'
    Write-Host "Instance: e2e (own daemon namespace AND own database)" -ForegroundColor Gray
    # Headless: nobody can answer "replace the running session server?", so after a rebuild
    # every WSL/SSH connect timed out on the question and attached to the STALE daemon. This is
    # the documented auto-approve for fixtures that must run the build under test (see
    # MessageRouter.AutoReplaceServerEnvVar). Never set it for a real user.
    $env:BEAGLE_AUTO_REPLACE_SERVER = '1'
    Write-Host "Replace stale remote session servers without asking (headless)" -ForegroundColor Gray
}

if ($ClaudeMock) {
    $mock = Join-Path $PSScriptRoot '..\tests\playwright\fixtures\mock-claude.js'
    $mock = [IO.Path]::GetFullPath($mock)
    if (-not (Test-Path $mock)) {
        Write-Host "Claude mock missing: $mock" -ForegroundColor Yellow
    }
    $env:BEAGLE_CLAUDE_PATH = "node $mock"
    Write-Host "Claude mock: $env:BEAGLE_CLAUDE_PATH" -ForegroundColor Gray
}

if ($CopilotMock) {
    $copilotMockPath = Join-Path $PSScriptRoot '..\tests\playwright\fixtures\mock-copilot.js'
    $copilotMockPath = [IO.Path]::GetFullPath($copilotMockPath)
    if (-not (Test-Path $copilotMockPath)) {
        Write-Host "Copilot mock missing: $copilotMockPath" -ForegroundColor Yellow
    }
    # The Copilot SDK runs a .js CliPath through node itself, so unlike the other mocks this is
    # a bare path, not a "node <path>" command line (CopilotRpcHandler.ResolveCopilotCliPath).
    $env:BEAGLE_COPILOT_PATH = $copilotMockPath
    # The one-shot (/ai) lifetime cap, short enough for stalled-requests.spec to watch a hung
    # one-shot be ended by it (default 15 min). The mock answers at once, so nothing else meets it.
    $env:BEAGLE_COPILOT_ONESHOT_MAX_SECONDS = '20'
    Write-Host "Copilot mock: $env:BEAGLE_COPILOT_PATH" -ForegroundColor Gray
}

if ($AcpMock) {
    # NOT $acpMock: PowerShell variable names are case-insensitive, so that name is the
    # [switch]$AcpMock parameter itself. Assigning a path to it raises a MetadataError, the
    # switch keeps its own value, and the command silently becomes "node True".
    $acpMockPath = Join-Path $PSScriptRoot '..\tests\BeagleTerm.Tests\Fixtures\mock-acp.js'
    $acpMockPath = [IO.Path]::GetFullPath($acpMockPath)
    if (-not (Test-Path $acpMockPath)) {
        Write-Host "ACP mock missing: $acpMockPath" -ForegroundColor Yellow
    }
    $env:BEAGLE_ACP_COMMAND = "node $acpMockPath"
    Write-Host "ACP mock: $env:BEAGLE_ACP_COMMAND" -ForegroundColor Gray
}

Write-Host "Restoring packages..." -ForegroundColor Gray
dotnet restore src/BeagleTerm/BeagleTerm.csproj
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ($NoWatch) {
    Write-Host "Starting backend on port $Port..." -ForegroundColor Cyan
    dotnet run --project src/BeagleTerm/BeagleTerm.csproj -p:SkipFrontend=true --no-restore -- --dev-server --port $Port
} else {
    Write-Host "Starting backend (watch mode) on port $Port..." -ForegroundColor Cyan
    dotnet watch run --non-interactive --project src/BeagleTerm/BeagleTerm.csproj -p:SkipFrontend=true --no-restore -- --dev-server --port $Port
}
