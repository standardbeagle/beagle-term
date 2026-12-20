import { spawn, spawnSync } from 'node:child_process';
import { rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, resolve, sep } from 'node:path';
import { buildBackend, missingBuild, runArguments, sessionServerDll } from './backend-build.mjs';

const buildRoot = process.env.BEAGLE_PLAYWRIGHT_BUILD_ROOT;
if (!buildRoot) throw new Error('BEAGLE_PLAYWRIGHT_BUILD_ROOT is required');

const backendPort = process.env.BACKEND_PORT || '5280';

// CI builds in a step of its own, so that a slow build is not taken for a server that never came up.
if (process.env.BEAGLE_E2E_BACKEND_BUILT === 'true') {
  const missing = missingBuild();
  if (missing) {
    console.error(`[start-backend] BEAGLE_E2E_BACKEND_BUILT=true, but ${missing} does not exist: run fixtures/build-backend.mjs first`);
    process.exit(1);
  }
} else {
  buildBackend();
}

const backend = spawn('dotnet', runArguments(backendPort), { stdio: 'inherit', env: process.env });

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
