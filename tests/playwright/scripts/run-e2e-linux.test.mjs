// node --test tests/playwright/scripts/run-e2e-linux.test.mjs     (Fast Checks; needs pwsh, no install)
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const script = join(here, '../../../scripts/run-e2e-linux.ps1');
const scratch = join(here, '../../../test-results'); // ignored by git; never the shared temp directory (test-hygiene R9)

// Starts the script with a home where a file stands in the place of the lock's folder: it cannot take the machine's E2E
// lock there, so a run that gets past its settings ends at the lock instead of building and starting servers. Only that
// folder is blocked: pwsh itself needs a `.local` it can write to, and ends with 70 without one.
function start(t, workers) {
  mkdirSync(scratch, { recursive: true });
  const home = mkdtempSync(join(scratch, 'e2e-linux-home-'));
  t.after(() => rmSync(home, { recursive: true, force: true }));
  mkdirSync(join(home, '.local/state'), { recursive: true });
  writeFileSync(join(home, '.local/state/beagle-e2e'), '');
  // Any tier: a spec left out on Linux would end the script, green, before it looks at its settings.
  const env = { ...process.env, HOME: home, BEAGLE_E2E_ANY_TIER: '1', BEAGLE_E2E_LOCK_WAIT_MIN: '0', BEAGLE_E2E_WORKERS: workers };
  const r = spawnSync('pwsh', ['-NoProfile', '-File', script, 'tests/dock.spec.ts'], { encoding: 'utf8', env, timeout: 60_000 });
  assert.equal(r.error, undefined);
  assert.notEqual(r.status, 70, `pwsh did not start: ${r.stdout}${r.stderr}`);
  return { exit: r.status, out: r.stdout };
}

test('more than one worker is refused before anything starts, with the reason', (t) => {
  for (const workers of ['2', '4', 'x']) {
    const r = start(t, workers);
    assert.equal(r.exit, 2, r.out);
    assert.match(r.out, new RegExp(`BEAGLE_E2E_WORKERS='${workers}' does not work on Linux`));
    assert.doesNotMatch(r.out, /another E2E stack/);
  }
});

test('one worker, said or not, goes on to the lock', (t) => {
  for (const workers of ['', '1']) {
    const r = start(t, workers);
    assert.match(r.out, /another E2E stack still holds this machine/);
    assert.doesNotMatch(r.out, /does not work on Linux/);
  }
});
