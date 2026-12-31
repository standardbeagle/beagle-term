// node --test tests/playwright/scripts/specs-for-change.test.mjs     (Fast Checks; no install needed)
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { GROUP_SECONDS, SETUP_SECONDS, SMOKE, UNMEASURED_SECONDS, choose, measuredSeconds, nameOfFile, namesIn, reasons, secondsFor } from './specs-for-change.mjs';

const change = (path, text, lines = '') => ({ path, text, lines });
const names = (r) => r.chosen.map((c) => c.spec);

test('reads test ids and wire messages, and only file names that are names', () => {
  assert.deepEqual([...namesIn(`<div data-testid="post-card"> data-testid={\`row-\${id}\`} send('sm:connect') "post.answer" 'a word'`)].sort(),
    ['post-card', 'post.answer', 'row-', 'sm:connect']);
  assert.equal(nameOfFile('src/x/NoticeColumn.svelte'), 'NoticeColumn');
  assert.equal(nameOfFile('src/x/post-placement.ts'), 'post-placement');
  assert.equal(nameOfFile('src/x/index.ts'), null);
});

test('a changed spec comes first, then what mentions a changed line, then what mentions the file', () => {
  const specs = { 'a.spec.ts': "getByTestId('post-card')", 'b.spec.ts': "getByTestId('post-more')", 'c.spec.ts': 'nothing', 'd.spec.ts': 'x' };
  const r = choose([
    change('tests/playwright/tests/c.spec.ts', ''),
    change('src/F/PostCard.svelte', 'data-testid="post-card" data-testid="post-more"', '+data-testid="post-more"')
  ], specs, 5);
  assert.deepEqual(names(r), ['c.spec.ts', 'b.spec.ts', 'a.spec.ts']);
});

test('what many specs mention chooses nothing, and the smoke specs are never chosen twice', () => {
  const specs = Object.fromEntries(Array.from({ length: 13 }, (_, i) => [`s${i}.spec.ts`, "getByTestId('block')"]));
  specs[SMOKE[0]] = "getByTestId('rare')";
  const r = choose([change('src/F/Block.svelte', '', '+data-testid="block" data-testid="rare"')], specs, 5);
  assert.deepEqual(names(r), []);
});

test('says what is over the limit, and ignores unit tests and specs that are not on the Linux tier', () => {
  const specs = { 'a.spec.ts': "'sm:connect'", 'b.spec.ts': "'sm:connect'" };
  const r = choose([
    change('src/F/x.ts', '', "+'sm:connect'"),
    change('src/F/only.test.ts', '', "+'post.answer'"),
    change('tests/playwright/tests/on-windows.spec.ts', '')
  ], specs, 1);
  assert.deepEqual(names(r), ['a.spec.ts']);
  assert.deepEqual(r.leftOut.map((c) => c.spec), ['b.spec.ts']);
});

test('a file name is text, not a pattern', () => {
  const r = choose([change('src/F/Example-File[.ts', '')], { 'a.spec.ts': 'Example-File[ is here', 'b.spec.ts': 'Example-File' }, 5);
  assert.deepEqual(names(r), ['a.spec.ts']);
});

test('a spec that allows itself longer than the job has is not chosen, also when it is changed itself, and takes no place', () => {
  const specs = {
    'long.spec.ts': "test.setTimeout(3_000_000); 'sm:connect'",
    'fits.spec.ts': "test.setTimeout(600_000); 'sm:connect'",
    'plain.spec.ts': "page.waitForTimeout(3_000_000); 'sm:connect'"
  };
  const changes = [change('tests/playwright/tests/long.spec.ts', ''), change('src/F/x.ts', '', "+'sm:connect'")];
  const r = choose(changes, specs, 2, { maxMinutes: 10 });
  assert.deepEqual(names(r), ['fits.spec.ts', 'plain.spec.ts']);
  assert.deepEqual(r.leftOut, []);
  assert.deepEqual(r.tooLong.map((c) => c.spec), ['long.spec.ts']);
  assert.deepEqual(names(choose(changes, specs, 1)), ['long.spec.ts']);
});

const edited = (...specs) => specs.map((s) => change(`tests/playwright/tests/${s}`, ''));
const inRun = (r) => r.run.map((s) => s.spec);
const minutesFor = (specs, seconds) => (SETUP_SECONDS + GROUP_SECONDS * Math.ceil(specs / 4) + seconds) / 60;

test('changed specs take the time first, then the smoke specs, then the others; a shorter one still fits after one that does not', () => {
  const specs = { 'a.spec.ts': '', 'long.spec.ts': "'sm:connect' 'sm:exec'", 'short.spec.ts': "'sm:connect'", [SMOKE[0]]: '' };
  const measured = { 'a.spec.ts': 100, 'long.spec.ts': 90, 'short.spec.ts': 20, [SMOKE[0]]: 5 };
  const changes = [...edited('a.spec.ts'), change('src/F/x.ts', '', "+'sm:connect' 'sm:exec'")];
  const r = choose(changes, specs, 12, { maxMinutes: minutesFor(3, 125), measured });
  assert.deepEqual(inRun(r), ['a.spec.ts', SMOKE[0], 'short.spec.ts']);
  assert.deepEqual(r.noTime.map((s) => s.spec), ['long.spec.ts']);
  assert.deepEqual(r.changedNotRun, []);
  assert.deepEqual(inRun(choose(changes, specs, 12, { maxMinutes: minutesFor(2, 105), measured })), ['a.spec.ts', SMOKE[0]]);
});

test('of the changed specs the shortest come first, and what has no time is named with it', () => {
  const specs = { 'a.spec.ts': '', 'b.spec.ts': '', 'c.spec.ts': '' };
  const r = choose(edited(...Object.keys(specs)), specs, 12, { maxMinutes: minutesFor(2, 60), measured: { 'a.spec.ts': 200, 'b.spec.ts': 50, 'c.spec.ts': 10 } });
  assert.deepEqual(inRun(r), ['c.spec.ts', 'b.spec.ts']);
  assert.deepEqual(r.changedNotRun.map((s) => s.spec), ['a.spec.ts']);
  assert.ok(reasons(r, 12).includes('not run, no time left for: a.spec.ts (200 s)'));
});

test('each group of specs costs time beside its tests', () => {
  const specs = Object.fromEntries(['a', 'b', 'c', 'd', 'e'].map((n) => [`${n}.spec.ts`, '']));
  const measured = Object.fromEntries(Object.keys(specs).map((s) => [s, 0]));
  const maxMinutes = minutesFor(4, 0);
  assert.equal(choose(edited(...Object.keys(specs)), specs, 12, { maxMinutes, measured }).run.length, 4);
  assert.equal(choose(edited(...Object.keys(specs)), specs, 12, { maxMinutes, measured, group: 5 }).run.length, 5);
});

test('changed specs that do not fit are named, whatever kept them out', () => {
  const specs = { 'a.spec.ts': '', 'b.spec.ts': '', 'c.spec.ts': '', 'd.spec.ts': 'test.setTimeout(3_000_000)' };
  const r = choose(edited(...Object.keys(specs)), specs, 1, { maxMinutes: minutesFor(1, 50), measured: { 'a.spec.ts': 200, 'b.spec.ts': 50, 'c.spec.ts': 1, 'd.spec.ts': 1 } });
  assert.deepEqual(inRun(r), ['c.spec.ts']);
  assert.deepEqual(r.changedNotRun.map((s) => s.spec), ['d.spec.ts', 'b.spec.ts', 'a.spec.ts']);
  const said = reasons(r, 1);
  assert.ok(said.includes('CHANGED BUT NOT RUN: d.spec.ts b.spec.ts a.spec.ts'));
  assert.ok(said.includes('not run, over the limit of 1: b.spec.ts a.spec.ts'));
});

test('a changed smoke spec runs once, among the changed ones', () => {
  const r = choose(edited(SMOKE[1]), { [SMOKE[0]]: '', [SMOKE[1]]: '' }, 5);
  assert.deepEqual(inRun(r), [SMOKE[1], SMOKE[0]]);
  assert.deepEqual(names(r), [SMOKE[1]]);
});

test('a spec nothing measured gets the stated assumption, and the reasons say so', () => {
  const r = choose(edited('a.spec.ts', 'b.spec.ts'), { 'a.spec.ts': '', 'b.spec.ts': '' }, 5, { measured: { 'b.spec.ts': 0 } });
  assert.deepEqual(r.run.map((s) => s.seconds), [0, UNMEASURED_SECONDS]);
  assert.equal(secondsFor(r.run, 4), SETUP_SECONDS + GROUP_SECONDS + UNMEASURED_SECONDS);
  assert.match(reasons(r, 5)[1], /a\.spec\.ts .* 60 s assumed/);
  assert.match(reasons(r, 5)[0], /b\.spec\.ts .* 0 s  changed itself/);
});

test('takes the latest time of a group that passed, in whatever order the runs come', () => {
  const group = (endedAt, exitCode, seconds) => JSON.stringify({ endedAt, exitCode, seconds });
  assert.deepEqual(measuredSeconds([
    group('2026-12-30T10:00:00-06:00', 0, { 'a.spec.ts': 30, 'b.spec.ts': 7 }),
    group('2026-12-29T10:00:00-06:00', 0, { 'a.spec.ts': 20 }),
    group('2026-12-31T10:00:00-06:00', 1, { 'a.spec.ts': 3 }),
    group('2026-12-31T10:00:00-06:00', 0, null),
    'null', '{"cut o', ''
  ].join('\n')), { 'a.spec.ts': 30, 'b.spec.ts': 7 });
  assert.deepEqual(measuredSeconds(''), {});
});

test('names what is too long for the job among its reasons', () => {
  const none = { chosen: [], leftOut: [], noTime: [], tooLong: [], changedNotRun: [] };
  assert.equal(reasons({ ...none, tooLong: [{ spec: 'long.spec.ts' }] }, 12).at(-1),
    'not run, too long for this job: long.spec.ts');
  assert.deepEqual(reasons(none, 12), []);
});
