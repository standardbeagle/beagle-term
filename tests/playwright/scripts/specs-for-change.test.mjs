// node --test tests/playwright/scripts/specs-for-change.test.mjs     (Fast Checks; no install needed)
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { SMOKE, choose, nameOfFile, namesIn, reasons } from './specs-for-change.mjs';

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
  const r = choose(changes, specs, 2, 10);
  assert.deepEqual(names(r), ['fits.spec.ts', 'plain.spec.ts']);
  assert.deepEqual(r.leftOut, []);
  assert.deepEqual(r.tooLong.map((c) => c.spec), ['long.spec.ts']);
  assert.deepEqual(names(choose(changes, specs, 1)), ['long.spec.ts']);
});

test('names what is too long for the job among its reasons', () => {
  assert.equal(reasons({ chosen: [], leftOut: [], tooLong: [{ spec: 'long.spec.ts' }] }, 12).at(-1),
    'not run, too long for this job: long.spec.ts');
  assert.deepEqual(reasons({ chosen: [], leftOut: [], tooLong: [] }, 12), []);
});
