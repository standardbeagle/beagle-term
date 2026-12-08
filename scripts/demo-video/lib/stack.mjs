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
