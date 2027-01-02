# Start backend dev server from PowerShell
# Usage: ./scripts/start-backend.ps1 [-Port 5280] [-NoWatch] [-SshTestState]

param(
    [int]$Port = 5280,
    [switch]$NoWatch,
    # Start the build already on disk: no restore, no build, no watch. For a restart whose
    # sources cannot have changed — run-e2e.ps1 between batches, where a restore plus a watch
    # build was 25-46s of every restart. Without a build on disk it fails rather than builds.
    [switch]$NoBuild,
    # Point the app at tests/playwright/.ssh-test-state so the `beagle-test-ssh*`
    # host aliases resolve to the Docker fixtures. Required for SSH E2E against a
    # hand-started backend: playwright.config.ts only injects these for the backend
    # IT starts (CI webServer), so a dev-started one cannot see the fixtures.
    # Off by default — enabling it would shadow the developer's own SSH config.
    # Never writes to user/system SSH files (see AGENTS.md security requirement 4).
    [switch]$SshTestState,

    # Put the local SessionServer daemon in its own INSTANCE: socket namespace AND database.
    #
    # Without an instance name of its own the socket namespace is the user's one, so by default every
    # BeagleTerm on the machine — dev backend, an INSTALLED app, another checkout — shares one
    # discovery file and therefore one daemon. During E2E that means the tests can silently be
    # driving a daemon spawned by the installed Release build instead of the dev tree, which
    # shows up as tests that fail differently on each run. playwright.config.ts sets the same
    # BEAGLETERM_INSTANCE=e2e for the backend it starts in CI (it used to set only UID, which
    # isolated the sockets and left CI writing the runner's real sessions.db).
    [switch]$IsolatedRuntime,

    # The instance -IsolatedRuntime names. `e2e` is the single E2E stack; a parallel run's lane N
    # is `e2e-wN` (tests/playwright/fixtures/lanes.ts, scripts/run-e2e.ps1), each with its own
    # port, database, local daemon and remote install directory.
    [string]$Instance = 'e2e',

    # Substitute tests/playwright/fixtures/mock-claude.js for the real Claude CLI, so the
    # /claude E2E tests are deterministic and need neither an API key nor network access.
    # The session server reads BEAGLE_CLAUDE_PATH at spawn time (SessionServer/AiCliOverride.cs)
    # and the local daemon inherits this process's environment.
    [switch]$ClaudeMock,

    # Point BEAGLE_ACP_COMMAND at the mock ACP agent so the /acp E2E tests have a
    # deterministic agent on the other end of the pipe. AcpService.ResolveAgentCommand reads
    # it as the default agent; `/acp <cli>` still overrides it per session. Also puts
    # tests/playwright/fixtures/agent-shims first on PATH (named in BEAGLE_E2E_AGENT_SHIMS), so a
    # built-in agent launched by name (`/acp copilot`) answers as the mock instead of the real CLI.
    [switch]$AcpMock,

    # Point the daemon's fleet allocation at the fake tman (tests/playwright/fixtures/fake-tman) and
    # the one-machine inventory beside it, so tests/fleet-allocation.spec.ts runs on any box whatever
    # tman it has. BEAGLE_TMAN names the tman the daemon runs (TmanExec.LocalTman); the fake keeps
    # its state in BEAGLE_FAKE_TMAN_DIR, per instance, and answers "no tman" (the agent gate then
    # fails open) until a spec writes its scenario.json. The state is cleared here, so a killed run
    # cannot leave a full agents queue in front of every later claude spec. Test-only.
    [switch]$FakeTman,
    # A fake claude sign-in, ai-usage and browser (tests/playwright/fixtures/fake-claude-accounts) for claude-accounts.spec.ts.
    [switch]$FakeClaudeAccounts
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
    # setup.sh writes one per client: Windows paths for a Windows backend, POSIX ones elsewhere.
    $env:BEAGLETERM_SSH_CONFIG = Join-Path $stateDir $(if ($IsWindows) { 'config.windows' } else { 'config.posix' })
    $env:BEAGLETERM_SSH_KNOWN_HOSTS = Join-Path $stateDir 'known_hosts'
    # "Set up key login" makes its key here, never in the user's ~/.ssh (SshLoginKey).
    $env:BEAGLETERM_SSH_LOGIN_KEY = Join-Path $stateDir 'login-key\id_ed25519'
    Write-Host "SSH fixtures: $env:BEAGLETERM_SSH_CONFIG" -ForegroundColor Gray
}

if ($IsolatedRuntime) {
    # A named instance isolates BOTH halves: its own socket namespace AND its own database.
    # Setting only $env:UID isolated the sockets and left E2E writing the developer's real
    # desktops — the same half-measure that let the test suite migrate a live database.
    # Stable (not per-pid) so a restart reattaches to the same daemon rather than orphaning it.
    $env:BEAGLETERM_INSTANCE = $Instance
    $env:UID = 'beagle-e2e'
    Write-Host "Instance: $Instance (own daemon namespace AND own database)" -ForegroundColor Gray
    # Headless: nobody can answer "replace the running session server?", so after a rebuild
    # every WSL/SSH connect timed out on the question and attached to the STALE daemon. This is
    # the documented auto-approve for fixtures that must run the build under test (see
    # MessageRouter.AutoReplaceServerEnvVar). Never set it for a real user.
    $env:BEAGLE_AUTO_REPLACE_SERVER = '1'
    # The browsers keep this host busy, and a backlog item would wait for that.
    $env:BEAGLE_BACKLOG_CPU_STOP_AT = 'off'
    Write-Host "Replace stale remote session servers without asking (headless)" -ForegroundColor Gray
    # The vault's test unlock: DPAPI refuses the key-authenticated SSH logon the Windows E2E boxes run
    # the backend under, so the e2e instance's vault key is wrapped with this fixed test passphrase
    # instead (SecretKeyProtectors.ForInstance). The daemon honours it ONLY on the `e2e` instance
    # and logs that it is in use. A fixed value, so the vault it makes opens again on the next run;
    # it protects nothing but test secrets. Never set it for a real user.
    if ($Instance -eq 'e2e') {
        $env:BEAGLE_E2E_VAULT_PASSPHRASE = 'beagle-e2e-test-vault-not-a-secret'
        Write-Host "Secrets vault: E2E test unlock (passphrase, not the OS)" -ForegroundColor Gray
    }
}

# The DEV backend is its own instance unless told otherwise. It used to run as `default`, the
# same as the installed app (%USERPROFILE%\.local\opt\beagle-term): one discovery file, so one
# local daemon serving both; one sessions.db; one log directory; and on every
# WSL/SSH host one ~/.beagle-term, one socket and one deploy lock — so each build found the
# other's daemon running a different build and asked to replace it. As `dev` it has its own of
# every one of those (BeagleTermPaths, RemoteHostLayout, DiagnosticLog). An explicit value wins:
# -IsolatedRuntime above sets `e2e`, and BEAGLETERM_INSTANCE=default deliberately shares the
# installed app's daemon and desktops again.
if (-not $env:BEAGLETERM_INSTANCE) {
    $env:BEAGLETERM_INSTANCE = 'dev'
    Write-Host "Instance: dev (own daemon, database, logs; ~/.beagle-term-dev on remote hosts). Set BEAGLETERM_INSTANCE=default to share the installed app's." -ForegroundColor Gray
}

# The dev server's per-launch token (DevServerToken): every WebSocket and every HTTP route but /health needs it.
# The backend writes it here (directory 0700, file 0600); Vite's proxy and the E2E suite's direct clients read it
# from the same place (src/BeagleTerm.Frontend/src/dev-server/dev-token.ts, tests/playwright/fixtures/dev-token.ts).
# One file per port, so the parallel E2E lanes do not share one.
if (-not $env:BEAGLE_DEV_TOKEN_FILE) {
    $env:BEAGLE_DEV_TOKEN_FILE = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../.beagle-dev/devserver-$Port.token"))
}

# One-time migration of the developer's desktops and profiles into the dev instance: the first
# time the `dev` instance starts with no database of its own, it gets a COPY of the default
# instance's (never a move — the installed app keeps its own, untouched). Sessions recorded in the
# copy belonged to the default instance's daemon, which this instance never talks to, so restore
# reports them as interrupted rather than reattaching them; profiles, layout and history carry over.
# The paths mirror BeagleTermPaths.DataDirectoryFor; the WAL is copied with the database so
# changes not yet checkpointed come along.
if ($env:BEAGLETERM_INSTANCE -eq 'dev') {
    $configRoot = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.config\beagleterm'
    $sourceDb = Join-Path $configRoot 'sessions.db'
    $targetDir = Join-Path $configRoot 'instances\dev'
    $targetDb = Join-Path $targetDir 'sessions.db'
    if (-not (Test-Path -LiteralPath $targetDb) -and (Test-Path -LiteralPath $sourceDb)) {
        New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
        Copy-Item -LiteralPath $sourceDb -Destination $targetDb
        if (Test-Path -LiteralPath "$sourceDb-wal") {
            Copy-Item -LiteralPath "$sourceDb-wal" -Destination "$targetDb-wal"
        }
        Write-Host "One-time migration: copied the default instance's database into the dev instance" -ForegroundColor Yellow
        Write-Host "  from $sourceDb" -ForegroundColor Yellow
        Write-Host "  to   $targetDb" -ForegroundColor Yellow
        Write-Host "  (the original is untouched; delete the copy to take a fresh one next start)" -ForegroundColor Yellow
    }
}

if ($FakeTman) {
    $fakeTmanDir = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../tests/playwright/fixtures/fake-tman'))
    $env:BEAGLE_TMAN = Join-Path $fakeTmanDir $(if ($IsWindows) { 'tman.cmd' } else { 'tman' })
    $env:FLEET_MACHINES_FILE = Join-Path $fakeTmanDir 'fleet-machines.e2e.kdl'
    $fakeTmanState = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../tests/playwright/.fake-tman/$($env:BEAGLETERM_INSTANCE)"))
    New-Item -ItemType Directory -Force -Path $fakeTmanState | Out-Null
    foreach ($leftover in 'scenario.json', 'holds', 'ended.json', 'holds.log') {
        Remove-Item -LiteralPath (Join-Path $fakeTmanState $leftover) -Recurse -Force -ErrorAction SilentlyContinue
    }
    $env:BEAGLE_FAKE_TMAN_DIR = $fakeTmanState
    Write-Host "Fake tman: $env:BEAGLE_TMAN (state $fakeTmanState), inventory $env:FLEET_MACHINES_FILE" -ForegroundColor Gray
}

if ($FakeClaudeAccounts) {
    $fakeClaudeDir = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../tests/playwright/fixtures/fake-claude-accounts'))
    $fakeClaudeState = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../tests/playwright/.fake-claude/$($env:BEAGLETERM_INSTANCE)"))
    New-Item -ItemType Directory -Force -Path (Join-Path $fakeClaudeState 'chrome-data') | Out-Null
    Remove-Item -LiteralPath (Join-Path $fakeClaudeState 'usage.json') -Force -ErrorAction SilentlyContinue
    $env:BEAGLE_FAKE_CLAUDE_DIR = $fakeClaudeState
    $env:BEAGLE_E2E_CLAUDE_TOOLS = $fakeClaudeDir
    $env:BEAGLE_E2E_PROFILE_BROWSER = (Join-Path $fakeClaudeDir $(if ($IsWindows) { 'chrome.cmd' } else { 'chrome' })) + '|' + (Join-Path $fakeClaudeState 'chrome-data')
}

if ($ClaudeMock) {
    $mock = Join-Path $PSScriptRoot '..\tests\playwright\fixtures\mock-claude.js'
    $mock = [IO.Path]::GetFullPath($mock)
    if (-not (Test-Path $mock)) {
        Write-Host "Claude mock missing: $mock" -ForegroundColor Red
        exit 1
    }
    $env:BEAGLE_CLAUDE_PATH = "node $mock"
    Write-Host "Claude mock: $env:BEAGLE_CLAUDE_PATH" -ForegroundColor Gray
}

if ($AcpMock) {
    # NOT $acpMock: PowerShell variable names are case-insensitive, so that name is the
    # [switch]$AcpMock parameter itself. Assigning a path to it raises a MetadataError, the
    # switch keeps its own value, and the command silently becomes "node True".
    $acpMockPath = Join-Path $PSScriptRoot '..\tests\BeagleTerm.Tests\Fixtures\mock-acp.js'
    $acpMockPath = [IO.Path]::GetFullPath($acpMockPath)
    if (-not (Test-Path $acpMockPath)) {
        Write-Host "ACP mock missing: $acpMockPath" -ForegroundColor Red
        exit 1
    }
    $env:BEAGLE_ACP_COMMAND = "node $acpMockPath"
    Write-Host "ACP mock: $env:BEAGLE_ACP_COMMAND" -ForegroundColor Gray

    # No browser test starts a real agent CLI (AgentStandIns): the daemon resolves claude, agy, codex,
    # opencode, copilot and gemini only to files in these directories. Anything else is refused and logged,
    # and agent-refusals-reporter.ts fails the test. playwright.config.ts sets the same for CI's backend.
    $agentShims = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../tests/playwright/fixtures/agent-shims'))
    $agentGuard = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../tests/playwright/fixtures/agent-guard'))
    foreach ($dir in $agentShims, $agentGuard) {
        if (-not (Test-Path $dir)) {
            Write-Host "Agent stand-ins missing: $dir" -ForegroundColor Red
            exit 1
        }
    }
    $separator = [IO.Path]::PathSeparator
    $env:PATH = $agentShims, $agentGuard, $env:PATH -join $separator
    $env:BEAGLE_E2E_AGENT_SHIMS = $agentShims
    $env:BEAGLE_E2E_AGENT_GUARD = $agentGuard
    # Where the specs write fakes of their own (fixtures/temp.ts), and the fake claude above.
    $env:BEAGLE_E2E_AGENT_STANDINS = @($env:BEAGLE_E2E_TEMP_ROOT, [IO.Path]::GetTempPath(), $fakeClaudeDir | Where-Object { $_ }) -join $separator
    $env:BEAGLE_E2E_AGENT_REFUSALS = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../tests/playwright/.agent-refusals/$($env:BEAGLETERM_INSTANCE).log"))
    New-Item -ItemType Directory -Force -Path (Split-Path $env:BEAGLE_E2E_AGENT_REFUSALS) | Out-Null
    Write-Host "Agent stand-ins first on PATH: $agentShims; real agent CLIs refused$(if ($env:BEAGLE_E2E_REAL_AGENTS) { " except $env:BEAGLE_E2E_REAL_AGENTS" })" -ForegroundColor Gray
}

if ($NoBuild) {
    Write-Host "Starting the existing build on port $Port (no restore, no build)..." -ForegroundColor Cyan
    dotnet run --project src/BeagleTerm/BeagleTerm.csproj --no-build --no-restore -- --dev-server --port $Port
    exit $LASTEXITCODE
}

Write-Host "Restoring packages..." -ForegroundColor Gray
dotnet restore src/BeagleTerm/BeagleTerm.csproj
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ($NoWatch) {
    Write-Host "Starting backend on port $Port..." -ForegroundColor Cyan
    dotnet run --project src/BeagleTerm/BeagleTerm.csproj -p:SkipFrontend=true --no-restore -- --dev-server --port $Port
} else {
    Write-Host "Starting backend (watch mode) on port $Port..." -ForegroundColor Cyan
    dotnet watch run --non-interactive --project src/BeagleTerm/BeagleTerm.csproj --property:SkipFrontend=true --no-restore -- --dev-server --port $Port
}
