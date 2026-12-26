// node --test tests/playwright/scripts/run-e2e-linux.test.mjs     (Fast Checks; needs pwsh, no install)
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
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
function start(t, { workers = '', anyTier = '1', specs = '', args = ['tests/dock.spec.ts'] } = {}) {
  mkdirSync(scratch, { recursive: true });
  const home = mkdtempSync(join(scratch, 'e2e-linux-home-'));
  t.after(() => rmSync(home, { recursive: true, force: true }));
  mkdirSync(join(home, '.local/state'), { recursive: true });
  writeFileSync(join(home, '.local/state/beagle-e2e'), '');
  // Any tier, unless a test says otherwise: a spec left out on Linux would end the script before it looks at its settings.
  const env = { ...process.env, HOME: home, BEAGLE_E2E_ANY_TIER: anyTier, BEAGLE_E2E_SPECS: specs,
    BEAGLE_E2E_LOCK_WAIT_MIN: '0', BEAGLE_E2E_WORKERS: workers };
  const r = spawnSync('pwsh', ['-NoProfile', '-File', script, ...args], { encoding: 'utf8', env, timeout: 60_000 });
  assert.equal(r.error, undefined);
  assert.notEqual(r.status, 70, `pwsh did not start: ${r.stdout}${r.stderr}`);
  return { exit: r.status, out: r.stdout };
}

test('more than one worker is refused before anything starts, with the reason', (t) => {
  for (const workers of ['2', '4', 'x']) {
    const r = start(t, { workers });
    assert.equal(r.exit, 2, r.out);
    assert.match(r.out, new RegExp(`BEAGLE_E2E_WORKERS='${workers}' does not work on Linux`));
    assert.doesNotMatch(r.out, /another E2E stack/);
  }
});

test('one worker, said or not, goes on to the lock', (t) => {
  for (const workers of ['', '1']) {
    const r = start(t, { workers });
    assert.match(r.out, /another E2E stack still holds this machine/);
    assert.doesNotMatch(r.out, /does not work on Linux/);
  }
});

// The tiers are read from the specs themselves, so a spec that changes its tier does not break these tests.
const specsDir = join(here, '../tests');
const ofTier = (tier) => readdirSync(specsDir).find((f) => f.endsWith('.spec.ts') && readFileSync(join(specsDir, f), 'utf8').startsWith(`// e2e: ${tier}`));

test('a run with no test in it is not green, and says why', (t) => {
  const windows = ofTier('windows');
  for (const [how, why] of [
    [{ args: [`tests/${windows}`] }, /NO TEST RAN: every selected spec runs only on Windows/],
    [{ args: [], specs: windows }, /NO TEST RAN: every selected spec runs only on Windows/],
    [{ args: ['tests/no-such.spec.ts'] }, /NO TEST RAN: there is no such spec in tests\/playwright\/tests: no-such\.spec\.ts/],
    [{ args: [`tests/${ofTier('linux')}`, 'tests/no-such.spec.ts'] }, /NO TEST RAN: there is no such spec in tests\/playwright\/tests: no-such\.spec\.ts/],
    [{ args: [], specs: 'no-such*' }, /NO TEST RAN: BEAGLE_E2E_SPECS='no-such\*' matches no spec/],
  ]) {
    const r = start(t, { anyTier: '', ...how });
    assert.equal(r.exit, 2, r.out);
    assert.match(r.out, why);
    assert.doesNotMatch(r.out, /another E2E stack/);
  }
});

test('a spec marked for both runs here, and on Windows too', (t) => {
  const both = ofTier('linux and windows');
  assert.match(start(t, { anyTier: '', args: [`tests/${both}`] }).out, /another E2E stack still holds this machine/);
  const tiers = spawnSync('pwsh', ['-NoProfile', '-Command', `. '${join(here, '../../../scripts/e2e-platforms.ps1')}'; $p = Read-E2ePlatforms '${join(here, '..')}'
    foreach ($s in '${both}', '${ofTier('linux\n')}', '${ofTier('windows')}', 'unsaid.spec.ts') { "$(Test-E2eTier $p $s 'linux') $(Test-E2eTier $p $s 'windows')" }`], { encoding: 'utf8' });
  assert.deepEqual(tiers.stdout.trim().split(/\r?\n/), ['True True', 'True False', 'False True', 'False True'], tiers.stderr);
});

test('a windows spec beside a linux one is left out by name, and the linux one goes on to the lock', (t) => {
  const r = start(t, { anyTier: '', args: [`tests/${ofTier('windows')}`, `tests/${ofTier('linux')}`] });
  assert.match(r.out, /1 selected spec\(s\) run only on Windows and are left out here/);
  assert.match(r.out, /another E2E stack still holds this machine/);
});
