// node --test tests/playwright/scripts/run-e2e-linux.test.mjs     (Fast Checks; needs pwsh, no install)
import { spawn, spawnSync } from 'node:child_process';
import { once } from 'node:events';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, rmdirSync, writeFileSync } from 'node:fs';
import { delimiter, dirname, join } from 'node:path';
import { describe, test } from 'node:test';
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

// ── Whole runs, with stand-ins ──────────────────────────────────────────────────────────────
// The script itself, in a small checkout of its own with two kinds of spec, on a home of its own. Everything it starts is
// the program below under another name: servers that answer, a playwright that passes, fixtures that only say they were asked for.
const standIn = `#!${process.execPath}
const fs = require('node:fs'), path = require('node:path');
const name = path.basename(process.argv[1]), args = process.argv.slice(2);
const after = (flag) => args[args.indexOf(flag) + 1];
const say = (line) => fs.appendFileSync(process.env.STAND_IN_LOG, line + '\\n');
const serve = (port) => require('node:http').createServer((q, r) => r.end('ok')).listen(Number(port), '127.0.0.1');
if (name === 'backend') serve(args[0]);
else if (name === 'bash') { say(path.basename(args[0], '.sh') + ' ' + path.basename(path.dirname(args[0]))); process.exit(Number(process.env.STAND_IN_SETUP ?? 0)); }
else if (name === 'pnpm' && args.includes('dev')) serve(after('--port'));
else if (name === 'pnpm' && args.includes('playwright')) {
  const specs = args.filter((a) => a.endsWith('.spec.ts')).map((a) => path.basename(a, '.spec.ts'));
  say('run ' + specs.join(' ') + ' as ' + process.env.BEAGLE_E2E_INSTANCE);
  // As the PTY host: a program of the run that outlives what started it.
  require('node:child_process').spawn(process.execPath, ['-e', 'setInterval(() => {}, 1000)', process.env.BEAGLE_E2E_TEMP_ROOT], { detached: true, stdio: 'ignore' }).unref();
  const failed = specs.includes(process.env.STAND_IN_FAILS) ? 1 : 0;
  const end = () => {
    fs.writeFileSync(process.env.PLAYWRIGHT_JSON_OUTPUT_NAME, JSON.stringify({ stats: { expected: 1, unexpected: failed, skipped: 0 }, suites: [] }));
    process.exit(failed);
  };
  // Holds its batch until the test takes the file away.
  const poll = () => (process.env.STAND_IN_HOLD && fs.existsSync(process.env.STAND_IN_HOLD) ? setTimeout(poll, 50) : end());
  poll();
}`;
const pwsh = spawnSync('sh', ['-c', 'command -v pwsh'], { encoding: 'utf8' }).stdout.trim();

function makeHome(t) {
  mkdirSync(scratch, { recursive: true });
  const home = mkdtempSync(join(scratch, 'e2e-linux-home-'));
  // A test that failed can leave servers of its run: they are the ones started from this home.
  t.after(() => { spawnSync('pkill', ['-KILL', '-f', `${home}/(bin|tmp)/`]); rmSync(home, { recursive: true, force: true }); });
  const state = join(home, '.local/state/beagle-e2e');
  mkdirSync(state, { recursive: true });
  mkdirSync(join(home, 'tmp'));
  mkdirSync(join(home, 'bin'));
  for (const name of ['backend', 'bash', 'pnpm', 'node', 'docker', 'dotnet']) writeFileSync(join(home, 'bin', name), standIn, { mode: 0o755 });
  const lock = (name) => join(state, `${name}.lock`);
  return {
    home, state,
    // A folder in a lock's place, which nobody can open as a file, with whose it is beside it.
    take: (name) => { rmSync(lock(name), { force: true }); mkdirSync(lock(name)); writeFileSync(`${lock(name)}.owner`, `the owner of ${name}`); },
    free: (name) => { rmSync(`${lock(name)}.owner`); rmdirSync(lock(name)); },
  };
}

function makeCheckout(home, name) {
  const root = join(home, name);
  mkdirSync(join(root, 'scripts'), { recursive: true });
  mkdirSync(join(root, 'tests/playwright/tests'), { recursive: true });
  for (const f of ['run-e2e-linux.ps1', 'e2e-platforms.ps1']) copyFileSync(join(here, '../../../scripts', f), join(root, 'scripts', f));
  // Not `pwsh` by another name: PowerShell puts its own folder first on PATH.
  writeFileSync(join(root, 'scripts/start-backend-e2e.ps1'), `param($Port, $Instance, $FrontendPort, [switch]$NoBuild)\n& '${join(home, 'bin/backend')}' $Port\n`);
  for (const spec of ['plain-a', 'plain-b']) writeFileSync(join(root, `tests/playwright/tests/${spec}.spec.ts`), '// e2e: linux\n');
  for (const spec of ['host-a', 'host-b']) writeFileSync(join(root, `tests/playwright/tests/${spec}.spec.ts`), '// e2e: linux\n// ssh://\n');
  return root;
}

function run(t, { home, root, specs, env = {} }) {
  const log = join(root, 'stand-in.log');
  writeFileSync(log, '');
  const child = spawn(pwsh, ['-NoProfile', '-File', join(root, 'scripts/run-e2e-linux.ps1'), ...specs.map((s) => `tests/${s}.spec.ts`)], {
    env: { ...process.env, HOME: home, TMPDIR: join(home, 'tmp'), PATH: `${join(home, 'bin')}${delimiter}${process.env.PATH}`,
      BEAGLE_E2E_ANY_TIER: '', BEAGLE_E2E_SPECS: '', BEAGLE_E2E_WORKERS: '', BEAGLE_E2E_PREBUILT: '1', BEAGLE_E2E_BATCH: '1',
      BEAGLE_E2E_STOP_AFTER_MIN: '', BEAGLE_E2E_LOCK_WAIT_MIN: '1', BEAGLE_E2E_INSTANCE: '', STAND_IN_LOG: log, ...env } });
  t.after(() => child.kill());
  let out = '';
  child.stdout.on('data', (d) => { out += d; });
  child.stderr.on('data', (d) => { out += d; });
  const steps = () => readFileSync(log, 'utf8').split('\n').filter(Boolean);
  const ended = once(child, 'close').then(([exit]) => {
    const dirs = readdirSync(join(root, 'test-results/e2e')).filter((d) => /^\d{8}-\d{6}$/.test(d));
    const journals = dirs.map((d) => JSON.parse(readFileSync(join(root, 'test-results/e2e', d, 'run.json'), 'utf8')));
    return { exit, out, steps: steps(), run: journals.find((j) => j.pid === child.pid) };
  });
  const until = async (what, seen) => {
    for (const end = Date.now() + 30_000; !seen(out, steps());) {
      assert.ok(Date.now() < end && child.exitCode === null, `${what} did not happen: ${out}`);
      await new Promise((r) => setTimeout(r, 50));
    }
  };
  return { ended, until };
}

// Nothing of a run outlives it but the empty lock files and the journal.
function assertNothingLeft({ home, state }, ...roots) {
  assert.deepEqual(readdirSync(join(home, 'tmp')).filter((f) => f.startsWith('bt-')), []);
  const owners = [state, ...roots.map((r) => join(r, 'test-results/e2e'))].flatMap((d) => readdirSync(d).filter((f) => f.endsWith('.owner')));
  assert.deepEqual(owners, []);
  assert.equal(spawnSync('pgrep', ['-af', `${home}/(bin|tmp)/`], { encoding: 'utf8' }).stdout, '');
}

const allStacks = ['linux-stack', 'linux-stack-e2e-w1', 'linux-stack-e2e-w2', 'linux-stack-e2e-w3'];

// Each on a home of its own, and most of their time is waiting.
describe('whole runs', { concurrency: 4 }, () => {
  test('two runs from two checkouts go at the same time, each on an instance of its own, and leave nothing', async (t) => {
    const h = makeHome(t);
    const [one, two] = ['one', 'two'].map((n) => makeCheckout(h.home, n));
    const hold = join(h.home, 'hold');
    writeFileSync(hold, '');
    const a = run(t, { ...h, root: one, specs: ['plain-a'], env: { STAND_IN_HOLD: hold } });
    await a.until('the first batch', (_, steps) => steps.length > 0);
    const b = await run(t, { ...h, root: two, specs: ['plain-a'] }).ended;
    assert.equal(b.exit, 0, b.out);
    assert.equal(b.run.instance, 'e2e-w1');
    assert.deepEqual(b.steps, ['run plain-a as e2e-w1']);
    rmSync(hold);
    const first = await a.ended;
    assert.equal(first.exit, 0, first.out);
    assert.equal(first.run.instance, 'e2e');
    assertNothingLeft(h, one, two);
  });

  test('a run waits only when every instance is taken, and goes on when one is free', async (t) => {
    const h = makeHome(t);
    const root = makeCheckout(h.home, 'one');
    allStacks.forEach(h.take);
    const r = run(t, { ...h, root, specs: ['plain-a'] });
    await r.until('the wait', (out) => /another E2E stack runs on this machine \(the owner of linux-stack;.*linux-stack-e2e-w3\); waiting/.test(out));
    h.free('linux-stack-e2e-w2');
    const { exit, out, run: journal } = await r.ended;
    assert.equal(exit, 0, out);
    assert.equal(journal.instance, 'e2e-w2');
  });

  test('a run given its instance waits for that one only, and is in the journal as one that judged nothing', async (t) => {
    const h = makeHome(t);
    const root = makeCheckout(h.home, 'one');
    h.take('linux-stack-e2e-w90');
    const env = { BEAGLE_E2E_INSTANCE: 'e2e-w90', BEAGLE_E2E_LOCK_WAIT_MIN: '0' };
    const r = await run(t, { ...h, root, specs: ['plain-a'], env }).ended;
    assert.equal(r.exit, 2, r.out);
    assert.equal(r.run.notJudged, true);
    assert.equal(r.run.exit, 2);
    assert.match(r.run.reason, /another E2E stack still holds this machine after 0 min \(the owner of linux-stack-e2e-w90\)/);
    h.free('linux-stack-e2e-w90');
    [...allStacks, 'linux-fixtures'].forEach(h.take);
    const free = await run(t, { ...h, root, specs: ['plain-a'], env }).ended;
    assert.equal(free.exit, 0, free.out);
    assert.equal(free.run.instance, 'e2e-w90');
  });

  test('a second run in the same checkout waits for the first', async (t) => {
    const h = makeHome(t);
    const root = makeCheckout(h.home, 'one');
    const hold = join(h.home, 'hold');
    writeFileSync(hold, '');
    const a = run(t, { ...h, root, specs: ['plain-a'], env: { STAND_IN_HOLD: hold } });
    await a.until('the first batch', (_, steps) => steps.length > 0);
    const b = run(t, { ...h, root, specs: ['plain-b'] });
    await b.until('the wait', (out) => /another E2E run in this checkout runs on this machine/.test(out));
    rmSync(hold);
    const [first, second] = [await a.ended, await b.ended];
    assert.deepEqual([first.exit, second.exit], [0, 0], first.out + second.out);
    assert.equal(second.run.instance, 'e2e', 'the first had given it back');
    assertNothingLeft(h, root);
  });

  test('free fixtures are used first, by batches of their own, and given back before the other specs', async (t) => {
    const h = makeHome(t);
    const root = makeCheckout(h.home, 'one');
    const { exit, out, steps, run: journal } = await run(t, { ...h, root, specs: ['plain-a', 'host-a', 'host-b'] }).ended;
    assert.equal(exit, 0, out);
    assert.equal(journal.fixtures, 'up');
    assert.deepEqual(steps, ['setup ssh', 'setup docker', 'run host-a as e2e', 'run host-b as e2e', 'teardown ssh', 'teardown docker', 'run plain-a as e2e']);
    assertNothingLeft(h, root);
  });

  test('taken fixtures delay the specs that need them, and not the others', async (t) => {
    const h = makeHome(t);
    const root = makeCheckout(h.home, 'one');
    h.take('linux-fixtures');
    const r = run(t, { ...h, root, specs: ['host-a', 'plain-a', 'plain-b'] });
    await r.until('the wait', (out) => /another E2E run with the Docker fixtures runs on this machine \(the owner of linux-fixtures\); waiting/.test(out));
    h.free('linux-fixtures');
    const { exit, out, steps, run: journal } = await r.ended;
    assert.equal(exit, 0, out);
    assert.deepEqual(journal.notRun, []);
    assert.deepEqual(steps, ['run plain-a as e2e', 'run plain-b as e2e', 'setup ssh', 'setup docker', 'run host-a as e2e', 'teardown ssh', 'teardown docker']);
    assertNothingLeft(h, root);
  });

  test('fixtures that stay taken leave out only the specs that need them, by name', async (t) => {
    const h = makeHome(t);
    const root = makeCheckout(h.home, 'one');
    h.take('linux-fixtures');
    const env = { BEAGLE_E2E_LOCK_WAIT_MIN: '0' };
    const r = await run(t, { ...h, root, specs: ['host-a', 'plain-a'], env }).ended;
    assert.equal(r.exit, 2, r.out);
    assert.deepEqual(r.steps, ['run plain-a as e2e']);
    assert.deepEqual(r.run.notRun, ['host-a.spec.ts']);
    assert.equal(r.run.notJudged, false);

    const alone = await run(t, { ...h, root, specs: ['host-a'], env }).ended;
    assert.equal(alone.exit, 2, alone.out);
    assert.equal(alone.run.notJudged, true);
    assert.match(alone.run.reason, /the owner of linux-fixtures\); not run: host-a\.spec\.ts/);
  });

  test('fixtures that cannot be set up are removed, and a failure before them still counts', async (t) => {
    const h = makeHome(t);
    const root = makeCheckout(h.home, 'one');
    const first = await run(t, { ...h, root, specs: ['host-a', 'plain-a'], env: { STAND_IN_SETUP: '1' } }).ended;
    assert.equal(first.exit, 2, first.out);
    assert.equal(first.run.notJudged, true);
    assert.deepEqual(first.steps, ['setup ssh', 'teardown ssh', 'teardown docker']);

    h.take('linux-fixtures');
    const r = run(t, { ...h, root, specs: ['host-a', 'plain-a'], env: { STAND_IN_SETUP: '1', STAND_IN_FAILS: 'plain-a' } });
    await r.until('the wait', (out) => /with the Docker fixtures runs on this machine/.test(out));
    h.free('linux-fixtures');
    const later = await r.ended;
    assert.equal(later.exit, 1, later.out);
    assert.equal(later.run.notJudged, false);
    assert.deepEqual(later.run.notRun, ['host-a.spec.ts']);
    assertNothingLeft(h, root);
  });
});
