// Act inside the running demo stack from a segment: run a shell command in the stack's own
// environment (its HOME, instance, socket namespace — the env.sh start-demo-stack.mjs writes), so
// `bctl` talks to the demo daemon and nothing else.
//
//   import {stackSh, bctl, stackSpawn} from '../../lib/stack.mjs';
//   await bctl('notice', 'post', '--title', 'Build finished');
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

/** Where a native stack says where it is: under this user's home. In the shared temp directory anyone could say it, and it is sourced. */
export const stackPointer = (frontendPort) => path.join(os.homedir(), '.cache', 'beagleterm-demo', `${frontendPort}.env`);

let cached = null;
/** How to reach the stack: {container} or {envFile}. Throws if no stack is running. */
export function stackTarget() {
  if (cached) return cached;
  const name = containerName();
  if (spawnSync('docker', ['inspect', '-f', '{{.State.Running}}', name], {encoding: 'utf8'}).stdout?.trim() === 'true') {
    return (cached = {container: name});
  }
  const pointer = stackPointer(port());
  if (fs.existsSync(pointer)) return (cached = {envFile: fs.readFileSync(pointer, 'utf8').trim()});
  throw new Error(`no demo stack on port ${port()} (no container ${name}, no ${pointer})`);
}

function argv(cmd) {
  const t = stackTarget();
  return t.container
    ? ['docker', ['exec', '-u', 'demo', t.container, 'bash', '-c', `. ${CONTAINER_ENV} && ${cmd}`]]
    : ['bash', ['-c', `. "$1" && ${cmd}`, 'bash', t.envFile]];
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

/** Tell the scripted stand-in (lib/fake-agent.sh, `cued <name>`) to take its next step: the picture follows the voice. */
export const cue = (name) => stackSh(`mkdir -p "$HOME/.cache/demo-cue" && touch "$HOME/.cache/demo-cue/${name}"`);

/** Start `cmd` in the stack and return the child (for something that runs beside the take). */
export function stackSpawn(cmd) {
  const [file, args] = argv(cmd);
  return spawn(file, args, {stdio: ['ignore', 'pipe', 'pipe']});
}

const shq = (a) => `'${String(a).replace(/'/g, `'\\''`)}'`;

/** `bctl <args...>` in the stack; each argument is quoted for you. */
export function bctl(...args) {
  const opts = typeof args.at(-1) === 'object' ? args.pop() : {};
  return stackSh(['bctl', ...args].map(shq).join(' '), opts);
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

/**
 * Resolves when the new window's backend answers. A page opened before that warns that settings were not loaded, which the app
 * never shows: there the window and its backend start together.
 */
export const windowBack = () => stackSh('port=$(basename "$BEAGLE_DEV_TOKEN_FILE" .token) && port=${port#devserver-} && '
  + 'for i in $(seq 1 100); do curl -sf --max-time 2 -o /dev/null "http://127.0.0.1:$port/health/session-capacity" && exit 0; sleep 0.2; done; '
  + 'echo "the backend on port $port did not come back" >&2; exit 1');

/**
 * "Another computer": the stack's window and session server end, their data directory is put aside, and both start
 * again with an empty one. The home folder stays. Resolves once the old data is gone; the window needs a moment more.
 */
export async function freshComputer() {
  if (!stackTarget().container) throw new Error('freshComputer needs the container stack: it ends every session server of its user');
  await killWindow();
  const data = '/tmp/beagleterm-demo/data/instances/demo';
  await stackSh(`pkill -x beagle-sessiond; for i in $(seq 20); do pgrep -x beagle-sessiond >/dev/null || break; sleep 0.1; done
    ! pgrep -x beagle-sessiond && mv ${data} ${data}.old-computer`);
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

/** The daemon's terminals (`bctl term list`), as an array of objects with at least processId. */
export async function terminals() {
  const j = JSON.parse(await bctl('term', 'list'));
  return Array.isArray(j) ? j : (j.processes || j.items || j.terminals || []);
}

/** The first terminal whose JSON mentions every string in `needles` (e.g. ['claude', 'api']). */
export async function findTerminal(needles, {timeout = 30_000} = {}) {
  const end = Date.now() + timeout;
  for (;;) {
    const hit = (await terminals()).find((t) => needles.every((n) => JSON.stringify(t).includes(n)));
    if (hit) return hit;
    if (Date.now() > end) {
      const seen = (await terminals().catch(() => [])).map((t) => `${t.processId?.slice(0, 8)} ${t.command ?? ''} | ${t.title ?? ''} | ${t.name ?? ''}`);
      throw new Error(`no terminal matching ${needles.join(' + ')}; terminals: ${seen.join('; ')}`);
    }
    await new Promise((r) => setTimeout(r, 500));
  }
}

/**
 * Evidence for a suspected app bug, taken while it is happening: a screenshot of the page, its last
 * console lines, and every log the stack's backend and daemon have written (GUI debug log, daemon
 * server log), copied out of the stack to scripts/demo-video/out/diag/<name>-<time>/ on the machine
 * that ran the take. Never throws: a failed collection must not end the take it is documenting.
 */
export async function collectDiag(page, name, {note = '', consoleLines = []} = {}) {
  const here = path.dirname(new URL(import.meta.url).pathname);
  const rel = `out/diag/${name}-${new Date().toISOString().replace(/[:.]/g, '-')}`;
  const local = path.resolve(here, '..', rel);
  fs.mkdirSync(local, {recursive: true});
  fs.writeFileSync(path.join(local, 'note.txt'), `${note}\n`);
  if (consoleLines.length) fs.writeFileSync(path.join(local, 'console.txt'), consoleLines.join('\n') + '\n');
  await page.screenshot({path: path.join(local, 'page.png')}).catch(() => {});
  // Inside the stack the same directory is reachable through the repo mount (or is the same path).
  const inStack = stackTarget().container ? `/opt/beagleterm/scripts/demo-video/${rel}` : local;
  await stackSh(`root=$(dirname "$BEAGLE_LOG_DIR"); mkdir -p '${inStack}/logs' && ` +
    `find "$root" "$HOME"/.beagle-term* -name '*.log' -size -20M 2>/dev/null | while read -r f; do ` +
    `cp "$f" '${inStack}/logs/'"$(echo "$f" | tr / _)"; done; ps -eo pid,etime,pcpu,rss,args > '${inStack}/ps.txt'`,
  {timeout: 30_000}).catch((e) => fs.writeFileSync(path.join(local, 'collect-error.txt'), String(e)));
  console.log(`  diag: ${name} -> ${local}`);
  return local;
}

/**
 * Turn on the stack's stand-in fleet (lib/demo-tman.mjs): from now on its tman answers with one
 * machine's queues, so the rail's Fleet lens and the status bar's FLEET have something to show.
 */
export function enableFleet() {
  return stackSh('mkdir -p "$BEAGLE_FAKE_TMAN_DIR" && touch "$BEAGLE_FAKE_TMAN_DIR/enabled"');
}

/**
 * In the container only the frontend port is published, so anything the window loads straight from
 * a loopback server inside the stack (the image viewer's file URL, a browser panel's proxy) cannot
 * load in the recording browser. Route those requests into the stack (lib/fetch-loopback.py) and
 * answer them from there. GET only; a native stack needs none of this.
 */
export async function bridgeLoopback(page) {
  if (!stackTarget().container) return;
  const front = String(port());
  const script = '/opt/beagleterm/scripts/demo-video/lib/fetch-loopback.py';
  await page.route(/^http:\/\/(127\.0\.0\.1|localhost):\d+\//, async (route) => {
    const u = new URL(route.request().url());
    if (u.port === front || route.request().method() !== 'GET') return route.continue();
    try {
      const [st, ct, b64 = ''] = (await stackSh(`python3 ${script} ${shq(u.href)}`)).split('\n');
      await route.fulfill({status: Number(st) || 200, contentType: ct || undefined, body: Buffer.from(b64, 'base64')});
    } catch (e) {
      console.log('  bridge:', u.pathname, e.message.split('\n')[0]);
      await route.abort().catch(() => {});
    }
  });
}
