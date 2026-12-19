#!/usr/bin/env node
// The stack for the windows-extras video: the harness's demo stack plus ONE SSH host to connect
// to, on a private docker network. The host is the E2E SSH fixture image (key auth, .NET 10, so
// the framework-dependent session server deploys), run under the name `build-server`.
//
// It writes the stack's SSH world (config, known_hosts, the fixture's test key) into .ssh-gen/,
// hands it to start-demo-stack.mjs through BEAGLE_DEMO_SSH_DIR, joins the stack container to the
// network (BEAGLE_DEMO_DOCKER_NETWORK), and removes the host and the network when the engine's
// SIGTERM stops the stack. Nothing here touches a real SSH file or host.
import {spawn, spawnSync} from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, '..', '..', '..', '..');
const fixture = path.join(repo, 'tests/playwright/fixtures/ssh');
const port = process.env.BEAGLE_DEMO_FRONTEND_PORT || '5373';
const net = `bt-demo-net-${port}`;
const host = `bt-demo-ssh-${port}`;
const image = 'bt-demo-ssh-host:keyauth';
const log = (...a) => console.log('[windows-extras]', ...a);
const docker = (...a) => spawnSync('docker', a, {encoding: 'utf8'});

function must(r, what) {
  if (r.status !== 0) throw new Error(`${what}: ${r.stderr || r.stdout}`);
  return r.stdout;
}

// The SSH world the stack gets.
const gen = path.join(here, '.ssh-gen');
fs.rmSync(gen, {recursive: true, force: true});
fs.mkdirSync(gen, {recursive: true});
fs.copyFileSync(path.join(fixture, 'test_key'), path.join(gen, 'id_demo'));
// No IdentityFile: an imported host that names one becomes a key-file profile, while the
// desktop's own connect resolves the same host as agent + that file, and the connection manager
// refuses the second ("already open using a key file"). The key goes in as the account's default
// identity instead (remote.mjs installs ~/.ssh/id_ed25519), which both paths read alike.
fs.writeFileSync(path.join(gen, 'config'),
  'Host build-server\n  HostName build-server\n  Port 22\n  User testuser\n');
const hostKey = fs.readFileSync(path.join(fixture, 'ssh_host_ed25519_key.pub'), 'utf8').trim().split(/\s+/).slice(0, 2).join(' ');
fs.writeFileSync(path.join(gen, 'known_hosts'), `build-server ${hostKey}\n`);

// The host.
if (docker('image', 'inspect', image).status !== 0) {
  log('building the SSH host image');
  must(spawnSync('docker', ['build', '-q', '--build-arg', 'AUTH_MODE=keyauth', '-t', image, fixture], {encoding: 'utf8'}), 'docker build');
}
docker('rm', '-f', host);
docker('network', 'rm', net);
// Labelled with their owner and tman run, as the stack container is, so a run killed before its
// cleanup leaves something its owner can find and remove.
const labels = ['--label', 'owner=bt-demo-video', '--label', `tman.run=${process.env.TMAN_RUN_ID || ''}`];
must(docker('network', 'create', ...labels, net), 'docker network create');
must(docker('run', '-d', '--rm', ...labels, '--name', host, '--hostname', 'build-server', '--network', net,
  '--network-alias', 'build-server', '--memory', '768m', '-e', 'SSH_AUTH_MODE=keyauth', image), 'docker run ssh host');
log(`ssh host ${host} up on ${net}`);

const stack = spawn('node', [path.join(repo, 'scripts/demo-video/start-demo-stack.mjs')], {
  stdio: 'inherit',
  env: {
    ...process.env,
    BEAGLE_DEMO_DOCKER_NETWORK: net,
    BEAGLE_DEMO_SSH_DIR: path.relative(repo, gen),
  },
});

let stopping = false;
const cleanup = () => {
  docker('rm', '-f', host);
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
