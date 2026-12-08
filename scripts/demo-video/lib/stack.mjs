// Act inside the running demo stack from a segment: run a shell command in the stack's own
// environment (its HOME, instance, socket namespace — the env.sh start-demo-stack.mjs writes), so
// `beaglectl` talks to the demo daemon and nothing else.
//
//   import {stackSh, beaglectl, stackSpawn} from '../../lib/stack.mjs';
//   await beaglectl('notice', 'post', '--title', 'Build finished');
//   const out = await stackSh('git -C ~/beagle-demo log --oneline | head -3');
//
// In the container (the default) the command runs through `docker exec` as the demo user, on
// the box the recording shows; natively it runs here under the same env. A call from a segment is
// NOT a BeagleTerm terminal: it carries no BEAGLE_PROCESS_TOKEN, so verbs that act AS a terminal
// refuse it ("no-identity"). For those, type the command into a terminal on camera instead.
import {execFile, spawn, spawnSync} from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const port = () => process.env.BEAGLE_DEMO_FRONTEND_PORT || '5373';
export const containerName = () => `bt-demo-${port()}`;
const CONTAINER_ENV = '/tmp/beagleterm-demo/env.sh';

let cached = null;
/** How to reach the stack: {container} or {envFile}. Throws if no stack is running. */
export function stackTarget() {
  if (cached) return cached;
  const name = containerName();
  if (spawnSync('docker', ['inspect', '-f', '{{.State.Running}}', name], {encoding: 'utf8'}).stdout?.trim() === 'true') {
    return (cached = {container: name});
  }
  const pointer = path.join(os.tmpdir(), `beagleterm-demo-${port()}.env`);
  if (fs.existsSync(pointer)) return (cached = {envFile: fs.readFileSync(pointer, 'utf8').trim()});
  throw new Error(`no demo stack on port ${port()} (no container ${name}, no ${pointer})`);
}

function argv(cmd) {
  const t = stackTarget();
  return t.container
    ? ['docker', ['exec', '-u', 'demo', t.container, 'bash', '-c', `. ${CONTAINER_ENV} && ${cmd}`]]
    : ['bash', ['-c', `. '${t.envFile}' && ${cmd}`]];
}

/** Run `cmd` (a bash command line) in the stack; resolves to stdout, rejects with stderr. */
export function stackSh(cmd, {timeout = 60_000} = {}) {
  const [file, args] = argv(cmd);
  return new Promise((resolve, reject) => {
    execFile(file, args, {timeout, maxBuffer: 16 << 20}, (err, stdout, stderr) => {
      if (err) reject(new Error(`stack: ${cmd}\n${stderr || err.message}`));
      else resolve(stdout);
    });
  });
}

/** Start `cmd` in the stack and return the child (for something that runs beside the take). */
export function stackSpawn(cmd) {
  const [file, args] = argv(cmd);
  return spawn(file, args, {stdio: ['ignore', 'pipe', 'pipe']});
}

const shq = (a) => `'${String(a).replace(/'/g, `'\\''`)}'`;

/** `beaglectl <args...>` in the stack; each argument is quoted for you. */
export function beaglectl(...args) {
  const opts = typeof args.at(-1) === 'object' ? args.pop() : {};
  return stackSh(['beaglectl', ...args].map(shq).join(' '), opts);
}

/**
 * "The window died": the stack kills its backend (the GUI process) by pid, leaving the daemon
 * and every terminal running, and starts a new backend after BEAGLE_DEMO_BACKEND_DOWN_MS (3000).
 * The page sees its connection drop and reconnects by itself.
 */
export async function killWindow() {
  const t = stackTarget();
  if (t.container) {
    await new Promise((res, rej) => execFile('docker', ['kill', '-s', 'USR2', t.container],
      (e) => (e ? rej(e) : res())));
  } else {
    const pid = Number(fs.readFileSync(path.join(path.dirname(t.envFile), 'stack.pid'), 'utf8'));
    process.kill(pid, 'SIGUSR2');
  }
}

/** The SessionServer dll inside the stack (for --upgrade-daemon and friends). */
export function serverDll() {
  const t = stackTarget();
  const repo = t.container ? '/opt/beagleterm' : path.resolve(path.dirname(new URL(import.meta.url).pathname), '..', '..', '..');
  return `${repo}/src/BeagleTerm.SessionServer/bin/Debug/net10.0/BeagleTerm.SessionServer.dll`;
}

/** Live-upgrade the stack's local daemon to a successor (Linux). Resolves to the client's line. */
export async function upgradeDaemon() {
  const out = await stackSh(`dotnet exec '${serverDll()}' --upgrade-daemon --local`, {timeout: 120_000});
  return out.trim().split('\n').filter((l) => l.startsWith('BEAGLE_UPGRADE')).pop() || out.trim();
}

/** The daemon's terminals (`beaglectl term list`), as an array of objects with at least processId. */
export async function terminals() {
  const j = JSON.parse(await beaglectl('term', 'list'));
  return Array.isArray(j) ? j : (j.processes || j.items || j.terminals || []);
}

/** The first terminal whose JSON mentions every string in `needles` (e.g. ['claude', 'api']). */
export async function findTerminal(needles, {timeout = 30_000} = {}) {
  const end = Date.now() + timeout;
  for (;;) {
    const hit = (await terminals()).find((t) => needles.every((n) => JSON.stringify(t).includes(n)));
    if (hit) return hit;
    if (Date.now() > end) throw new Error(`no terminal matching ${needles.join(' + ')}`);
    await new Promise((r) => setTimeout(r, 500));
  }
}
