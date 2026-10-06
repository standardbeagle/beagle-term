/**
 * Playwright global setup — runs once before all test suites.
 *
 * Attempts to start SSH Docker and Docker PTY fixtures if they aren't already
 * running. Failures are non-blocking: tests that need these fixtures will
 * skip gracefully via their own beforeAll/beforeEach guards.
 */

import { execFileSync, execSync } from 'child_process';
import { mkdirSync, readFileSync, rmSync, writeFileSync } from 'fs';
import { resolve } from 'path';
import { getPlaywrightBuildLayout } from './fixtures/build-layout';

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

function runFixtureSetup(name: string, dir: string, timeout: number): void {
  if (process.platform === 'win32') {
    const wslDir = execSync(`wsl wslpath -a ${quote(dir)}`, {
      encoding: 'utf8',
      stdio: 'pipe',
      timeout: 10_000,
    }).trim();

    execSync(`wsl bash -lc ${quote(`cd ${shellQuote(wslDir)} && bash setup.sh`)}`, {
      stdio: 'pipe',
      timeout,
    });
  } else {
    execSync('bash setup.sh', {
      cwd: dir,
      stdio: 'pipe',
      timeout,
    });
  }

  console.log(`[global-setup] ${name} fixture started`);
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
    runFixtureSetup(name, dir, name === 'SSH Docker' ? 900_000 : 120_000);
  } catch (err: unknown) {
    const msg = err instanceof Error ? err.message : String(err);
    console.log(`[global-setup] ${name} fixture not available (non-blocking): ${msg.split('\n')[0]}`);
  }
}

export default function globalSetup(): void {
  const fixturesDir = resolve(__dirname, 'fixtures');
  const repoRoot = resolve(__dirname, '..', '..');

  buildSessionServer(repoRoot);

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

  if (hasDocker) {
    tryStartFixture('SSH Docker', resolve(fixturesDir, 'ssh'));
    tryStartFixture('Docker PTY', resolve(fixturesDir, 'docker'));
  } else {
    console.log('[global-setup] Docker not available — skipping fixture setup');
  }
}
