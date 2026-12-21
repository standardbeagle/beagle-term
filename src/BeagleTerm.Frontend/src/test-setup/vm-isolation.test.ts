import { describe, it, expect } from 'vitest';
import { spawnSync } from 'child_process';
import { resolve } from 'path';
import { HANG_MS } from './test-timeouts';

const frontend = resolve(__dirname, '../..');

/**
 * Two test files that run in the same worker must each get their own `vi.mock`.
 *
 * vitest 4 broke this under `pool: 'vmThreads'`: in the SECOND file a worker ran, a
 * `vi.mock('svelte')` reached the test file itself but not a source module that imported svelte,
 * which got the real one. 201 of our test files mock svelte so that `flushSync(fn)` runs `fn`
 * (the real one never does under vitest's server build), so every store test after the first in a
 * worker saw `cls`, Ctrl+L and closing do nothing. With four workers the damage depended on which
 * files happened to share one; with one (a one-core fleet booking) hundreds of tests failed, and
 * those that wait for an outcome each sat out the 120s hang bound — the run looked hung for 51
 * minutes. Upstream: vitest-dev/vitest#11284; fixed in vitest 5.
 *
 * This runs the suite's own config, narrowed to two identical probe files and one worker, in a
 * child vitest, so the pair always shares a worker however this run is scheduled.
 */
describe('test file isolation', () => {
  it('a second file in the same worker gets its own svelte mock in the modules it imports', () => {
    const env: NodeJS.ProcessEnv = {};
    for (const [k, v] of Object.entries(process.env)) if (!k.startsWith('VITEST') && k !== 'FLEET_RUN_CORES') env[k] = v;
    env.NO_COLOR = '1';
    const run = spawnSync(
      process.execPath,
      [resolve(frontend, 'node_modules/vitest/vitest.mjs'), 'run',
        '--config', resolve(frontend, 'src/test-setup/isolation-probe/vitest.probe.config.ts'),
        '--reporter', 'dot'],
      { cwd: frontend, env, encoding: 'utf8', timeout: HANG_MS }
    );
    // eslint-disable-next-line no-control-regex
    const output = `${run.stdout}\n${run.stderr}`.replace(/\x1b\[[0-9;]*m/g, '');
    expect(run.error, output).toBeUndefined();
    expect(output).toMatch(/Test Files\s+2 passed \(2\)/);
    expect(run.status, output).toBe(0);
  });
});
