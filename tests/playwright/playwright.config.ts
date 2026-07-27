import { defineConfig, devices } from '@playwright/test';
import path from 'node:path';
import { getPlaywrightBuildLayout, seedPlaywrightBuildRoot } from './fixtures/build-layout';

seedPlaywrightBuildRoot(process.pid);
const buildLayout = getPlaywrightBuildLayout();

const BASE_URL = process.env.BASE_URL || 'http://localhost:5273';
const backendPort = parseInt(process.env.BACKEND_PORT || '5280', 10);
const frontendPort = parseInt(new URL(BASE_URL).port || '5273', 10);
const sshStateDir = path.resolve(__dirname, '.ssh-test-state');
const isolatedSshEnvironment = {
  BEAGLETERM_SSH_CONFIG: path.join(
    sshStateDir,
    process.platform === 'win32' ? 'config.windows' : 'config.posix'
  ),
  BEAGLETERM_SSH_KNOWN_HOSTS: path.join(sshStateDir, 'known_hosts'),
};
const isolatedRuntimeEnvironment = {
  // SocketPathBuilder uses UID as its per-user fallback namespace. A run-specific
  // value prevents the test app from reconnecting to a developer's persistent
  // local SessionServer while still exercising the real daemon discovery path.
  UID: `playwright-${process.pid}`,
};

export default defineConfig({
  testDir: './tests',
  workers: 1,
  retries: process.env.CI ? 1 : 0,
  reporter: [['html'], ['list']],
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
  ...(process.env.CI && {
    webServer: [
      {
        command: 'node fixtures/start-backend.mjs',
        port: backendPort,
        reuseExistingServer: false,
        timeout: 600_000,
        env: {
          ...process.env,
          ...isolatedSshEnvironment,
          ...isolatedRuntimeEnvironment,
          NUGET_PACKAGES: buildLayout.packages,
          DOTNET_CLI_USE_MSBUILD_SERVER: '0',
        },
      },
      {
        command: `pnpm --dir ../../src/BeagleTerm.Frontend dev --host 127.0.0.1 --port ${frontendPort}`,
        port: frontendPort,
        reuseExistingServer: false,
      },
    ],
  }),
});
