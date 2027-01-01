#!/usr/bin/env node
// Runs the nine tasks of docs/design/claude-panel-summit/scoring-sheet.md in the agent's panel and in the agent's own
// interface in a terminal. Started by run.sh, inside its sandbox. Evidence: out/task<N>-<side>/{log.md,*.png,recording.webm}.
import {execFileSync, spawn} from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import net from 'node:net';
import path from 'node:path';
import {pathToFileURL, fileURLToPath} from 'node:url';
import {agy} from './lib/agy.mjs';
import {claude} from './lib/claude.mjs';
import {codex} from './lib/codex.mjs';
import {openEvidence} from './lib/evidence.mjs';
import {panelDriver, readPanel} from './lib/panel.mjs';
import {seedProject} from './lib/seed.mjs';
import {startTerminal, terminalDriver} from './lib/terminal.mjs';
import {tasks} from './tasks.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, '../..');
const flag = (name, dflt) => { const i = process.argv.indexOf(name); return i > 0 ? process.argv[i + 1] : dflt; };
const sides = flag('--side', 'panel,terminal').split(',');
const wanted = flag('--tasks', '1,2,3,4,5,6,7,8,9').split(',').map(Number);
const agent = {claude, agy, codex}[flag('--agent', 'claude')];
const model = flag('--model', agent.model);
const out = path.join(here, 'out');
fs.rmSync(out, {recursive: true, force: true});   // never mix an earlier run's evidence with this one's
fs.mkdirSync(out, {recursive: true});

// Free ports: several runs can share a runner.
const servers = [0, 0, 0].map(() => net.createServer().listen(0, '127.0.0.1'));
await Promise.all(servers.map((s) => new Promise((r) => (s.listening ? r() : s.once('listening', r)))));
const [frontPort, backPort, termPort] = servers.map((s) => String(s.address().port));
await Promise.all(servers.map((s) => new Promise((r) => s.close(r))));
const withPanel = sides.includes('panel');
const base = `http://127.0.0.1:${frontPort}/`;
const rootFile = path.join(out, '.root');
fs.rmSync(rootFile, {force: true});

// The real program for both sides. The mock file is empty unless task 9 fills it.
const side = fs.mkdtempSync(path.join(process.env.TMPDIR || '/tmp', 'claude-summit-'));
const bin = path.join(side, 'bin');
fs.mkdirSync(bin);
const mockFile = path.join(side, 'mock-url');
const mockConfig = path.join(side, 'mock-config');
fs.mkdirSync(mockConfig);
agent.refusals.configure(mockConfig);
const vars = {...agent.env(), SUMMIT_MODEL: model, SUMMIT_MOCK_FILE: mockFile, SUMMIT_MOCK_CONFIG: mockConfig, SUMMIT_MODE_FILE: path.join(side, 'mode')};
const wrapper = path.join(bin, agent.command);
fs.writeFileSync(wrapper, fs.readFileSync(path.join(here, agent.wrapper), 'utf8')
  .replace('\n', '\n' + Object.entries(vars).map(([k, v]) => `export ${k}='${v}'`).join('\n') + '\n'), {mode: 0o755});

const stack = withPanel && spawn('node', [path.join(repo, 'scripts/demo-video/start-demo-stack.mjs')], {
  stdio: ['ignore', fs.openSync(path.join(out, 'stack.log'), 'w'), 'inherit'],
  env: {...process.env, BEAGLE_DEMO_CONTAINER: '0', BEAGLE_DEMO_ROOT_FILE: rootFile,
    BEAGLE_DEMO_FRONTEND_PORT: frontPort, BEAGLE_DEMO_BACKEND_PORT: backPort},
});
let term, browser, mock, failed = 0;
try {
  const up = Date.now() + 180_000;
  while (withPanel && !(await new Promise((r) => http.get(base, (x) => { x.resume(); r(true); }).on('error', () => r(false))))) {
    if (Date.now() > up || stack.exitCode !== null) throw new Error('the app never came up; see out/stack.log');
    await new Promise((r) => setTimeout(r, 300));
  }
  const root = withPanel ? fs.readFileSync(rootFile, 'utf8').trim() : path.join(side, 'terminal');
  // The demo stack installs a scripted stand-in as `claude`; this comparison needs the real one.
  if (withPanel) fs.copyFileSync(wrapper, path.join(root, 'bin', agent.command));
  if (withPanel) agent.panel.prepareHome(path.join(root, 'home'));
  const env = {PATH: process.env.PATH, HOME: '/home/demo', USER: 'demo', LOGNAME: 'demo', SHELL: '/bin/bash', LANG: 'C.UTF-8',
    TERM: 'xterm-256color', COLORTERM: 'truecolor', TMPDIR: side, SUMMIT_TTYD: process.env.SUMMIT_TTYD, ...vars};
  term = startTerminal({root: side, bin, env, port: termPort});
  await term.up();
  mock = await agent.refusals.start();

  const {chromium} = await import(pathToFileURL(path.join(process.env.SUMMIT_ENGINE, 'node_modules/playwright/index.mjs')).href);
  browser = await chromium.launch({args: ['--disable-gpu']});
  const runAgent = (cwd, args, input) => execFileSync(wrapper, args, {cwd, env, input, encoding: 'utf8', timeout: 180_000});
  fs.writeFileSync(path.join(out, 'versions.txt'), [`BeagleTerm ${process.env.SUMMIT_COMMIT || 'see the report'}`,
    `${agent.product} ${runAgent(side, ['--version']).trim()}`, `model ${model}`, `viewport 1440x900`].join('\n') + '\n');

  // Warm the page once, so no task pays for Vite's first load.
  if (withPanel) { const warm = await browser.newPage(); await warm.goto(base, {timeout: 180_000}); await warm.waitForTimeout(8000); await warm.close(); }

  for (const n of wanted) for (const s of sides) {
    const cwd = seedProject(path.join(root, 'home', 'work', `task${n}-${s}`, 'paper-planes'));
    const ev = await openEvidence(browser, {out, side: s, task: n, url: s === 'panel' ? base : term.url,
      readText: s === 'panel' ? readPanel(agent) : async () => term.screen(), permissions: ['clipboard-read', 'clipboard-write']});
    const ui = s === 'panel' ? panelDriver(ev, {url: base, agent}) : terminalDriver(ev, term, agent);
    const ctx = {ev, ui, cwd, side: s, agent, wrapper, run: (args, input) => runAgent(cwd, args, input), base, env,
      pictures: path.join(root, 'home', 'pictures'),
      mock: {on: (mode) => { mock.set(mode); fs.writeFileSync(mockFile, mock.url); }, off: () => fs.rmSync(mockFile, {force: true})}};
    try {
      await tasks[n][s](ctx);
    } catch (e) {
      failed++;
      ev.note(`THE SCRIPT STOPPED: ${e.message.split('\n').slice(0, 12).join('\n')}`);
      console.log(`task ${n} ${s} stopped: ${e.stack}`);
      await ev.shot('stopped').catch(() => {});
    } finally {
      ctx.mock.off();
      await ev.close();
    }
  }
} finally {
  await browser?.close().catch(() => {});
  term?.stop();
  mock?.close();
  if (stack && stack.exitCode === null) { const gone = new Promise((r) => stack.once('exit', r)); stack.kill('SIGTERM'); await gone; }
  fs.rmSync(rootFile, {force: true});
  fs.rmSync(side, {recursive: true, force: true});
}
console.log(`SUMMIT done, ${failed} stopped`);
process.exit(failed ? 1 : 0);
