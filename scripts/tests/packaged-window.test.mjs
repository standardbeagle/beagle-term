// How a packaged window is ended (../packaged-window.mjs), with a stand-in for the package: an app with a web process of its
// own, both node. Linux only: the stand-in's names and links are, and on Windows and macOS the real window is the test.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { after, test } from 'node:test';
import { startPackagedWindow } from '../packaged-window.mjs';

const source = fs.mkdtempSync(path.join(os.tmpdir(), 'packaged-window-'));
after(() => fs.rmSync(source, { recursive: true, force: true }));
fs.mkdirSync(path.join(source, 'wwwroot'));
fs.writeFileSync(path.join(source, 'wwwroot', 'index.html'), '<html><head></head></html>');
fs.symlinkSync(process.execPath, path.join(source, 'WebKitWebProcess'));
// Like the real one, the web process is not told to end: it ends when its connection to the app does.
fs.writeFileSync(path.join(source, 'BeagleTerm'), `#!${process.execPath}
const { spawn } = require('node:child_process');
const how = process.env.STAND_IN;
const web = spawn(__dirname + '/WebKitWebProcess', ['-e', \`
  console.error('the web process says something');
  process.stdin.on('end', () => { if (process.env.STAND_IN !== 'web process stays') process.exit(); }).resume();
  setInterval(() => {}, 1000);
  console.log('web process ' + process.pid);
\`], { stdio: ['pipe', 'inherit', 'inherit'] });
if (how !== 'dies of the signal') process.on('SIGTERM', () => {
  console.log('asked to close');
  if (how === 'stays open') return;
  web.stdin.end();
  setTimeout(() => process.exit(0), 300);
});
setInterval(() => {}, 1000);
`, { mode: 0o755 });

const alive = (pid) => {
  try { return !/^State:\s+Z/m.test(fs.readFileSync(`/proc/${pid}/status`, 'utf8')); } catch { return false; }
};

/** Starts the stand-in, ends it, and says what came of it. */
async function endOf(t, how) {
  const said = [];
  t.mock.method(console, 'log', (...words) => said.push(words.join(' ')));
  const app = startPackagedWindow(source, 'stand-in', '', ({ env }) => { env.STAND_IN = how; });
  let web;
  for (const end = Date.now() + 20_000; !web && Date.now() < end; await new Promise((r) => setTimeout(r, 50)))
    web = Number(/web process (\d+)/.exec(app.printed())?.[1]);
  assert.ok(web, `the stand-in did not start: ${app.ended} ${app.printed()}`);
  const began = Date.now();
  const wrong = await app.stop(1500);
  const end = { wrong, web, log: said.join('\n'), took: Date.now() - began, dir: app.dir, webAlive: alive(web) };
  if (end.webAlive) process.kill(web, 'SIGKILL');
  return end;
}

const only = { skip: process.platform !== 'linux' };

test('a window closes in order, and the log says which, when, and what it wrote', only, async (t) => {
  const end = await endOf(t, 'closes');
  assert.equal(end.wrong, null);
  assert.equal(end.webAlive, false);
  assert.ok(!fs.existsSync(end.dir));
  assert.match(end.log, /packaged-window\.test\.mjs/);
  assert.match(end.log, /\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z/);
  assert.match(end.log, new RegExp(`\\b${end.web}\\b`));
  assert.match(end.log, /asked to close/);
  assert.match(end.log, /the web process says something/);
});

test('a web process that outlives its window is a failure, and is ended', only, async (t) => {
  const end = await endOf(t, 'web process stays');
  assert.match(end.wrong, new RegExp(`web process.*\\b${end.web}\\b`));
  assert.equal(end.webAlive, false);
});

test('a window that does not close is a failure after a bounded wait', only, async (t) => {
  const end = await endOf(t, 'stays open');
  assert.match(end.wrong, /did not close/);
  assert.equal(end.webAlive, false);
  assert.ok(end.took >= 1500, `${end.took} ms`);
});

test('a window that dies of the signal did not close in order', only, async (t) => {
  assert.match((await endOf(t, 'dies of the signal')).wrong, /SIGTERM/);
});
