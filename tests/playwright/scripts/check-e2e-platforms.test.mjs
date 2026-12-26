// node --test tests/playwright/scripts/check-e2e-platforms.test.mjs     (Fast Checks; no install needed)
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const script = join(here, 'check-e2e-platforms.mjs');
const scratch = join(here, '../../../test-results'); // ignored by git; never the shared temp directory (test-hygiene R9)

// Runs the check on a tests directory holding these specs, with e2e-platforms.json beside it when `list` is given.
function check(t, specs, { list, github = false } = {}) {
  mkdirSync(scratch, { recursive: true });
  const root = mkdtempSync(join(scratch, 'e2e-platforms-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  mkdirSync(join(root, 'tests'));
  for (const [name, text] of Object.entries(specs)) writeFileSync(join(root, 'tests', name), text);
  if (list) writeFileSync(join(root, 'e2e-platforms.json'), list);
  const env = { ...process.env, GITHUB_ACTIONS: github ? 'true' : '' };
  const r = spawnSync(process.execPath, [script, join(root, 'tests')], { encoding: 'utf8', env });
  return { exit: r.status, out: r.stdout, problems: r.stderr.split('\n').filter((l) => l.startsWith('  ')) };
}

const good = { 'a.spec.ts': '// e2e: linux\ntest();\n', 'b.spec.ts': '\ufeff// e2e: windows: drives WSL\r\ngoto("wsl://x");\r\n', 'c.spec.ts': '// e2e: linux and windows: runs bctl.exe there\ntest();\n' };

test('specs that say where they run pass, with a BOM and CRLF too', (t) => {
  const r = check(t, good);
  assert.deepEqual([r.exit, r.out.trim()], [0, 'e2e platforms: 3 specs, 1 linux, 1 windows, 1 both']);
});

test('a spec that does not say fails with one line giving the forms', (t) => {
  const r = check(t, { ...good, 'new.spec.ts': "import { test } from '@playwright/test';\n" });
  assert.equal(r.exit, 1);
  assert.equal(r.problems.length, 1);
  assert.match(r.problems[0], /new\.spec\.ts: line 1 does not say .*"\/\/ e2e: linux".*"\/\/ e2e: windows: <why>".*"\/\/ e2e: linux and windows: <why>"/);
});

test('the old list coming back fails with one line saying to delete it and move the values', (t) => {
  const r = check(t, good, { list: '{"specs":{"a.spec.ts":"linux"}}' });
  assert.equal(r.exit, 1);
  assert.equal(r.problems.length, 1);
  assert.match(r.problems[0], /git rm tests\/playwright\/e2e-platforms\.json.*line 1.*"\/\/ e2e: <value>"/);
});

test('on GitHub each problem is an annotation on the file it is about', (t) => {
  const r = check(t, { 'new.spec.ts': 'test();\n' }, { list: '{}', github: true });
  assert.match(r.out, /^::error file=tests\/playwright\/tests\/new\.spec\.ts,line=1::/m);
  assert.match(r.out, /^::error file=tests\/playwright\/e2e-platforms\.json,line=1::/m);
});

test('a windows or both line without a reason, an unknown value and a linux spec that drives WSL fail', (t) => {
  const r = check(t, { 'x.spec.ts': '// e2e: windows\n', 'y.spec.ts': '// e2e: mac\n', 'z.spec.ts': '// e2e: linux\ngoto("wsl://d");\n',
    'zb.spec.ts': '// e2e: linux and windows\n', 'zw.spec.ts': '// e2e: linux and windows: x\ngoto("wsl://d");\n' });
  assert.equal(r.exit, 1);
  assert.deepEqual(r.problems.map((p) => p.trim().split(':')[0]), ['x.spec.ts', 'y.spec.ts', 'z.spec.ts', 'zb.spec.ts', 'zw.spec.ts']);
});
