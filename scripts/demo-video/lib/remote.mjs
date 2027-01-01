// Segment helpers for the hosts lib/ssh-host.mjs brings up: sign in, add a machine to the command bar, run a
// command on the host itself, take its network away.
import {execFile} from 'node:child_process';
import {ACTIVE, clickOn, runCommand, waitReady} from './beagle.mjs';
import {containerName, stackSh} from './stack.mjs';

const port = () => process.env.BEAGLE_DEMO_FRONTEND_PORT || '5373';
const container = (host) => `bt-demo-ssh-${port()}${host === 'build-server' ? '' : `-${host}`}`;
const docker = (...args) => new Promise((resolve, reject) => {
  execFile('docker', args, {timeout: 60_000}, (err, stdout, stderr) => (err ? reject(new Error(`docker ${args[0]}: ${stderr || err.message}`)) : resolve(stdout.trim())));
});

/** The films' key as the account's own (lib/ssh-host.mjs says why it is not named in the config), and the hosts' keys for a plain `ssh`. */
export const useDemoKey = () => stackSh('mkdir -p ~/.ssh && chmod 700 ~/.ssh && cp "$(dirname "$BEAGLETERM_SSH_CONFIG")/ssh/id_demo" ~/.ssh/id_ed25519 && chmod 600 ~/.ssh/id_ed25519 && cp "$(dirname "$BEAGLETERM_SSH_CONFIG")/ssh/known_hosts" ~/.ssh/known_hosts');

/** The films' project on this computer too, with the same history. */
export const seedShop = () => stackSh('cp -r /opt/beagleterm/scripts/demo-video/stack/ssh-host/shop ~/shop && cd ~/shop && sh scripts/history.sh');

/** Run a shell command on a host as its user, beside the take. */
export const onHost = (host, cmd) => docker('exec', '-u', 'demo', container(host), 'sh', '-c', cmd);

/** The button that names the machine the next command runs on, once that is `label` and ready. By its full name: a long one is shown shortened. */
export const targetIs = (page, label, timeout = 240_000) =>
  page.locator(`${ACTIVE}[data-testid="console-target"][data-status="ready"][aria-label*="${label}, "]`).waitFor({timeout});

export const installCard = (page) => page.getByTestId('first-install-card').filter({visible: true}).first();

/** `/workspace <host>` off camera, helper and all; the command bar runs there afterwards, and `@<host>` names it. */
export async function connectHost(page, host) {
  await runCommand(page, `/workspace ${host}`, {delay: 0, jitter: 0, wait: false});
  await clickOn(page, page.getByTestId('first-install-send').filter({visible: true}).first());
  await targetIs(page, host);
  await waitReady(page, 60_000);
}

const network = () => `bt-demo-net-${port()}`;
const addressOf = (name) => docker('inspect', '-f', `{{(index .NetworkSettings.Networks "${network()}").IPAddress}}`, name);

/** This computer's address on the hosts' network. */
export const myAddress = () => addressOf(containerName());

/** Take this computer off the hosts' network, as a tunnel does; both ends go on running. */
export const cutNetwork = () => docker('network', 'disconnect', network(), containerName());

/** Back on the hosts' network, under another address than before; resolves to it. */
export async function joinNetwork(before) {
  const address = before.replace(/\d+$/, (last) => String(Number(last) + 100));
  await docker('network', 'connect', '--ip', address, network(), containerName());
  return address;
}
