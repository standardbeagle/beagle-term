/**
 * Playwright global setup — runs once before all test suites.
 *
 * Creates the SSH Docker and Docker PTY fixtures for this run, and returns the teardown that
 * removes them when the run ends. Failures are non-blocking: tests that need these fixtures
 * will skip gracefully via their own beforeAll/beforeEach guards.
 *
 * The fixtures belong to the run (tests/playwright/fixtures/lifecycle.sh): labelled
 * tman.run=$TMAN_RUN_ID, removed by the teardown below, and reaped by tman if this process is
 * killed before it gets there. scripts/run-e2e.ps1's full run owns them itself and sets
 * BEAGLE_SKIP_FIXTURE_SETUP, so per-batch playwright processes neither create nor remove them.
 */

import { execFileSync, execSync } from 'child_process';
import { mkdirSync, readFileSync, rmSync, writeFileSync } from 'fs';
import { resolve } from 'path';
import { chromium } from '@playwright/test';
import { getPlaywrightBuildLayout } from './fixtures/build-layout';
import { laneCount } from './fixtures/lanes';

function quote(path: string): string {
  return `"${path.replace(/"/g, '\\"')}"`;
}

function run(command: string, cwd: string, timeout = 120_000): void {
  execSync(command, {
    cwd,
    stdio: 'inherit',
    timeout,
  });
}

function runDotnet(args: string[], cwd: string, packages: string, timeout = 180_000): void {
  execFileSync('dotnet', args, {
    cwd,
    stdio: 'inherit',
    timeout,
    env: {
      ...process.env,
      NUGET_PACKAGES: packages,
      DOTNET_CLI_USE_MSBUILD_SERVER: '0',
    },
  });
}

function shellQuote(value: string): string {
  return `'${value.replace(/'/g, `'\\''`)}'`;
}

/**
 * The environment a fixture script runs in. On Windows docker lives in WSL, and a Windows
 * variable reaches a WSL process only when WSLENV names it: without this the containers are
 * labelled with an empty run id, which nothing reaps.
 */
function fixtureEnv(): NodeJS.ProcessEnv {
  const rest = (process.env.WSLENV ?? '').split(':').filter((v) => v && v.split('/')[0] !== 'TMAN_RUN_ID');
  return { ...process.env, WSLENV: ['TMAN_RUN_ID/u', ...rest].join(':') };
}

function runFixtureScript(dir: string, script: string, timeout: number): void {
  const env = fixtureEnv();
  if (process.platform === 'win32') {
    const wslDir = execSync(`wsl wslpath -a ${quote(dir)}`, {
      encoding: 'utf8',
      stdio: 'pipe',
      timeout: 10_000,
    }).trim();

    execSync(`wsl bash -lc ${quote(`cd ${shellQuote(wslDir)} && bash ${script}`)}`, {
      stdio: 'pipe',
      timeout,
      env,
    });
  } else {
    execSync(`bash ${script}`, {
      cwd: dir,
      stdio: 'pipe',
      timeout,
      env,
    });
  }
}

function buildSessionServer(repoRoot: string): void {
  if (process.env.BEAGLE_SKIP_SESSION_SERVER_BUILD === 'true') {
    console.log('[global-setup] Skipping SessionServer build (BEAGLE_SKIP_SESSION_SERVER_BUILD=true)');
    return;
  }

  const sessionServerProj = resolve(repoRoot, 'src', 'BeagleTerm.SessionServer', 'BeagleTerm.SessionServer.csproj');
  const appProj = resolve(repoRoot, 'src', 'BeagleTerm', 'BeagleTerm.csproj');
  const layout = getPlaywrightBuildLayout();
  mkdirSync(layout.root, { recursive: true });

  const commonProperties = [
    `-p:IsolatedBuildRoot=${layout.root}`,
    '-p:SkipSessionServer=true',
    '-p:SkipFrontend=true',
    '--nologo',
    '-v:q',
  ];

  const lockFiles = execFileSync('git', ['ls-files', '*packages.lock.json'], {
    cwd: repoRoot,
    encoding: 'utf8',
  }).trim().split(/\r?\n/).filter(Boolean);
  const lockSnapshots = new Map(
    lockFiles.map((relativePath) => [relativePath, readFileSync(resolve(repoRoot, relativePath))])
  );

  console.log(`[global-setup] Building current source in ${layout.root}`);
  try {
    runDotnet(
      ['restore', appProj, '--locked-mode', '--disable-build-servers', ...commonProperties],
      repoRoot,
      layout.packages
    );
    runDotnet(
      ['restore', sessionServerProj, '--locked-mode', '--disable-build-servers', ...commonProperties],
      repoRoot,
      layout.packages
    );
    // The Playwright webServer launcher builds the app and local SessionServer before
    // starting the backend. Rebuilding those loaded outputs here races the running
    // daemon on Windows; global setup only needs the remote deployment artifacts.

    // WSL/SSH tests deploy from the app output's session-server/linux-x64 folders.
    // Build these here so those tests do not silently skip on fresh checkouts.
    //
    // `dotnet publish` never cleans its -o directory, so drop both payloads first (a removed
    // dependency must not keep shipping from an earlier run).
    rmSync(layout.selfContainedOutput, { recursive: true, force: true });
    rmSync(layout.frameworkDependentOutput, { recursive: true, force: true });
    runDotnet(
      [
        'publish', sessionServerProj, '-r', 'linux-x64', '-c', 'Debug', '--self-contained', 'true',
        '-o', layout.selfContainedOutput, '--disable-build-servers', ...commonProperties,
      ], repoRoot, layout.packages, 300_000
    );
    // The FD flavor MUST NOT share bin/obj with the SC one: the deps.json generator is
    // incremental on inputs that omit SelfContained, so a shared intermediate root ships the
    // SC deps.json in the FD payload and every FD daemon dies with "Could not resolve CoreCLR
    // path". Same pins as BeagleTerm.csproj's PublishSessionServer target (AGENTS.md).
    const fdRoot = layout.root.replace(/\\/g, '/').replace(/\/?$/, '/');
    runDotnet(
      [
        'publish', sessionServerProj, '-r', 'linux-x64', '-c', 'Debug', '--self-contained', 'false',
        `-p:OutputPath=${fdRoot}bin/BeagleTerm.SessionServer-fd/`,
        `-p:IntermediateOutputPath=${fdRoot}obj/BeagleTerm.SessionServer-fd/`,
        '-o', layout.frameworkDependentOutput, '--disable-build-servers', ...commonProperties,
      ], repoRoot, layout.packages, 300_000
    );
    const fdDeps = readFileSync(
      resolve(layout.frameworkDependentOutput, 'BeagleTerm.SessionServer.deps.json'), 'utf8'
    );
    if (fdDeps.includes('runtimepack')) {
      throw new Error(
        'linux-x64-fd BeagleTerm.SessionServer.deps.json lists runtime pack assets: the ' +
        'framework-dependent payload was built from the self-contained flavor and will not ' +
        'start on any host.'
      );
    }
  } finally {
    // Runtime-specific publish can rewrite project-reference lock graphs even
    // after a locked restore. Put back the exact pre-run bytes.
    for (const [relativePath, contents] of lockSnapshots) {
      writeFileSync(resolve(repoRoot, relativePath), contents);
    }
  }
}

function tryStartFixture(name: string, dir: string): void {
  try {
    runFixtureScript(dir, 'setup.sh', name === 'SSH Docker' ? 900_000 : 120_000);
    console.log(`[global-setup] ${name} fixture started for tman run '${process.env.TMAN_RUN_ID ?? ''}'`);
  } catch (err: unknown) {
    const msg = err instanceof Error ? err.message : String(err);
    console.log(`[global-setup] ${name} fixture not available (non-blocking): ${msg.split('\n')[0]}`);
  }
}

function removeFixture(name: string, dir: string): void {
  try {
    runFixtureScript(dir, 'teardown.sh', 120_000);
    console.log(`[global-teardown] ${name} fixture removed`);
  } catch (err: unknown) {
    const msg = err instanceof Error ? err.message : String(err);
    console.log(`[global-teardown] ${name} fixture teardown failed: ${msg.split('\n')[0]}`);
  }
}

/**
 * Loads the app once before any spec, when the frontend was only just started: CI's webServer in
 * playwright.config.ts (a fresh Vite per playwright process), or `run-e2e.ps1`, which sets
 * BEAGLE_E2E_COLD_FRONTEND when it had to start or restart it.
 *
 * A fresh Vite transforms every module on the first page load and optimizes dependencies on the
 * way, and the session daemon behind it starts its first PowerShell host at the same moment. On the
 * CI runner that first load took longer than the 30s test timeout, so the FIRST spec of every
 * batch failed in `page.goto` ("Test timeout of 30000ms exceeded") and passed on its retry — in one
 * run ports-drawer, stalled-requests, output-scroll-follow, pty-shift-enter and slash-commands, one
 * per batch, none of them about anything they test. A Windows test box, where the runner starts the
 * frontend for each run, lost the first three tests of a run the same way. Paying the cold load
 * here, under its own budget, gives every spec the warm app the rest of the batch gets.
 */
async function warmFrontend(): Promise<void> {
  if (!process.env.CI && !process.env.BEAGLE_E2E_COLD_FRONTEND) return;
  if (laneCount() !== 1) return;
  const baseUrl = process.env.BASE_URL || 'http://localhost:5273';
  const started = Date.now();
  const browser = await chromium.launch();
  try {
    const page = await browser.newPage();
    await page.goto(`${baseUrl}/?auto-session`, { timeout: 240_000 });
    await page
      .locator('.desktop-content:not(.hidden) .command-input textarea[placeholder*="Enter command"]')
      .waitFor({ state: 'visible', timeout: 240_000 });
    console.log(`[global-setup] Frontend warmed in ${((Date.now() - started) / 1000).toFixed(1)}s`);
  } catch (err: unknown) {
    // Not a gate: a frontend that cannot load fails the specs themselves, with their own evidence.
    const msg = err instanceof Error ? err.message : String(err);
    console.log(`[global-setup] Frontend warm-up did not finish (non-blocking): ${msg.split('\n')[0]}`);
  } finally {
    await browser.close();
  }
}

export default async function globalSetup(): Promise<(() => void) | void> {
  const fixturesDir = resolve(__dirname, 'fixtures');
  const repoRoot = resolve(__dirname, '..', '..');

  buildSessionServer(repoRoot);
  await warmFrontend();

  if (process.env.BEAGLE_SKIP_FIXTURE_SETUP === 'true') {
    console.log('[global-setup] Skipping optional fixture setup (BEAGLE_SKIP_FIXTURE_SETUP=true)');
    return;
  }

  // Only attempt Docker-based fixtures when Docker is available
  const hasDocker = (() => {
    try {
      const cmd = process.platform === 'win32' ? 'wsl docker info' : 'docker info';
      execSync(cmd, { stdio: 'pipe', timeout: 10_000 });
      return true;
    } catch {
      return false;
    }
  })();

  if (!hasDocker) {
    console.log('[global-setup] Docker not available — skipping fixture setup');
    return;
  }

  if (!process.env.TMAN_RUN_ID) {
    console.log('[global-setup] WARNING: TMAN_RUN_ID is not set, so nothing reaps the Docker fixtures if this ' +
      'run is killed. Run playwright through tman (tman e2e1 / tman e2e).');
  }
  const fixtures: Array<[string, string]> = [
    ['SSH Docker', resolve(fixturesDir, 'ssh')],
    ['Docker PTY', resolve(fixturesDir, 'docker')],
  ];
  // The teardown covers a setup that failed too: one that fails halfway leaves containers behind.
  for (const [name, dir] of fixtures) tryStartFixture(name, dir);
  return () => {
    for (const [name, dir] of fixtures) removeFixture(name, dir);
  };
}
