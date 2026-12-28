import { defineConfig, devices } from '@playwright/test';
import fs from 'node:fs';
import path from 'node:path';
import { getPlaywrightBuildLayout, seedPlaywrightBuildRoot } from './fixtures/build-layout';
import { agentRefusalsLog } from './fixtures/agent-refusals-reporter';
import { applyLane, laneCount } from './fixtures/lanes';
import { startPageFolder, tempRoots } from './fixtures/temp';

seedPlaywrightBuildRoot(process.pid);
const buildLayout = getPlaywrightBuildLayout();

// One app stack per worker (fixtures/lanes.ts). Evaluated in every worker process too, after
// Playwright has set its TEST_PARALLEL_INDEX, so each worker's baseURL, BACKEND_PORT and instance
// are its own lane's. BEAGLE_E2E_WORKERS unset is the single-stack run, unchanged.
const lanes = laneCount();
applyLane();

const BASE_URL = process.env.BASE_URL || 'http://localhost:5273';
const backendPort = parseInt(process.env.BACKEND_PORT || '5280', 10);
// The backend's per-launch token file (DevServerToken), one per port, named as scripts/start-backend.* name it.
const devTokenFile = process.env.BEAGLE_DEV_TOKEN_FILE
  || path.resolve(__dirname, '..', '..', '.beagle-dev', `devserver-${backendPort}.token`);
const frontendPort = parseInt(new URL(BASE_URL).port || '5273', 10);
const sshStateDir = path.resolve(__dirname, '.ssh-test-state');
const isolatedSshEnvironment = {
  BEAGLETERM_SSH_CONFIG: path.join(
    sshStateDir,
    process.platform === 'win32' ? 'config.windows' : 'config.posix'
  ),
  BEAGLETERM_SSH_KNOWN_HOSTS: path.join(sshStateDir, 'known_hosts'),
  // "Set up key login" makes its key here, never in the user's ~/.ssh (SshLoginKey).
  BEAGLETERM_SSH_LOGIN_KEY: path.join(sshStateDir, 'login-key', 'id_ed25519'),
};
// Substitute a deterministic mock for the real Claude CLI. The session server reads this at
// spawn time (SessionServer/AiCliOverride.cs); the specs read it to confirm the substitution
// is in place before asserting on chat behaviour.
const claudeMockEnvironment = {
  BEAGLE_CLAUDE_PATH:
    process.env.BEAGLE_CLAUDE_PATH ||
    `node ${path.resolve(__dirname, 'fixtures', 'mock-claude.js')}`,
  // Same contract for the ACP agent: AcpService.ResolveAgentCommand reads this as the default
  // agent, and the /acp specs read it to confirm a deterministic agent is wired.
  BEAGLE_ACP_COMMAND:
    process.env.BEAGLE_ACP_COMMAND ||
    `node ${path.resolve(__dirname, '..', 'BeagleTerm.Tests', 'Fixtures', 'mock-acp.js')}`,
};
// Stand-ins for agent CLIs an `/acp <agent>` launches by name (fixtures/agent-shims: `copilot` answers
// as the mock ACP agent). A backend this config starts gets the directory first on its PATH; a
// hand-started backend-e2e gets it from scripts/start-backend.ps1. Either way BEAGLE_E2E_AGENT_SHIMS
// names it, and acp-builtin-agents.spec.ts skips without it.
const agentShimsDir = path.resolve(__dirname, 'fixtures', 'agent-shims');
// Windows spells it `Path`, and two spellings in one env block leave which one wins to the OS.
const pathKey = Object.keys(process.env).find((k) => k.toUpperCase() === 'PATH') ?? 'PATH';
// CI (CI=true, one lane): this config starts the backend and frontend itself (webServer below).
// Otherwise they are already up: backend-e2e, started by scripts/start-backend-e2e.ps1.
const startsItsOwnStack = !!process.env.CI && lanes === 1;
// The per-run UID of the backend this config starts (below). Set once, in the runner process: the
// workers inherit it (each worker re-evaluates this file with its own pid, so computing it per
// process would point every worker at a different directory from the backend's). Left unset for
// backend-e2e, whose UID the specs already default to.
if (startsItsOwnStack) process.env.BEAGLE_E2E_UID ||= `playwright-${process.pid}`;
if (startsItsOwnStack) process.env.BEAGLE_E2E_AGENT_SHIMS ||= agentShimsDir;
const isolatedRuntimeEnvironment = {
  // A named instance isolates BOTH halves (AGENTS.md § Instance isolation): its own socket
  // namespace AND its own sessions.db. Setting only UID isolated the sockets and left a CI run
  // writing desktops and migrations into the runner's real database — the half-measure
  // scripts/start-backend.ps1 -IsolatedRuntime exists to prevent; this is the same value it
  // sets, so a CI-started and a hand-started backend-e2e drive one database, not two.
  // applyLane() above has put the run's instance in BEAGLE_E2E_INSTANCE (`e2e` unless the caller
  // named one), and the specs' own daemon/host lookups read the same variable — so a run that
  // names its own instance (CI on a shared box: .github/workflows/e2e.yml) is one whole stack
  // apart from a backend-e2e or dev backend running beside it, not half of one.
  BEAGLETERM_INSTANCE: process.env.BEAGLE_E2E_INSTANCE || 'e2e',
  // SocketPathBuilder uses UID as its per-user fallback namespace. A run-specific
  // value prevents the test app from reconnecting to a developer's persistent
  // local SessionServer while still exercising the real daemon discovery path.
  // Published as BEAGLE_E2E_UID (above) so the specs that run bctl against this daemon
  // (bctl-operations, events, window-commands) look in the same runtime directory: they
  // defaulted to backend-e2e's `beagle-e2e`, so in CI every one of them reported "no running
  // session server found" while the daemon sat in beagle-term-playwright-<pid>-<instance>.
  UID: process.env.BEAGLE_E2E_UID,
  // The rest of what scripts/start-backend-e2e.ps1 gives backend-e2e, so a CI-started backend is
  // the same backend. Without auto-replace a headless connect that meets an older daemon asks a
  // question nobody answers.
  BEAGLE_AUTO_REPLACE_SERVER: '1',
  // The vault's E2E test unlock (start-backend.ps1, SecretKeyProtectors.ForInstance): honoured only on
  // the `e2e` instance; a CI daemon under another instance name ignores it and uses the OS.
  BEAGLE_E2E_VAULT_PASSPHRASE: 'beagle-e2e-test-vault-not-a-secret',
  // telemetry-consent.spec.ts may reset the usage-statistics answer (dry-run, never the network); the
  // backend refuses it on the default instance (start-backend-e2e.ps1 sets the same).
  BEAGLE_E2E_TELEMETRY_HOOK: '1',
  // consent-everywhere.spec.ts lets an Allow / Deny question lapse (start-backend-e2e.ps1 sets the same).
  BEAGLE_CONSENT_SECONDS: '60',
  // The start page lists what start-page.spec.ts writes here, never what the box has (start-backend-e2e.ps1 sets the same).
  BEAGLE_E2E_START_FOLDER: startPageFolder(),
};

// The fake tman backend-e2e runs with (start-backend.ps1 -FakeTman): the daemon asks it about
// fleet allocation, and fleet-allocation.spec drives it through a state directory per instance.
const fakeTmanDir = path.resolve(__dirname, 'fixtures', 'fake-tman');
const fakeTmanState = path.resolve(__dirname, '.fake-tman', isolatedRuntimeEnvironment.BEAGLETERM_INSTANCE);
// No browser test starts a real agent CLI (AgentStandIns): the daemon resolves those names only to files in
// these directories, and refuses the rest into a log agent-refusals-reporter.ts fails the test on.
// scripts/start-backend.ps1 -AcpMock sets the same for backend-e2e.
const agentGuardDir = path.resolve(__dirname, 'fixtures', 'agent-guard');
const fakeClaudeDir = path.resolve(__dirname, 'fixtures', 'fake-claude-accounts');
const agentGuardEnvironment = {
  BEAGLE_E2E_AGENT_GUARD: agentGuardDir,
  BEAGLE_E2E_AGENT_SHIMS: agentShimsDir,
  BEAGLE_E2E_AGENT_STANDINS: [...tempRoots(), fakeClaudeDir].join(path.delimiter),
  BEAGLE_E2E_AGENT_REFUSALS: agentRefusalsLog(isolatedRuntimeEnvironment.BEAGLETERM_INSTANCE),
};
const fakeTmanEnvironment = {
  BEAGLE_TMAN: path.join(fakeTmanDir, process.platform === 'win32' ? 'tman.cmd' : 'tman'),
  FLEET_MACHINES_FILE: path.join(fakeTmanDir, 'fleet-machines.e2e.kdl'),
  BEAGLE_FAKE_TMAN_DIR: fakeTmanState,
};
// The fake claude sign-in, ai-usage and browser of claude-accounts.spec.ts (start-backend.ps1 -FakeClaudeAccounts).
const fakeClaudeState = path.resolve(__dirname, '.fake-claude', isolatedRuntimeEnvironment.BEAGLETERM_INSTANCE);
Object.assign(fakeTmanEnvironment, {
  BEAGLE_FAKE_CLAUDE_DIR: fakeClaudeState,
  BEAGLE_E2E_CLAUDE_TOOLS: fakeClaudeDir,
  BEAGLE_E2E_PROFILE_BROWSER: `${path.join(fakeClaudeDir, process.platform === 'win32' ? 'chrome.cmd' : 'chrome')}|${path.join(fakeClaudeState, 'chrome-data')}`,
});
if (startsItsOwnStack && process.env.TEST_WORKER_INDEX === undefined) {
  fs.mkdirSync(path.join(fakeClaudeState, 'chrome-data'), { recursive: true });
  // Runner process only: a worker re-evaluating the config must not wipe a scenario a spec wrote.
  fs.mkdirSync(fakeTmanState, { recursive: true });
  for (const leftover of ['scenario.json', 'holds', 'ended.json']) {
    fs.rmSync(path.join(fakeTmanState, leftover), { recursive: true, force: true });
  }
}

// Also visible to the worker processes that run the specs (each worker loads this config),
// so the Claude specs can gate on it without every developer exporting it by hand.
process.env.BEAGLE_CLAUDE_PATH = claudeMockEnvironment.BEAGLE_CLAUDE_PATH;
process.env.BEAGLE_ACP_COMMAND = claudeMockEnvironment.BEAGLE_ACP_COMMAND;

export default defineConfig({
  testDir: './tests',
  // More than one only with that many stacks up (scripts/run-e2e.ps1 starts them): a worker without
  // its own stack would share another's, and the shared resets are why this was 1.
  workers: lanes,
  retries: process.env.CI ? 1 : 0,
  // The agent guard first: it marks the result the others then read.
  reporter: [['./fixtures/agent-refusals-reporter.ts'], ['html'], ['list']],
  globalSetup: './global-setup.ts',

  use: {
    baseURL: BASE_URL,
  },

  projects: [
    {
      name: 'chromium',
      use: { ...devices['Desktop Chrome'] },
    },
  ],

  // For manual testing (non-CI): Start dev servers on Windows first, then run tests from WSL
  //   Backend:  dotnet run --project src/BeagleTerm/BeagleTerm.csproj -p:SkipFrontend=true -- --dev-server --port 5280
  //   Frontend: cd src/BeagleTerm.Frontend && pnpm dev
  //   Then:     cd tests/playwright && pnpm test
  //
  // For CI: Set CI=true to auto-start servers (requires Windows environment)
  ...(startsItsOwnStack && {
    webServer: [
      {
        command: 'node fixtures/start-backend.mjs',
        port: backendPort,
        reuseExistingServer: false,
        // The start only, when the workflow has built the backend (fixtures/build-backend.mjs): long enough for a
        // busy box, short enough to end a run whose server hangs. A local CI-style run builds in here too.
        timeout: process.env.BEAGLE_E2E_BACKEND_BUILT === 'true' ? 180_000 : 600_000,
        stdout: 'pipe',
        stderr: 'pipe',
        env: {
          ...process.env,
          ...isolatedSshEnvironment,
          ...isolatedRuntimeEnvironment,
          ...claudeMockEnvironment,
          ...fakeTmanEnvironment,
          ...agentGuardEnvironment,
          // The backend accepts a WebSocket Origin only from the frontend's port
          // (WebSocketTransport.IsAllowedOrigin: 5273 plus BEAGLE_FRONTEND_PORT), so a run whose
          // frontend is not on 5273 must name it, or every session is refused at the upgrade.
          BEAGLE_FRONTEND_PORT: [String(frontendPort), process.env.BEAGLE_FRONTEND_PORT]
            .filter((p) => p && p.trim())
            .join(','),
          // Agent shims first, so `/acp copilot` reaches the mock and never a real Copilot CLI.
          [pathKey]: [agentShimsDir, agentGuardDir, process.env[pathKey] ?? ''].join(path.delimiter),
          // The dev token file, where fixtures/dev-token.ts and Vite's proxy look for it (scripts/start-backend.* set
          // the same name for a hand-started backend).
          BEAGLE_DEV_TOKEN_FILE: devTokenFile,
          NUGET_PACKAGES: buildLayout.packages,
          DOTNET_CLI_USE_MSBUILD_SERVER: '0',
        },
      },
      {
        command: `pnpm --dir ../../src/BeagleTerm.Frontend dev --host 127.0.0.1 --port ${frontendPort}`,
        port: frontendPort,
        reuseExistingServer: false,
        env: { ...process.env, BACKEND_PORT: String(backendPort), BEAGLE_DEV_TOKEN_FILE: devTokenFile } as Record<string, string>,
        stdout: 'pipe',
        stderr: 'pipe',
      },
    ],
  }),
});
