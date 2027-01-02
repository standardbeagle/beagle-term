#!/usr/bin/env node
// The BeagleTerm stack a promo video records: an ISOLATED backend (+ the local session-server
// daemon it spawns) and the Vite frontend, all inside one throwaway directory.
//
//   node scripts/demo-video/start-demo-stack.mjs --prepare   # build once: .NET, frontend deps, bctl
//   node scripts/demo-video/start-demo-stack.mjs             # run until SIGTERM/SIGINT (the demo engine's upstream)
//
// Isolation is total, not best-effort. Everything the app, the daemon and the terminals it spawns
// would write lives under one mkdtemp root: HOME (so ~/.config/beagleterm, sessions.db, ~/.psbashrc,
// the transcripts and every default path), every XDG dir, TMPDIR, the BeagleTerm path settings
// (BEAGLE_PATHS_FILE + each BEAGLE_*_DIR), a named instance (BEAGLETERM_INSTANCE=demo, its own socket
// namespace), a run-unique UID (SocketPathBuilder's fallback namespace) and an empty SSH config +
// known_hosts. It never connects to a remote host, so no host's ~/.beagle-term is touched.
//
// Teardown (SIGTERM from the engine, SIGINT, the parent dying, or the backend exiting) stops the
// daemon gracefully (`SessionServer.dll --stop-local` under the same env, i.e. THIS instance only),
// kills the two process groups it started, then reaps every process still carrying this run's
// BEAGLE_DEMO_RUN marker in its environment — the daemon, its PTYs and their children — by reading
// /proc/<pid>/environ. No pkill pattern is involved, so nothing outside this run can match.
//
// Where it runs. By default (BEAGLE_DEMO_CONTAINER unset or 1, and docker answering) this script
// re-runs ITSELF inside the `stack/Dockerfile` image — hostname `devbox`, user `demo`, HOME
// /home/demo, the checkout mounted at /opt/beagleterm, only the frontend port published — and
// forwards SIGTERM to it. The app reads the machine and user name from the OS and the terminals'
// prompts and htop print them; in a container a recording shows the demo's, never the recording
// host's. BEAGLE_DEMO_CONTAINER=0 runs natively (USER is still `demo` and bash's prompt is
// `demo@devbox`, but .NET still reports the real machine and user to the UI).
//
// Env knobs: BEAGLE_DEMO_BACKEND_PORT (5380), BEAGLE_DEMO_FRONTEND_PORT (5373),
// BEAGLE_DEMO_KEEP=1 (leave the temp root for inspection), BEAGLE_DEMO_ROOT_FILE (write the root path here),
// BEAGLE_DEMO_CONTAINER (see above), BEAGLE_DEMO_IMAGE (the stack image; default built from stack/).
//
// Segments reach the running stack through lib/stack.mjs (`stackSh`): every run writes an env.sh
// that sets exactly this stack's environment, so a `bctl` call from a segment talks to the
// demo daemon and nothing else.
import {spawn, spawnSync} from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {stackPointer} from './lib/stack.mjs';
import {ensure, isUpToDate} from './lib/stamp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, '..', '..');
const binDir = path.join(here, '.bin');
const backendPort = process.env.BEAGLE_DEMO_BACKEND_PORT || '5380';
const frontendPort = process.env.BEAGLE_DEMO_FRONTEND_PORT || '5373';
const appDll = path.join(repo, 'src/BeagleTerm/bin/Debug/net10.0/BeagleTerm.dll');
const serverDll = path.join(repo, 'src/BeagleTerm.SessionServer/bin/Debug/net10.0/BeagleTerm.SessionServer.dll');
const frontendDir = path.join(repo, 'src/BeagleTerm.Frontend');
const log = (...a) => console.log('[demo-stack]', ...a);
const inContainer = process.env.BEAGLE_DEMO_IN_CONTAINER === '1';
const containerName = `bt-demo-${frontendPort}`;   // lib/stack.mjs derives the same name

const run = (cmd, args, opts = {}) => {
  log('$', cmd, args.join(' '));
  const r = spawnSync(cmd, args, {stdio: 'inherit', cwd: repo, ...opts});
  if (r.status !== 0) throw new Error(`${cmd} ${args.join(' ')} failed (${r.status ?? r.signal})`);
};

// --- --prepare: everything slow, done once before recording ---------------------------------
/** One step of --prepare: its time goes to the log, and its name to the recording's stages (BEAGLE_DEMO_STAGES, record.sh). */
function step(name, work) {
  const began = Date.now();
  if (process.env.BEAGLE_DEMO_STAGES) fs.appendFileSync(process.env.BEAGLE_DEMO_STAGES, `${began / 1000}\tprepare: ${name}\n`);
  work();
  log(`prepare: ${name}: ${((Date.now() - began) / 1000).toFixed(1)} s`);
}

const outputOf = (cmd, ...args) => spawnSync(cmd, args, {cwd: repo, encoding: 'utf8'}).stdout?.trim();

// Wider than what the projects name today. Of the frontend only the files at its top: a take is served by Vite.
const dotnetInputs = ['src', ':(exclude)src/BeagleTerm.Frontend/*/*', 'third_party', 'assets', 'docs/privacy', 'scripts/fleet-cores.props',
  ':(glob)*.props', ':(glob)*.targets', ':(glob)*.config', ':(glob)*.json', ':(glob).editorconfig', 'NOTICE'];

/** The two .NET builds as one step: both read the same sources, and the second may build the first's project again. */
function dotnetStep(payloads) {
  const flags = ['-c', 'Debug', '-p:SkipFrontend=true', '--nologo', '-v:q'];
  // The variables our project files and the SDK take a setting of the result from.
  const env = Object.fromEntries(['BEAGLE_COMMIT_DATE', 'BEAGLE_BUILD_CHANNEL', 'BeaglePrecompile',
    'BeaglePrecompilePayload', 'IsolatedBuildRoot', 'DefineConstants', 'Version'].map((k) => [k, process.env[k] ?? null]));
  const server = path.dirname(serverDll);
  return {
    name: 'dotnet', repo, stamps: binDir, flags,
    inputs: dotnetInputs,
    settings: {flags, env, payloads, sdk: outputOf('dotnet', '--version')},
    outputs: [path.dirname(appDll), server],
    // bctl is copied there below; the other file BeagleTerm's PowerShell logging writes when the app first starts.
    others: [path.join(server, 'tmux-shim'), path.join(server, 'bctl'),
      ...[path.dirname(appDll), server].map((bin) => path.join(bin, 'runtimes/unix/lib/net10.0/powershell.config.json'))],
  };
}

if (process.argv.includes('--prepare')) {
  // The commit the app shows is the last that changed what it is built from. HEAD would compile every project again:
  // fleet-run ships each run as a commit of its own. In the environment, not a flag: the payloads are published by a
  // dotnet that the build starts.
  process.env.SourceRevisionId = outputOf('git', 'log', '-1', '--format=%H', '--', ...dotnetInputs) ?? '';
  // BEAGLE_DEMO_REMOTE=1: also publish the linux session-server payloads an SSH/WSL host is
  // deployed from (incremental; skipped by default because no demo but a remote one needs them).
  const payloads = process.env.BEAGLE_DEMO_REMOTE === '1';
  const dotnet = dotnetStep(payloads);
  const build = (name, project, ...more) => step(name, () => run('dotnet', ['build', project, ...dotnet.flags, ...more]));
  // A build with the payloads is good for a film without them, too.
  const built = !(!payloads && isUpToDate(dotnetStep(true))) && ensure(dotnet, () => {
    build('session server', 'src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj', '-p:SkipSessionServer=true');
    build('app', 'src/BeagleTerm/BeagleTerm.csproj', ...(payloads ? [] : ['-p:SkipSessionServer=true']));
  });
  if (!built) log('prepare: session server and app: unchanged');
  step('frontend packages', () => run('pnpm', ['install', '--frozen-lockfile'], {cwd: frontendDir}));
  fs.mkdirSync(binDir, {recursive: true});
  // Static: the same binary runs on the host and in the stack container.
  step('bctl', () => run('go', ['build', '-o', path.join(binDir, 'bctl'), '.'],
    {cwd: path.join(repo, 'tools/bctl'), env: {...process.env, CGO_ENABLED: '0'}}));
  // The daemon answers `tmux split-window` & co. through bctl installed as tmux-shim/tmux beside
  // it (the published payload ships it; a Linux dev build does not), so a terminal can open panes.
  const shim = path.join(path.dirname(serverDll), 'tmux-shim');
  fs.mkdirSync(shim, {recursive: true});
  fs.copyFileSync(path.join(binDir, 'bctl'), path.join(shim, 'tmux'));
  fs.chmodSync(path.join(shim, 'tmux'), 0o755);
  // bctl itself too, as in the published payload: without it beside the daemon, a chat is offered no BeagleTerm tools.
  // The `tbl` command of a PowerShell terminal runs the bctl beside the session server.
  fs.copyFileSync(path.join(binDir, 'bctl'), path.join(path.dirname(serverDll), 'bctl'));
  fs.chmodSync(path.join(path.dirname(serverDll), 'bctl'), 0o755);
  step('stack image', () => { if (containerWanted()) ensureImage(); });
  const py = findPillowPython();
  log(py ? `inline images: ${py} has Pillow` : 'inline images: no python3 with Pillow — the pure-python fallback card will be drawn');
  log('prepared');
  process.exit(0);
}

function findPillowPython() {
  for (const cand of ['python3', '/usr/bin/python3']) {
    const r = spawnSync(cand, ['-c', 'import PIL, sys; print(sys.executable)'], {encoding: 'utf8'});
    if (r.status === 0) return r.stdout.trim();
  }
  return null;
}

// --- the container wrapper -----------------------------------------------------------------

function containerWanted() {
  if (inContainer || process.env.BEAGLE_DEMO_CONTAINER === '0') return false;
  const ok = spawnSync('docker', ['version', '--format', '{{.Server.Version}}'], {encoding: 'utf8'}).status === 0;
  if (!ok && process.env.BEAGLE_DEMO_CONTAINER === '1') throw new Error('BEAGLE_DEMO_CONTAINER=1 but docker does not answer');
  if (!ok) log('docker does not answer: running natively (the UI will show this machine\'s name and user)');
  return ok;
}

/** The stack image, tagged by its Dockerfile and the uid it maps; built when missing. */
function ensureImage() {
  if (process.env.BEAGLE_DEMO_IMAGE) return process.env.BEAGLE_DEMO_IMAGE;
  const dockerfile = path.join(here, 'stack', 'Dockerfile');
  const {uid, gid} = os.userInfo();
  const tag = crypto.createHash('sha256').update(fs.readFileSync(dockerfile)).update(`${uid}:${gid}`).digest('hex').slice(0, 12);
  const image = `bt-demo-stack:${tag}`;
  if (spawnSync('docker', ['image', 'inspect', image], {stdio: 'ignore'}).status !== 0) {
    run('docker', ['build', '-t', image, '--build-arg', `UID=${uid}`, '--build-arg', `GID=${gid}`, path.join(here, 'stack')]);
  }
  return image;
}

if (!process.argv.includes('--prepare') && containerWanted()) {
  const image = ensureImage();
  const mount = '/opt/beagleterm';
  spawnSync('docker', ['rm', '-f', containerName], {stdio: 'ignore'});
  const pass = ['BEAGLE_DEMO_BACKEND_PORT', 'BEAGLE_DEMO_FRONTEND_PORT', 'BEAGLE_DEMO_KEEP', 'BEAGLE_DEMO_SSH_DIR']
    .filter((k) => process.env[k]).flatMap((k) => ['-e', `${k}=${process.env[k]}`]);
  // Docker runs the container outside the caller's cgroup (a fleet-run booking), so cap it here. What fleet.sh books has
  // room for this, the SSH hosts (lib/ssh-host.mjs) and the recording beside them: change them together.
  // Labelled with its owner and the tman run it belongs to (as the E2E fixtures are), so a container a
  // killed run leaves behind can be told apart and reaped by its owner only.
  const args = ['create', '--rm', '--init', '--name', containerName, '--hostname', 'devbox',
    '--label', 'owner=bt-demo-video', '--label', `tman.run=${process.env.TMAN_RUN_ID || ''}`,
    '--cpus', process.env.BEAGLE_DEMO_STACK_CPUS || '2', '--memory', process.env.BEAGLE_DEMO_STACK_MEM || '2g',
    '-p', `127.0.0.1:${frontendPort}:${frontendPort}`, '-v', `${repo}:${mount}`,
    '-e', 'BEAGLE_DEMO_IN_CONTAINER=1', ...pass, image,
    'node', `${mount}/scripts/demo-video/start-demo-stack.mjs`];
  log(`container ${containerName} (${image})`);
  run('docker', args);
  // BEAGLE_DEMO_DOCKER_NETWORK: also join a network a demo's own upstream made (an SSH host to connect to). The page is
  // served over docker's own bridge, so a take can cut the other one and keep its window. `docker create` takes only one
  // of the two.
  const upstreamNetwork = process.env.BEAGLE_DEMO_DOCKER_NETWORK;
  if (upstreamNetwork) run('docker', ['network', 'connect', upstreamNetwork, containerName]);
  const child = spawn('docker', ['start', '--attach', containerName], {stdio: 'inherit'});
  let stoppingContainer = false;
  const stop = () => {
    if (stoppingContainer) return;
    stoppingContainer = true;
    log('stopping the container');
    // docker stop sends SIGTERM to the container's init, which hands it to the stack script.
    spawn('docker', ['stop', '-t', '30', containerName], {stdio: 'ignore'});
  };
  for (const sig of ['SIGTERM', 'SIGINT', 'SIGHUP']) process.on(sig, stop);
  const parent = process.ppid;
  setInterval(() => { if (process.ppid !== parent) stop(); }, 2000).unref();
  child.on('exit', (code) => { log('the container stopped'); process.exit(code ?? 0); });
  await new Promise(() => {});   // the container's exit ends this process
}

for (const f of [appDll, serverDll, path.join(binDir, 'bctl'), path.join(frontendDir, 'node_modules/.bin/vite')]) {
  if (!fs.existsSync(f)) {
    console.error(`[demo-stack] missing ${f} — run: node scripts/demo-video/start-demo-stack.mjs --prepare`);
    process.exit(1);
  }
}

// --- the throwaway world ------------------------------------------------------------------
const runId = crypto.randomBytes(6).toString('hex');
// A fixed, readable root when it is free (paths show on camera), a unique one when it is not.
const root = (() => {
  const fixed = path.join(os.tmpdir(), 'beagleterm-demo');
  try { fs.mkdirSync(fixed); return fixed; } catch { return fs.mkdtempSync(path.join(os.tmpdir(), 'beagleterm-demo-')); }
})();
const mk = (...p) => { const x = path.join(...p); fs.mkdirSync(x, {recursive: true}); return x; };
const d = (...p) => mk(root, ...p);
// In the container the demo user's real home is used, so paths on screen read /home/demo.
const home = inContainer ? os.homedir() : d('home');
const runtime = d('run');
fs.chmodSync(runtime, 0o700);
const dirs = {
  runtime: d('run', 'beagle'), data: d('data'), state: d('state'), logs: d('logs'), crash: d('crash'),
  transcripts: d('transcripts'), plugins: d('plugins'),
};
fs.chmodSync(dirs.runtime, 0o700);
const historyFile = path.join(root, 'history.txt');
const pathsFile = path.join(root, 'paths.conf');
fs.writeFileSync(pathsFile, Object.entries({...dirs, history: historyFile}).map(([k, v]) => `${k} = ${v}`).join('\n') + '\n');
const sshConfig = path.join(root, 'ssh_config');
const knownHosts = path.join(root, 'known_hosts');
fs.writeFileSync(sshConfig, '');
fs.writeFileSync(knownHosts, '');
// BEAGLE_DEMO_SSH_DIR (repo-relative): a demo's own SSH world — `config`, `known_hosts` and the keys
// they name — copied into the root (keys 0600). `%SSH_DIR%` in config is replaced by the copy's path.
if (process.env.BEAGLE_DEMO_SSH_DIR) {
  const src = path.resolve(repo, process.env.BEAGLE_DEMO_SSH_DIR);
  const dst = d('ssh');
  for (const f of fs.readdirSync(src)) {
    fs.copyFileSync(path.join(src, f), path.join(dst, f));
    fs.chmodSync(path.join(dst, f), 0o600);
  }
  const cfg = path.join(dst, 'config');
  if (fs.existsSync(cfg)) fs.writeFileSync(sshConfig, fs.readFileSync(cfg, 'utf8').replaceAll('%SSH_DIR%', dst));
  const kh = path.join(dst, 'known_hosts');
  if (fs.existsSync(kh)) fs.copyFileSync(kh, knownHosts);
}
if (process.env.BEAGLE_DEMO_ROOT_FILE) fs.writeFileSync(process.env.BEAGLE_DEMO_ROOT_FILE, root + '\n');

// The terminals' PATH gets the bctl built from this tree and a `show-images` helper.
const demoBin = d('bin');
fs.copyFileSync(path.join(binDir, 'bctl'), path.join(demoBin, 'bctl'));
fs.chmodSync(path.join(demoBin, 'bctl'), 0o755);
const py = findPillowPython() || 'python3';
fs.writeFileSync(path.join(demoBin, 'show-images'),
  `#!/bin/sh\nexec ${JSON.stringify(py)} ${JSON.stringify(path.join(here, 'lib', 'imgdemo.py'))} "$@"\n`);
fs.chmodSync(path.join(demoBin, 'show-images'), 0o755);
// `write-notes`: an "agent" filling the editor the user is looking at, a line at a time, through
// bctl, then saving it. Stands in for any tool that drives the window.
fs.writeFileSync(path.join(demoBin, 'write-notes'), `#!/bin/bash
set -e
f=\${1:-notes.md}
bctl editor open "$f" >/dev/null
sleep 1.2
text="# Release notes"$'\\n'
for line in "" "## 0.2.0" "" "- Server port is now 3000" "- New /api/items route" "- Sessions survive a reload"; do
  text+="$line"$'\\n'
  printf '%s' "$text" | bctl editor write "$f" >/dev/null
  sleep 0.7
done
bctl editor save "$f" >/dev/null
echo "wrote and saved $f"
`);
fs.chmodSync(path.join(demoBin, 'write-notes'), 0o755);
// `release-assistant`: an agent-style full-screen UI that draws once and opens vim / a shell
// without leaving its screen (the nested-alternate-screens video).
fs.writeFileSync(path.join(demoBin, 'release-assistant'),
  `#!/bin/sh\nexec python3 ${JSON.stringify(path.join(here, 'lib', 'agent-console.py'))} "$@"\n`);
fs.chmodSync(path.join(demoBin, 'release-assistant'), 0o755);
// `count`: a counter that names its own pid, for "nothing restarted" beats. One line per tick: a
// carriage-return counter garbles once a narrow pane has wrapped it. A program, not a
// compound line, so it runs in a PTY the daemon owns (and a live upgrade hands over).
fs.writeFileSync(path.join(demoBin, 'count'), `#!/bin/bash
i=0
while :; do i=$((i+1)); printf '  counter pid %s  tick %d\\n' $$ $i; sleep 0.5; done
`);
fs.chmodSync(path.join(demoBin, 'count'), 0o755);
// `upgrade-session-server`: live-upgrade this stack's local daemon (Linux): it hands every
// terminal to a successor process and exits. Prints BEAGLE_UPGRADE=OK pid=<new> moved=<n>.
fs.writeFileSync(path.join(demoBin, 'upgrade-session-server'),
  `#!/bin/sh\nexec dotnet exec ${JSON.stringify(serverDll)} --upgrade-daemon --local "$@"\n`);
fs.chmodSync(path.join(demoBin, 'upgrade-session-server'), 0o755);
// `claude`: the scripted stand-in agent (lib/fake-agent.sh). Agent detection is by program name, so
// it is installed under that name, and BEAGLE_CLAUDE_PATH points the daemon's claude override at it too.
fs.copyFileSync(path.join(here, 'lib', 'fake-agent.sh'), path.join(demoBin, 'claude'));
for (const f of ['release-report.txt', 'measure-search.mjs', 'split-the-bill.html']) fs.copyFileSync(path.join(here, 'lib', f), path.join(demoBin, f));   // what its film roles read and run
fs.chmodSync(path.join(demoBin, 'claude'), 0o755);
// `demo-agent`: the stand-in for a chat panel, started as `/acp demo-agent` (lib/fake-chat.mjs); node reads the .mjs beside the page it serves.
for (const f of ['fake-chat.mjs', 'cafe.html']) fs.copyFileSync(path.join(here, 'lib', f), path.join(demoBin, f));
fs.writeFileSync(path.join(demoBin, 'demo-agent'), '#!/bin/bash\nexec node "$(dirname "$(readlink -f "$0")")/fake-chat.mjs"\n');
fs.chmodSync(path.join(demoBin, 'demo-agent'), 0o755);
// `release-agent`: the stand-in that talks to the user through notices, an interview, a plan to
// approve, a table and a chart, and a teammate pane (lib/talker.sh).
fs.copyFileSync(path.join(here, 'lib', 'talker.sh'), path.join(demoBin, 'release-agent'));
fs.chmodSync(path.join(demoBin, 'release-agent'), 0o755);
// The fleet: a stand-in tman (lib/demo-tman.mjs) and a one-machine inventory. It answers "no tman"
// until a segment creates <tman dir>/enabled (lib/stack.mjs enableFleet), so demos that never ask
// for a fleet see none and no agent waits on a gate.
const tmanDir = d('tman');
fs.writeFileSync(path.join(demoBin, 'tman'), `#!/bin/sh\nexec node ${JSON.stringify(path.join(here, 'lib', 'demo-tman.mjs'))} "$@"\n`);
fs.chmodSync(path.join(demoBin, 'tman'), 0o755);

const env = {
  PATH: `${demoBin}:${process.env.PATH}`,
  LANG: process.env.LANG || 'C.UTF-8',
  TERM: 'xterm-256color',
  // Never the recording host's account: prompts, `whoami`-style output and git all read these.
  USER: 'demo',
  LOGNAME: 'demo',
  HOSTNAME: 'devbox',
  SHELL: '/bin/bash',
  HOME: home,
  XDG_CONFIG_HOME: mk(home, '.config'),
  XDG_DATA_HOME: mk(home, '.local', 'share'),
  XDG_STATE_HOME: mk(home, '.local', 'state'),
  XDG_CACHE_HOME: mk(home, '.cache'),
  XDG_RUNTIME_DIR: runtime,
  TMPDIR: d('tmp'), TMP: path.join(root, 'tmp'), TEMP: path.join(root, 'tmp'),
  BEAGLETERM_INSTANCE: 'demo',
  // The dev backend's per-launch token (DevServerToken): the backend writes it here and Vite's proxy reads it.
  BEAGLE_DEV_TOKEN_FILE: path.join(root, 'dev', `devserver-${backendPort}.token`),
  // The backend accepts WebSocket upgrades only from a loopback origin on the frontend's port.
  BEAGLE_FRONTEND_PORT: frontendPort,
  BEAGLE_PATHS_FILE: pathsFile,
  BEAGLE_RUNTIME_DIR: dirs.runtime,
  BEAGLE_DATA_DIR: dirs.data,
  BEAGLE_STATE_DIR: dirs.state,
  BEAGLE_LOG_DIR: dirs.logs,
  BEAGLE_CRASH_DIR: dirs.crash,
  BEAGLE_TRANSCRIPT_DIR: dirs.transcripts,
  BEAGLE_HISTORY_FILE: historyFile,
  BEAGLE_PLUGINS_DIR: dirs.plugins,
  BEAGLE_SCREENS_DIR: dirs.data,
  BEAGLE_DEBUG_LOG_DIR: dirs.logs,
  BEAGLETERM_SSH_CONFIG: sshConfig,
  BEAGLETERM_SSH_KNOWN_HOSTS: knownHosts,
  UID: `demo-${runId}`,
  BEAGLE_DEMO_RUN: runId,
  // The daemon redirects every `claude` it spawns here (AiCliOverride): the scripted stand-in agent,
  // never the real CLI. (Pointing it at the E2E mock-claude.js made every agent tile exit at once.)
  BEAGLE_CLAUDE_PATH: path.join(demoBin, 'claude'),
  BEAGLE_TMAN: path.join(demoBin, 'tman'),
  BEAGLE_FAKE_TMAN_DIR: tmanDir,
  FLEET_MACHINES_FILE: path.join(here, 'lib', 'demo-fleet.kdl'),
  DOTNET_CLI_TELEMETRY_OPTOUT: '1',
  DOTNET_NOLOGO: '1',
  GIT_CONFIG_NOSYSTEM: '1',
};
if (process.env.DOTNET_ROOT) env.DOTNET_ROOT = process.env.DOTNET_ROOT;

seedWorkspace(home, env);

// env.sh: this stack's environment, for anything that must act inside it (lib/stack.mjs).
const envFile = path.join(root, 'env.sh');
const q = (v) => `'${String(v).replace(/'/g, `'\\''`)}'`;
// UID is readonly in bash: the daemon reads it from the environment it is started with, a shell never needs it.
fs.writeFileSync(envFile, Object.entries(env).filter(([k]) => k !== 'UID').map(([k, v]) => `export ${k}=${q(v)}`).join('\n') + `\ncd ${q(home)}\n`);
// Native runs say where it is; in the container the root is always /tmp/beagleterm-demo.
const pointer = stackPointer(frontendPort);
if (!inContainer) {
  fs.mkdirSync(path.dirname(pointer), {recursive: true, mode: 0o700});
  fs.writeFileSync(pointer, envFile + '\n', {mode: 0o600});
}

let stopping = false;

// --- start --------------------------------------------------------------------------------
const children = [];
const start = (tag, cmd, args, opts) => {
  const p = spawn(cmd, args, {env, stdio: ['ignore', 'pipe', 'pipe'], detached: true, ...opts});
  const pipe = (s, t) => s.on('data', (b) => { for (const l of String(b).split('\n')) if (l.trim()) console.log(`  [${t}] ${l}`); });
  pipe(p.stdout, tag);
  pipe(p.stderr, tag + '!');
  p.on('exit', (code, sig) => {
    log(`${tag} exited (${code ?? sig})`);
    if (p.restarting) return;
    if (!stopping) shutdown(1);
  });
  children.push(p);
  return p;
};

log(`root ${root} (instance demo, run ${runId})`);
const startBackend = () => start('backend', 'dotnet', ['exec', appDll, '--dev-server', '--port', backendPort], {cwd: repo});
let backend = startBackend();

// SIGUSR2: "the window died". Kill the backend (the GUI process) by its pid alone — the local
// daemon is its child in the same process group and must outlive it, as it does when a real window
// is force-quit — then start a new one, which finds the running daemon through its discovery file.
// BEAGLE_DEMO_BACKEND_DOWN_MS (default 3000) is how long the window stays dead.
process.on('SIGUSR2', async () => {
  if (stopping || backend.restarting) return;
  log('killing the backend (the window), leaving the daemon');
  backend.restarting = true;
  const dead = new Promise((r) => backend.once('exit', r));
  try { process.kill(backend.pid, 'SIGKILL'); } catch { /* gone */ }
  await dead;
  children.splice(children.indexOf(backend), 1);
  await new Promise((r) => setTimeout(r, Number(process.env.BEAGLE_DEMO_BACKEND_DOWN_MS || 3000)));
  if (stopping) return;
  backend = startBackend();
  log('backend restarted');
});
fs.writeFileSync(path.join(root, 'stack.pid'), `${process.pid}\n`);
// In the container Vite must answer on the published port; outside it stays on loopback.
start('vite', path.join(frontendDir, 'node_modules/.bin/vite'),
  ['--host', inContainer ? '0.0.0.0' : '127.0.0.1', '--port', frontendPort, '--strictPort'],
  {cwd: frontendDir, env: {...env, BACKEND_PORT: backendPort}});

// Warm Vite in the background: the first request for the entry module starts its dependency
// crawl and pre-bundle, which on fresh node_modules takes long enough to time out a first page load.
(async () => {
  const get = (p) => new Promise((res) => http.get(`http://127.0.0.1:${frontendPort}${p}`, (r) => { r.resume(); r.on('end', () => res(r.statusCode)); })
    .on('error', () => res(0)));
  const deadline = Date.now() + 60_000;
  while (!stopping && Date.now() < deadline && !(await get('/'))) await new Promise((r) => setTimeout(r, 300));
  const t0 = Date.now();
  if (!stopping) log(`frontend warmed: /src/main.ts ${await get('/src/main.ts')} in ${Date.now() - t0} ms`);
})();

// Warm the local daemon in the background: the first /health/session-capacity spawns it and
// answers 200 once its bridge is up. The engine's waitFor is the frontend URL (it has a 20s cap);
// the segments wait for a ready session themselves.
(async () => {
  const deadline = Date.now() + 120_000;
  while (!stopping && Date.now() < deadline) {
    const ok = await new Promise((res) => {
      http.get(`http://127.0.0.1:${backendPort}/health/session-capacity`, (r) => { r.resume(); res(r.statusCode === 200); })
        .on('error', () => res(false));
    });
    if (ok) { log('backend + local daemon ready'); return; }
    await new Promise((r) => setTimeout(r, 500));
  }
  if (!stopping) log('WARNING: backend never reported a ready local daemon');
})();

// --- stop ---------------------------------------------------------------------------------
async function shutdown(code = 0) {
  if (stopping) return;
  stopping = true;
  log('stopping');
  // 1. The daemon, gracefully, by its own instance — the same env names the same socket.
  spawnSync('dotnet', ['exec', serverDll, '--stop-local'], {env, stdio: 'ignore', timeout: 15_000});
  // 2. Our two process groups.
  for (const c of children) { try { process.kill(-c.pid, 'SIGTERM'); } catch { /* gone */ } }
  await new Promise((r) => setTimeout(r, 2500));
  for (const c of children) { try { process.kill(-c.pid, 'SIGKILL'); } catch { /* gone */ } }
  // 3. Anything else this run started (the detached daemon, PTYs, their children).
  for (let pass = 0; pass < 3; pass++) {
    const left = marked();
    if (!left.length) break;
    for (const pid of left) { try { process.kill(pid, pass === 0 ? 'SIGTERM' : 'SIGKILL'); } catch { /* gone */ } }
    await new Promise((r) => setTimeout(r, 1000));
  }
  const survivors = marked();
  if (survivors.length) log('WARNING: could not stop', survivors.join(' '));
  if (!inContainer) fs.rmSync(pointer, {force: true});
  if (process.env.BEAGLE_DEMO_KEEP === '1') log('kept', root);
  else fs.rmSync(root, {recursive: true, force: true});
  log('stopped');
  process.exit(code);
}

function marked() {
  const needle = `BEAGLE_DEMO_RUN=${runId}\0`;
  const pids = [];
  for (const e of fs.readdirSync('/proc')) {
    if (!/^\d+$/.test(e) || +e === process.pid) continue;
    try {
      if (fs.readFileSync(`/proc/${e}/environ`, 'latin1').includes(needle)) pids.push(+e);
    } catch { /* not ours, or gone */ }
  }
  return pids;
}

for (const s of ['SIGTERM', 'SIGINT', 'SIGHUP']) process.on(s, () => shutdown(0));
// The engine kills us with SIGTERM; if it dies without doing so, notice the reparent.
const parent = process.ppid;
setInterval(() => { if (process.ppid !== parent) shutdown(0); }, 2000).unref();

// --- the demo's working tree --------------------------------------------------------------
function seedWorkspace(homeDir, e) {
  fs.writeFileSync(path.join(homeDir, '.gitconfig'),
    '[user]\n\tname = Demo\n\temail = demo@example.com\n[init]\n\tdefaultBranch = main\n[advice]\n\tdetachedHead = false\n');
  const proj = path.join(homeDir, 'beagle-demo');
  fs.mkdirSync(path.join(proj, 'src'), {recursive: true});
  const git = (...a) => {
    const r = spawnSync('git', a, {cwd: proj, env: e, encoding: 'utf8'});
    if (r.status !== 0) throw new Error(`git ${a.join(' ')}: ${r.stderr}`);
  };
  const w = (f, s) => fs.writeFileSync(path.join(proj, f), s);
  git('init', '-q');
  // A remote names the project (the project view keys a repo by its origin); nothing is fetched.
  git('remote', 'add', 'origin', 'https://github.com/example/beagle-demo.git');
  w('README.md', '# beagle-demo\n\nA tiny project for the BeagleTerm tour.\n');
  w('src/server.ts', "export function start(port = 8080) {\n  console.log(`listening on ${port}`);\n}\n");
  w('package.json', '{\n  "name": "beagle-demo",\n  "version": "0.1.0",\n  "scripts": {"build": "./build.sh"}\n}\n');
  git('add', '.');
  git('commit', '-qm', 'Initial commit');
  w('src/routes.ts', "export const routes = ['/health', '/api/items'];\n");
  git('add', '.');
  git('commit', '-qm', 'Add routes');
  // Working-tree changes for the git status panel: one modified, one staged, one untracked.
  w('README.md', '# beagle-demo\n\nA tiny project for the BeagleTerm tour.\n\nRun `npm start` to serve it.\n');
  w('src/server.ts', "export function start(port = 3000) {\n  console.log(`listening on ${port}`);\n}\n");
  git('add', 'src/server.ts');
  w('notes.md', '# Release notes\n\n- \n');
  // A long-running build for the reload beat. A program (not `bash -c`) gets a PTY, and a PTY is
  // repainted from the daemon's screen on reattach.
  w('build.sh', '#!/bin/sh\nn=1500\ni=1\nwhile [ $i -le $n ]; do\n'
    + '  printf "[%3d/%d] compiling src/module-%03d.ts\\n" $i $n $i\n  i=$((i + 1))\n  sleep 0.2\ndone\necho "build done"\n');
  fs.chmodSync(path.join(proj, 'build.sh'), 0o755);
  fs.copyFileSync(path.join(repo, 'assets/icon/beagle-term-256.png'), path.join(proj, 'logo.png'));
  // bash: a neutral prompt whatever box records it, and no history file in the demo's home.
  fs.appendFileSync(path.join(homeDir, '.bashrc'),
    "\nPS1='\\[\\e[32m\\]demo@devbox\\[\\e[0m\\]:\\[\\e[34m\\]\\w\\[\\e[0m\\]\\$ '\nunset HISTFILE\n");
  // htop shows process NAMES only: the recording host's command lines are nobody's business.
  fs.mkdirSync(path.join(homeDir, '.config', 'htop'), {recursive: true});
  fs.writeFileSync(path.join(homeDir, '.config', 'htop', 'htoprc'),
    'config_reader_min_version=3\nhide_kernel_threads=1\nhide_userland_threads=1\nshow_program_path=0\nscreen_tabs=0\n'
    + 'screen:Main=PID STATE PERCENT_CPU PERCENT_MEM M_RESIDENT TIME COMM\n'
    + '.sort_key=PERCENT_CPU\n.sort_direction=-1\n.tree_view=0\n');
}
