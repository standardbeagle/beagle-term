#!/usr/bin/env node
// The upstream of a video that connects to an SSH host: the harness's demo stack plus two hosts to
// connect to, `build-server` and `staging`, on a private docker network. Both are stack/ssh-host: the E2E
// SSH fixture (key auth, .NET 10, so the framework-dependent session server deploys) with the films' project.
//
//   "setup": {"upstream": "../lib/ssh-host.mjs"}   in the demo.json (with "remotePayloads": true)
//   node scripts/demo-video/lib/ssh-host.mjs --prepare   # build once: the host image, then the stack
//   node scripts/demo-video/lib/ssh-host.mjs             # run until SIGTERM/SIGINT
//
// It writes the stack's SSH world (config, known_hosts, the fixture's test key) into out/ssh-<port>/,
// hands it to start-demo-stack.mjs through BEAGLE_DEMO_SSH_DIR, joins the stack container to the
// network (BEAGLE_DEMO_DOCKER_NETWORK), and removes the host and the network when the engine's
// SIGTERM stops the stack. Nothing here touches a real SSH file or host.
import {spawn, spawnSync} from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, '..', '..', '..');
const stackScript = path.resolve(here, '..', 'start-demo-stack.mjs');
const fixture = path.join(repo, 'tests/playwright/fixtures/ssh');
const port = process.env.BEAGLE_DEMO_FRONTEND_PORT || '5373';
const net = `bt-demo-net-${port}`;
const hosts = ['build-server', 'staging'];
const container = (host) => `bt-demo-ssh-${port}${host === 'build-server' ? '' : `-${host}`}`;
const fixtureImage = 'bt-demo-ssh-host:keyauth';
const hostDir = path.resolve(here, '..', 'stack', 'ssh-host');
const image = `bt-demo-ssh-host:${hashOf(fixture, hostDir)}`;   // the host is built from the fixture
const log = (...a) => console.log('[ssh-host]', ...a);
const docker = (...a) => spawnSync('docker', a, {encoding: 'utf8'});

function must(r, what) {
  if (r.status !== 0) throw new Error(`${what}: ${r.stderr || r.stdout}`);
  return r.stdout;
}

/** Every file under `dirs`, names and contents, as one short hash: the image of unchanged folders is reused. */
function hashOf(...dirs) {
  const hash = crypto.createHash('sha256');
  for (const dir of dirs) for (const f of fs.readdirSync(dir, {recursive: true}).sort()) {
    const file = path.join(dir, f);
    if (fs.statSync(file).isFile()) hash.update(f).update(fs.readFileSync(file));
  }
  return hash.digest('hex').slice(0, 12);
}

// Built when missing. --prepare does it before a recording: the engine waits only briefly for the
// upstream, and the first build of this image takes minutes.
if (docker('image', 'inspect', image).status !== 0) {
  log('building the SSH host image');
  must(docker('build', '-q', '--build-arg', 'AUTH_MODE=keyauth', '-t', fixtureImage, fixture), 'docker build');
  must(docker('build', '-q', '-t', image, hostDir), 'docker build');
}
if (process.argv.includes('--prepare')) {
  process.exit(spawnSync('node', [stackScript, '--prepare'], {stdio: 'inherit'}).status ?? 1);
}

// The SSH world the stack gets.
const gen = path.resolve(here, '..', 'out', `ssh-${port}`);
fs.rmSync(gen, {recursive: true, force: true});
fs.mkdirSync(gen, {recursive: true});
fs.copyFileSync(path.join(fixture, 'test_key'), path.join(gen, 'id_demo'));
// No IdentityFile: an imported host that names one becomes a key-file profile, while the
// desktop's own connect resolves the same host as agent + that file, and the connection manager
// refuses the second ("already open using a key file"). The key goes in as the account's default
// identity instead (remote.mjs installs ~/.ssh/id_ed25519), which both paths read alike.
fs.writeFileSync(path.join(gen, 'config'),
  hosts.map((h) => `Host ${h}\n  HostName ${h}\n  Port 22\n  User demo\n`).join(''));
const hostKey = fs.readFileSync(path.join(fixture, 'ssh_host_ed25519_key.pub'), 'utf8').trim().split(/\s+/).slice(0, 2).join(' ');
fs.writeFileSync(path.join(gen, 'known_hosts'), hosts.map((h) => `${h} ${hostKey}\n`).join(''));

// The hosts.
const removeHosts = () => { for (const h of hosts) docker('rm', '-f', container(h)); };
removeHosts();
docker('network', 'rm', net);
// Labelled with their owner and tman run, as the stack container is, so a run killed before its
// cleanup leaves something its owner can find and remove.
const labels = ['--label', 'owner=bt-demo-video', '--label', `tman.run=${process.env.TMAN_RUN_ID || ''}`];
// A subnet of our own: only then may a take come back with an address it names (lib/remote.mjs, joinNetwork).
must(docker('network', 'create', ...labels, '--subnet', `10.213.${port % 256}.0/24`, net), 'docker network create');
for (const h of hosts) {
  must(docker('run', '-d', '--rm', ...labels, '--name', container(h), '--hostname', h, '--network', net,
    '--network-alias', h, '--cpus', '0.65', '--memory', '256m', '-e', 'SSH_AUTH_MODE=keyauth', image), 'docker run ssh host');
}
log(`${hosts.join(' and ')} up on ${net}`);

const stack = spawn('node', [stackScript], {
  stdio: 'inherit',
  env: {
    ...process.env,
    BEAGLE_DEMO_DOCKER_NETWORK: net,
    BEAGLE_DEMO_SSH_DIR: path.relative(repo, gen),
  },
});

let stopping = false;
const cleanup = () => {
  removeHosts();
  docker('network', 'rm', net);
  fs.rmSync(gen, {recursive: true, force: true});
};
const stop = () => {
  if (stopping) return;
  stopping = true;
  stack.kill('SIGTERM');
};
for (const s of ['SIGTERM', 'SIGINT', 'SIGHUP']) process.on(s, stop);
stack.on('exit', (code) => { cleanup(); process.exit(code ?? 0); });
