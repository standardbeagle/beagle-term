// node --test tests/playwright/scripts/run-e2e-linux.test.mjs     (Fast Checks; needs pwsh, no install)
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync, statSync } from 'node:fs';
import { delimiter, dirname, join } from 'node:path';
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const script = join(here, '../../../scripts/run-e2e-linux.ps1');
const scratch = join(here, '../../../test-results'); // ignored by git; never the shared temp directory (test-hygiene R9)

// Starts the script with a home where a file stands in the place of the lock's folder: it cannot take the machine's E2E
// lock there, so a run that gets past its settings ends at the lock instead of building and starting servers. Only that
// folder is blocked: pwsh itself needs a `.local` it can write to, and ends with 70 without one.
function start(t, { workers = '', anyTier = '1', specs = '', instance = '', args = ['tests/dock.spec.ts'] } = {}) {
  mkdirSync(scratch, { recursive: true });
  const home = mkdtempSync(join(scratch, 'e2e-linux-home-'));
  t.after(() => rmSync(home, { recursive: true, force: true }));
  mkdirSync(join(home, '.local/state'), { recursive: true });
  writeFileSync(join(home, '.local/state/beagle-e2e'), '');
  // Any tier, unless a test says otherwise: a spec left out on Linux would end the script before it looks at its settings.
  const env = { ...process.env, HOME: home, BEAGLE_E2E_ANY_TIER: anyTier, BEAGLE_E2E_SPECS: specs,
    BEAGLE_E2E_LOCK_WAIT_MIN: '0', BEAGLE_E2E_WORKERS: workers, BEAGLE_E2E_INSTANCE: instance };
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

// The same names as BeagleTermPaths.IsTestInstance: only on those does the reset between two tests end every terminal.
test('a name that is no test instance is refused before anything starts, with the reason', (t) => {
  for (const instance of ['e2e-batch', 'default', 'e2e-w', 'e2e-w1x', 'E2E']) {
    const r = start(t, { instance });
    assert.equal(r.exit, 2, r.out);
    assert.match(r.out, new RegExp(`BEAGLE_E2E_INSTANCE='${instance}' is no test instance`));
    assert.doesNotMatch(r.out, /another E2E stack/);
  }
  for (const instance of ['', 'e2e', 'ci', 'e2e-w90']) {
    assert.match(start(t, { instance }).out, /another E2E stack still holds this machine/, instance);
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

// Starts the script with a home where the named locks are taken: a folder stands in their place, which nobody can open, with
// whose it is beside it. A run that gets its locks ends at `pnpm`, a stand-in that fails, before it starts anything.
function startWithTaken(t, taken, specs, instance) {
  mkdirSync(scratch, { recursive: true });
  const home = mkdtempSync(join(scratch, 'e2e-linux-home-'));
  t.after(() => rmSync(home, { recursive: true, force: true }));
  const state = join(home, '.local/state/beagle-e2e');
  const bin = join(home, 'bin');
  mkdirSync(state, { recursive: true });
  mkdirSync(bin);
  writeFileSync(join(bin, 'pnpm'), '#!/bin/sh\nexit 9\n', { mode: 0o755 });
  for (const name of taken) {
    mkdirSync(join(state, `${name}.lock`));
    writeFileSync(join(state, `${name}.lock.owner`), `the owner of ${name}`);
  }
  const began = Date.now();
  const env = { ...process.env, HOME: home, PATH: `${bin}${delimiter}${process.env.PATH}`, BEAGLE_E2E_ANY_TIER: '', BEAGLE_E2E_SPECS: '',
    BEAGLE_E2E_WORKERS: '', BEAGLE_E2E_PREBUILT: '1', BEAGLE_E2E_LOCK_WAIT_MIN: '0', BEAGLE_E2E_INSTANCE: instance };
  const r = spawnSync('pwsh', ['-NoProfile', '-File', script, ...specs.map((s) => `tests/${s}`)], { encoding: 'utf8', env, timeout: 60_000 });
  // By when it was written: a run is named by the second, so this one can have the name of the test's before it.
  const written = (d) => statSync(join(runs, d, 'run.json'), { throwIfNoEntry: false })?.mtimeMs ?? 0;
  const made = existsSync(runs) ? readdirSync(runs).filter((d) => written(d) >= began) : [];
  t.after(() => made.forEach((d) => rmSync(join(runs, d), { recursive: true, force: true })));
  assert.equal(made.length, 1, `one run is in the journal: ${r.stdout}${r.stderr}`);
  return { exit: r.status, out: r.stdout, run: JSON.parse(readFileSync(join(runs, made[0], 'run.json'), 'utf8')) };
}
const runs = join(scratch, 'e2e');
const needsFixtures = (f) => /checkSshFixture|beagle-test-ssh|ssh:\/\//.test(readFileSync(join(specsDir, f), 'utf8'));
const linux = readdirSync(specsDir).filter((f) => f.endsWith('.spec.ts') && readFileSync(join(specsDir, f), 'utf8').startsWith('// e2e: linux'));
const plain = 'smoke.spec.ts';
const withFixtures = linux.find(needsFixtures);

test('a run that did not get the machine is in the journal, as one that judged nothing', (t) => {
  const r = startWithTaken(t, ['linux-stack-e2e-w91'], [plain], 'e2e-w91');
  assert.equal(r.exit, 2, r.out);
  assert.equal(r.run.notJudged, true);
  assert.equal(r.run.exit, 2);
  assert.match(r.run.reason, /still holds this machine after 0 min \(the owner of linux-stack-e2e-w91\)/);
});

test('a run with an instance of its own does not wait for another one\'s, nor for the fixtures it does not need', (t) => {
  const r = startWithTaken(t, ['linux-stack', 'linux-fixtures'], [plain], 'e2e-w91');
  assert.match(r.run.reason, /pnpm install in \S+ failed \(exit 9\)/, r.out);
  assert.equal(r.run.notJudged, false);
});

test('while another run has the fixtures, only the specs that need them are left out, by name', (t) => {
  const r = startWithTaken(t, ['linux-fixtures'], [plain, withFixtures], 'e2e-w91');
  assert.match(r.out, /another E2E run with the Docker fixtures still holds this machine/);
  assert.match(r.run.reason, /pnpm install/, r.out);
  assert.deepEqual(r.run.notRun, [withFixtures]);

  const alone = startWithTaken(t, ['linux-fixtures'], [withFixtures], 'e2e-w91');
  assert.equal(alone.exit, 2, alone.out);
  assert.equal(alone.run.notJudged, true);
  assert.match(alone.run.reason, new RegExp(`the owner of linux-fixtures\\); not run: ${withFixtures}`));
});
