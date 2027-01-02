// What makes scripts/demo-video/lib/stamp.mjs run a build step again, and what does not.
import assert from 'node:assert/strict';
import {execFileSync} from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {test} from 'node:test';
import {ensure, isUpToDate} from '../demo-video/lib/stamp.mjs';

/** A repository with one committed source file, and a step that "builds" it into the ignored out/. */
function project(t) {
  const repo = fs.mkdtempSync(path.join(os.tmpdir(), 'demo-stamp-'));
  t.after(() => fs.rmSync(repo, {recursive: true, force: true}));
  const write = (f, s) => { fs.mkdirSync(path.dirname(path.join(repo, f)), {recursive: true}); fs.writeFileSync(path.join(repo, f), s); };
  const git = (...a) => execFileSync('git', ['-c', 'user.name=t', '-c', 'user.email=t@example.com', ...a], {cwd: repo, stdio: 'pipe'});
  write('.gitignore', 'out/\n');
  write('src/a.txt', 'a');
  write('docs/b.txt', 'b');
  git('init', '-q'); git('add', '.'); git('commit', '-qm', 'one');
  const step = {name: 'app', repo, stamps: path.join(repo, 'out/stamps'), inputs: ['src'], settings: {flags: '-c Debug'},
    outputs: ['out/bin'], others: ['out/bin/tool']};
  const build = () => write('out/bin/app.dll', fs.readdirSync(path.join(repo, 'src')).join());
  assert.equal(ensure(step, build), true, 'the first time it runs');
  return {repo, write, git, step, build};
}
const skips = (p, step = p.step) => assert.equal(ensure(step, () => assert.fail('it ran')), false);
const runs = (p, step = p.step) => { assert.equal(ensure(step, p.build), true); skips(p, step); };

test('nothing changed: skipped', (t) => skips(project(t)));

test('a commit, a new date, a file elsewhere or an ignored file change nothing', (t) => {
  const p = project(t);
  p.write('docs/b.txt', 'changed'); p.write('out/log.txt', 'x');
  p.git('commit', '-qam', 'two');
  fs.utimesSync(path.join(p.repo, 'src/a.txt'), 1, 1);
  skips(p);
});

test('an uncommitted change runs, and so does taking it back', (t) => {
  const p = project(t);
  p.write('src/a.txt', 'b'); runs(p);
  p.write('src/a.txt', 'a'); runs(p);
});

test('a new, a renamed and a deleted file run', (t) => {
  const p = project(t);
  p.write('src/new.txt', 'n'); runs(p);
  fs.renameSync(path.join(p.repo, 'src/new.txt'), path.join(p.repo, 'src/other.txt')); runs(p);
  fs.rmSync(path.join(p.repo, 'src/a.txt')); runs(p);
});

test('other settings run', (t) => {
  const p = project(t);
  runs(p, {...p.step, settings: {flags: '-c Release'}});
});

test('a result that is gone, replaced or added to runs; what others write there does not', (t) => {
  const p = project(t);
  p.write('out/bin/tool', 'x'); skips(p);
  fs.rmSync(path.join(p.repo, 'out/bin/app.dll')); runs(p);
  p.write('out/bin/app.dll', 'built by someone else'); runs(p);
  p.write('out/bin/extra.dll', 'x'); runs(p);
  fs.rmSync(path.join(p.repo, 'out'), {recursive: true}); runs(p);
});

test('a step that failed runs again, also when the one before it had succeeded', (t) => {
  const p = project(t);
  p.write('src/a.txt', 'broken');
  assert.throws(() => ensure(p.step, () => { throw new Error('does not compile'); }), /does not compile/);
  p.write('src/a.txt', 'a');   // the inputs of the last success, but its results may be half replaced
  runs(p);
});

test('a change made while it builds is built next time', (t) => {
  const p = project(t);
  p.write('src/a.txt', 'b');
  ensure(p.step, () => { p.build(); p.write('src/a.txt', 'c'); });
  runs(p);
});

test('without git, with a damaged stamp or without its result, it runs every time', (t) => {
  const p = project(t);
  fs.writeFileSync(path.join(p.step.stamps, 'app.stamp'), '{"inputs":'); runs(p);
  const noResult = {...p.step, name: 'none', outputs: ['out/nothing']};
  ensure(noResult, () => {}); assert.equal(isUpToDate(noResult), false);
  fs.renameSync(path.join(p.repo, '.git'), path.join(p.repo, 'not-git'));
  assert.equal(ensure(p.step, p.build), true);
  assert.equal(ensure(p.step, p.build), true);
});
