import { spawn, spawnSync } from 'node:child_process';
import { rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, resolve, sep } from 'node:path';

const buildRoot = process.env.BEAGLE_PLAYWRIGHT_BUILD_ROOT;
if (!buildRoot) throw new Error('BEAGLE_PLAYWRIGHT_BUILD_ROOT is required');

const backendPort = process.env.BACKEND_PORT || '5280';
const sessionServerProject = resolve(
  process.cwd(),
  '..',
  '..',
  'src',
  'BeagleTerm.SessionServer',
  'BeagleTerm.SessionServer.csproj'
);
const appProject = resolve(process.cwd(), '..', '..', 'src', 'BeagleTerm', 'BeagleTerm.csproj');
const sessionServerOutput = `${resolve(
  buildRoot,
  'BeagleTerm.SessionServer',
  'bin'
)}${sep}`;
const sessionServerDll = resolve(sessionServerOutput, 'Debug', 'net10.0', 'BeagleTerm.SessionServer.dll');

const prerequisite = spawnSync(
  'dotnet',
  [
    'build',
    sessionServerProject,
    '-c',
    'Debug',
    `-p:IsolatedBuildRoot=${buildRoot}`,
    `-p:BaseOutputPath=${sessionServerOutput}`,
    '-p:SkipSessionServer=true',
    '-p:SkipFrontend=true',
    '-p:RestoreLockedMode=true',
    '--disable-build-servers',
    '--nologo',
    '-v:q',
  ],
  { stdio: 'inherit', env: process.env }
);
if (prerequisite.status !== 0) process.exit(prerequisite.status ?? 1);

const backend = spawn(
  'dotnet',
  [
    'run',
    '--project',
    appProject,
    '-c',
    'Debug',
    `-p:IsolatedBuildRoot=${buildRoot}`,
    '-p:SkipSessionServer=true',
    '-p:SkipFrontend=true',
    '-p:RestoreLockedMode=true',
    '--',
    '--dev-server',
    '--port',
    backendPort,
  ],
  { stdio: 'inherit', env: process.env }
);

for (const signal of ['SIGINT', 'SIGTERM']) {
  process.on(signal, () => backend.kill(signal));
}
backend.on('exit', (code, signal) => {
  // Stop only this run's UID-namespaced daemon, then remove only the validated
  // PID-scoped root owned by this launcher. Never touch conventional/user outputs.
  spawnSync('dotnet', ['exec', sessionServerDll, '--stop-local'], {
    stdio: 'ignore',
    env: process.env,
    timeout: 10_000,
  });
  const tempRoot = `${resolve(tmpdir())}${sep}`.toLowerCase();
  const resolvedBuildRoot = resolve(buildRoot);
  const ownedRunId = process.env.BEAGLE_PLAYWRIGHT_BUILD_RUN_ID;
  const expectedBasename = ownedRunId ? `beagle-term-playwright-${ownedRunId}` : '';
  if (
    process.env.BEAGLE_PLAYWRIGHT_OWNS_BUILD_ROOT === 'true'
    && /^\d+$/.test(ownedRunId ?? '')
    && resolvedBuildRoot.toLowerCase().startsWith(tempRoot)
    && basename(resolvedBuildRoot) === expectedBasename
    && resolvedBuildRoot === resolve(tmpdir(), expectedBasename)
  ) {
    try { rmSync(resolvedBuildRoot, { recursive: true, force: true }); } catch { /* best effort */ }
  }
  if (signal) process.kill(process.pid, signal);
  else process.exit(code ?? 1);
});
