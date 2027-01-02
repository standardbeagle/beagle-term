import { mkdirSync, rmSync } from 'node:fs';
import { delimiter, join, resolve } from 'node:path';
import { startPageFolder, tempRoots } from './temp.ts';

// The environment an E2E stack's own backend and Vite start with. A plain module, so that Playwright's config and a
// program run by node alone start the same stack. A hand-started backend-e2e gets the same from
// scripts/start-backend-e2e.ps1.

/**
 * @typedef {object} Stack
 * @property {string} instance BEAGLETERM_INSTANCE of the backend
 * @property {string | undefined} uid the backend's UID, its socket namespace (below)
 * @property {number} backendPort
 * @property {number} frontendPort
 * @property {string} devTokenFile where the backend writes its per-launch token (DevServerToken) and Vite's proxy reads it
 * @property {string} agentRefusalsLog where the agent guard writes what it refused (agent-refusals-reporter.ts)
 */

const isWindows = process.platform === 'win32';

/**
 * @param {string} playwrightDir tests/playwright, said by the caller: Playwright loads this file as CommonJS and node as
 *   a module, and there is no one way for both to ask where a file is
 */
export function stackEnv(playwrightDir) {
  const fixture = (/** @type {string[]} */ ...parts) => resolve(playwrightDir, 'fixtures', ...parts);

  // Stand-ins for agent CLIs an `/acp <agent>` launches by name (fixtures/agent-shims: `copilot` answers
  // as the mock ACP agent). A backend started with backendEnvironment gets the directory first on its PATH; a
  // hand-started backend-e2e gets it from scripts/start-backend.ps1. Either way BEAGLE_E2E_AGENT_SHIMS
  // names it, and acp-builtin-agents.spec.ts skips without it.
  const agentShimsDir = fixture('agent-shims');
  const agentGuardDir = fixture('agent-guard');
  const fakeTmanDir = fixture('fake-tman');
  const fakeClaudeDir = fixture('fake-claude-accounts');

  /** The fake tman's and the fake claude sign-in's state, one directory per instance. */
  const fakeTmanState = (/** @type {string} */ instance) => resolve(playwrightDir, '.fake-tman', instance);
  const fakeClaudeState = (/** @type {string} */ instance) => resolve(playwrightDir, '.fake-claude', instance);

  /** The per-launch token file of the backend on `port`, named as scripts/start-backend.* name it. */
  function devTokenFile(/** @type {number} */ port) {
    return process.env.BEAGLE_DEV_TOKEN_FILE || resolve(playwrightDir, '..', '..', '.beagle-dev', `devserver-${port}.token`);
  }

  /** The stand-ins for the two chats' agents, unless the caller's environment names others. */
  function mockAgentEnvironment() {
    return {
      // Substitute a deterministic mock for the real Claude CLI. The session server reads this at
      // spawn time (SessionServer/AiCliOverride.cs); the specs read it to confirm the substitution
      // is in place before asserting on chat behaviour.
      BEAGLE_CLAUDE_PATH: process.env.BEAGLE_CLAUDE_PATH || `node ${fixture('mock-claude.js')}`,
      // Same contract for the ACP agent: AcpService.ResolveAgentCommand reads this as the default
      // agent, and the /acp specs read it to confirm a deterministic agent is wired.
      BEAGLE_ACP_COMMAND: process.env.BEAGLE_ACP_COMMAND
        || `node ${resolve(playwrightDir, '..', 'BeagleTerm.Tests', 'Fixtures', 'mock-acp.js')}`,
    };
  }

  function isolatedSshEnvironment() {
    const sshStateDir = resolve(playwrightDir, '.ssh-test-state');
    return {
      BEAGLETERM_SSH_CONFIG: join(sshStateDir, isWindows ? 'config.windows' : 'config.posix'),
      BEAGLETERM_SSH_KNOWN_HOSTS: join(sshStateDir, 'known_hosts'),
      // "Set up key login" makes its key here, never in the user's ~/.ssh (SshLoginKey).
      BEAGLETERM_SSH_LOGIN_KEY: join(sshStateDir, 'login-key', 'id_ed25519'),
    };
  }

  function isolatedRuntimeEnvironment(/** @type {Stack} */ stack) {
    return {
      // A named instance isolates BOTH halves (AGENTS.md § Instance isolation): its own socket
      // namespace AND its own sessions.db. Setting only UID isolated the sockets and left a CI run
      // writing desktops and migrations into the runner's real database — the half-measure
      // scripts/start-backend.ps1 -IsolatedRuntime exists to prevent; this is the same value it
      // sets, so a CI-started and a hand-started backend-e2e drive one database, not two.
      // The specs' own daemon/host lookups read the same name from BEAGLE_E2E_INSTANCE — so a run that
      // names its own instance (CI on a shared box: .github/workflows/e2e.yml) is one whole stack
      // apart from a backend-e2e or dev backend running beside it, not half of one.
      BEAGLETERM_INSTANCE: stack.instance,
      // SocketPathBuilder uses UID as its per-user fallback namespace. A run-specific
      // value prevents the test app from reconnecting to a developer's persistent
      // local SessionServer while still exercising the real daemon discovery path.
      // playwright.config.ts publishes it as BEAGLE_E2E_UID so the specs that run bctl against this daemon
      // (bctl-operations, events, window-commands) look in the same runtime directory: they
      // defaulted to backend-e2e's `beagle-e2e`, so in CI every one of them reported "no running
      // session server found" while the daemon sat in beagle-term-playwright-<pid>-<instance>.
      UID: stack.uid,
      // The rest of what scripts/start-backend-e2e.ps1 gives backend-e2e, so a CI-started backend is
      // the same backend. Without auto-replace a headless connect that meets an older daemon asks a
      // question nobody answers.
      BEAGLE_AUTO_REPLACE_SERVER: '1',
      // The browsers keep this host busy, and a backlog item would wait for that (start-backend.ps1 sets the same).
      BEAGLE_BACKLOG_CPU_STOP_AT: 'off',
      // The vault's E2E test unlock (start-backend.ps1, SecretKeyProtectors.ForInstance): honoured only on
      // the `e2e` instance; a CI daemon under another instance name ignores it and uses the OS.
      BEAGLE_E2E_VAULT_PASSPHRASE: 'beagle-e2e-test-vault-not-a-secret',
      // telemetry-consent.spec.ts may reset the usage-statistics answer (dry-run, never the network); the
      // backend refuses it on the default instance (start-backend-e2e.ps1 sets the same).
      BEAGLE_E2E_TELEMETRY_HOOK: '1',
      // consent-everywhere.spec.ts lets an Allow / Deny question lapse (start-backend-e2e.ps1 sets the same).
      BEAGLE_CONSENT_SECONDS: '60',
      // The start page lists what start-page.spec.ts writes here, never what the box has (start-backend-e2e.ps1 sets the same).
      BEAGLE_E2E_START_FOLDER: startPageFolder(stack.instance),
    };
  }

  /**
   * The fake tman backend-e2e runs with (start-backend.ps1 -FakeTman): the daemon asks it about
   * fleet allocation, and fleet-allocation.spec drives it through a state directory per instance. And the
   * fake claude sign-in, ai-usage and browser of claude-accounts.spec.ts (start-backend.ps1 -FakeClaudeAccounts).
   */
  function fakeToolsEnvironment(/** @type {string} */ instance) {
    const claudeState = fakeClaudeState(instance);
    return {
      BEAGLE_TMAN: join(fakeTmanDir, isWindows ? 'tman.cmd' : 'tman'),
      FLEET_MACHINES_FILE: join(fakeTmanDir, 'fleet-machines.e2e.kdl'),
      BEAGLE_FAKE_TMAN_DIR: fakeTmanState(instance),
      BEAGLE_FAKE_CLAUDE_DIR: claudeState,
      BEAGLE_E2E_CLAUDE_TOOLS: fakeClaudeDir,
      BEAGLE_E2E_PROFILE_BROWSER: `${join(fakeClaudeDir, isWindows ? 'chrome.cmd' : 'chrome')}|${join(claudeState, 'chrome-data')}`,
    };
  }

  /**
   * No browser test starts a real agent CLI (AgentStandIns): the daemon resolves those names only to files in
   * these directories, and refuses the rest into the stack's refusals log.
   * scripts/start-backend.ps1 -AcpMock sets the same for backend-e2e.
   */
  function agentGuardEnvironment(/** @type {Stack} */ stack) {
    return {
      BEAGLE_E2E_AGENT_GUARD: agentGuardDir,
      BEAGLE_E2E_AGENT_SHIMS: agentShimsDir,
      BEAGLE_E2E_AGENT_STANDINS: [...tempRoots(), fakeClaudeDir].join(delimiter),
      BEAGLE_E2E_AGENT_REFUSALS: stack.agentRefusalsLog,
    };
  }

  /** The fake tools' state as a new stack finds it: empty, with no scenario an earlier one's spec wrote. */
  function resetFakeTools(/** @type {string} */ instance) {
    mkdirSync(join(fakeClaudeState(instance), 'chrome-data'), { recursive: true });
    const tmanState = fakeTmanState(instance);
    mkdirSync(tmanState, { recursive: true });
    for (const leftover of ['scenario.json', 'holds', 'ended.json']) {
      rmSync(join(tmanState, leftover), { recursive: true, force: true });
    }
  }

  /** Everything the stack's backend (fixtures/start-backend.mjs) is started with, over this process's environment. */
  function backendEnvironment(/** @type {Stack} */ stack) {
    // Windows spells it `Path`, and two spellings in one env block leave which one wins to the OS.
    const pathKey = Object.keys(process.env).find((k) => k.toUpperCase() === 'PATH') ?? 'PATH';
    return {
      ...process.env,
      ...isolatedSshEnvironment(),
      ...isolatedRuntimeEnvironment(stack),
      ...mockAgentEnvironment(),
      ...fakeToolsEnvironment(stack.instance),
      ...agentGuardEnvironment(stack),
      // The backend accepts a WebSocket Origin only from the frontend's port
      // (WebSocketTransport.IsAllowedOrigin: 5273 plus BEAGLE_FRONTEND_PORT), so a run whose
      // frontend is not on 5273 must name it, or every session is refused at the upgrade.
      BEAGLE_FRONTEND_PORT: [String(stack.frontendPort), process.env.BEAGLE_FRONTEND_PORT]
        .filter((p) => p && p.trim())
        .join(','),
      // Agent shims first, so `/acp copilot` reaches the mock and never a real Copilot CLI.
      [pathKey]: [agentShimsDir, agentGuardDir, process.env[pathKey] ?? ''].join(delimiter),
      // The dev token file, where fixtures/dev-token.ts and Vite's proxy look for it (scripts/start-backend.* set
      // the same name for a hand-started backend).
      BEAGLE_DEV_TOKEN_FILE: stack.devTokenFile,
      DOTNET_CLI_USE_MSBUILD_SERVER: '0',
    };
  }

  /** What the stack's Vite is started with, over this process's environment. */
  function frontendEnvironment(/** @type {Stack} */ stack) {
    return { ...process.env, BACKEND_PORT: String(stack.backendPort), BEAGLE_DEV_TOKEN_FILE: stack.devTokenFile };
  }

  return { agentShimsDir, devTokenFile, mockAgentEnvironment, resetFakeTools, backendEnvironment, frontendEnvironment };
}
