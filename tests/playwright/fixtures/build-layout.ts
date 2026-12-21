import { mkdtempSync } from 'node:fs';
import { homedir, tmpdir } from 'node:os';
import { join, resolve, sep } from 'node:path';

const BUILD_ROOT_ENV = 'BEAGLE_PLAYWRIGHT_BUILD_ROOT';
const BUILD_RUN_ID_ENV = 'BEAGLE_PLAYWRIGHT_BUILD_RUN_ID';
const BUILD_ROOT_OWNED_ENV = 'BEAGLE_PLAYWRIGHT_OWNS_BUILD_ROOT';

export type PlaywrightBuildLayout = {
  root: string;
  packages: string;
  appOutput: string;
  appDll: string;
  sessionServerDevOutputBase: string;
  sessionServerOutput: string;
  selfContainedOutput: string;
  frameworkDependentOutput: string;
};

/**
 * Returns the shared isolated build layout used by global setup and webServer.
 * playwright.config.ts seeds the environment variable once so any Playwright
 * subprocess observes the same run-specific directory.
 */
export function getPlaywrightBuildLayout(): PlaywrightBuildLayout {
  const root = process.env[BUILD_ROOT_ENV];
  if (!root) {
    throw new Error(`${BUILD_ROOT_ENV} must be set by playwright.config.ts`);
  }

  const appOutput = resolve(root, 'bin', 'BeagleTerm', 'Debug', 'net10.0');
  return {
    root,
    // The caller's NuGet folder, else NuGet's own default: never one inside the build root. A package
    // folder per run made every CI run download every package again (3.6 min of a Windows smoke job's
    // restore), and the workflows' cache of ~/.nuget/packages saved a folder this build never used.
    // Sharing it is safe: NuGet locks while it extracts, and locked-mode restore checks each package's
    // hash against packages.lock.json. backend-build.mjs holds the same rule.
    packages: process.env.NUGET_PACKAGES?.trim() || resolve(homedir(), '.nuget', 'packages'),
    appOutput,
    appDll: resolve(appOutput, 'BeagleTerm.dll'),
    // LocalSessionBridge's dev probe walks four parents from the app output to
    // <isolated>/BeagleTerm.SessionServer/bin/Debug/net10.0.
    sessionServerDevOutputBase: `${resolve(root, 'BeagleTerm.SessionServer', 'bin')}${sep}`,
    sessionServerOutput: resolve(
      root,
      'BeagleTerm.SessionServer',
      'bin',
      'Debug',
      'net10.0'
    ),
    selfContainedOutput: resolve(appOutput, 'session-server', 'linux-x64'),
    frameworkDependentOutput: resolve(appOutput, 'session-server', 'linux-x64-fd'),
  };
}

export function seedPlaywrightBuildRoot(runId: number): void {
  if (!process.env[BUILD_ROOT_ENV]) {
    // A fresh directory of this run's own (mkdtemp: random, owner-only on Unix), never a name another run can predict.
    process.env[BUILD_ROOT_ENV] = mkdtempSync(join(tmpdir(), `beagle-term-playwright-${runId}-`));
    process.env[BUILD_RUN_ID_ENV] = String(runId);
    process.env[BUILD_ROOT_OWNED_ENV] = 'true';
  }
}
