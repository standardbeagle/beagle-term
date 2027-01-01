import { defineConfig, devices } from '@playwright/test';
import { getPlaywrightBuildLayout, seedPlaywrightBuildRoot } from './fixtures/build-layout';
import { agentRefusalsLog } from './fixtures/agent-refusals-reporter';
import { applyLane, laneCount } from './fixtures/lanes';
import { repeatLostNavigations } from './fixtures/network-loss';
import { stackEnv, type Stack } from './fixtures/stack-env.mjs';

seedPlaywrightBuildRoot(process.pid);
const buildLayout = getPlaywrightBuildLayout();

// One app stack per worker (fixtures/lanes.ts). Evaluated in every worker process too, after
// Playwright has set its TEST_PARALLEL_INDEX, so each worker's baseURL, BACKEND_PORT and instance
// are its own lane's. BEAGLE_E2E_WORKERS unset is the single-stack run, unchanged.
const lanes = laneCount();
applyLane();
// In every worker too: a navigation lost to a change of the computer's network is made again, once.
repeatLostNavigations();

const env = stackEnv(__dirname);
const BASE_URL = process.env.BASE_URL || 'http://localhost:5273';
const instance = process.env.BEAGLE_E2E_INSTANCE || 'e2e';
const backendPort = parseInt(process.env.BACKEND_PORT || '5280', 10);
const frontendPort = parseInt(new URL(BASE_URL).port || '5273', 10);
// CI (CI=true, one lane): this config starts the backend and frontend itself (webServer below).
// Otherwise they are already up: backend-e2e, started by scripts/start-backend-e2e.ps1.
const startsItsOwnStack = !!process.env.CI && lanes === 1;
// The per-run UID of the backend this config starts (stack-env.mjs). Set once, in the runner process: the
// workers inherit it (each worker re-evaluates this file with its own pid, so computing it per
// process would point every worker at a different directory from the backend's). Left unset for
// backend-e2e, whose UID the specs already default to.
if (startsItsOwnStack) process.env.BEAGLE_E2E_UID ||= `playwright-${process.pid}`;
if (startsItsOwnStack) process.env.BEAGLE_E2E_AGENT_SHIMS ||= env.agentShimsDir;
// Runner process only: a worker re-evaluating the config must not wipe a scenario a spec wrote.
if (startsItsOwnStack && process.env.TEST_WORKER_INDEX === undefined) env.resetFakeTools(instance);
const stack: Stack = {
  instance,
  uid: process.env.BEAGLE_E2E_UID,
  backendPort,
  frontendPort,
  devTokenFile: env.devTokenFile(backendPort),
  agentRefusalsLog: agentRefusalsLog(instance),
};

// Also visible to the worker processes that run the specs (each worker loads this config),
// so the Claude specs can gate on it without every developer exporting it by hand.
Object.assign(process.env, env.mockAgentEnvironment());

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
        env: { ...env.backendEnvironment(stack), NUGET_PACKAGES: buildLayout.packages } as Record<string, string>,
      },
      {
        command: `pnpm --dir ../../src/BeagleTerm.Frontend dev --host 127.0.0.1 --port ${frontendPort}`,
        port: frontendPort,
        reuseExistingServer: false,
        env: env.frontendEnvironment(stack) as Record<string, string>,
        stdout: 'pipe',
        stderr: 'pipe',
      },
    ],
  }),
});
