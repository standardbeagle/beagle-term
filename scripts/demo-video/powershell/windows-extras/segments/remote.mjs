// Local and SSH side by side: an SSH host added to the desktop's console from its target button
// (its session server deployed on first connect), PowerShell objects from the remote machine, and a
// folder dropped on a REMOTE listing — streamed to the host over the session's own SSH connection.
// The rail's + makes a local desktop now; another machine joins the CURRENT console and becomes its
// target (docs/features/cli.md), which is the path this beat shows.
import {start, clickOn, waitReady, ACTIVE, lastBlock, runCommand, frame, targetHome} from '../../lib/ps.mjs';
import {stackSh} from '../../../lib/stack.mjs';
import {dropFiles} from '../../../lib/drop.mjs';
import {spawnSync} from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

// The folder that is dropped, on the recording machine.
const FILES = {
  'index.html': '<!doctype html>\n<title>Launch</title>\n<link rel=stylesheet href=css/site.css>\n',
  'css/site.css': 'body { font-family: system-ui; }\n',
};

// When the SSH desktop does not come up, say why before the take is thrown away: every toast's
// whole text, the error frames the page received, the GUI's debug log and the host daemon's log.
async function explainStuckConnect(page, frames) {
  const say = (...a) => console.log('[remote-diag]', ...a);
  const toasts = await page.locator('.toast, [role="alert"], [class*="toast"]').allTextContents().catch(() => []);
  for (const t of toasts) say('toast:', t.replace(/\s+/g, ' ').trim());
  for (const f of frames.slice(-30)) say('frame:', f.slice(0, 600));
  say('gui log:\n' + await stackSh('f=$(find / -name "debug-*.log" -newermt "-15 minutes" 2>/dev/null | xargs ls -t 2>/dev/null | head -1); echo "$f"; tail -n 120 "$f"').catch((e) => e.message));
  const port = process.env.BEAGLE_DEMO_FRONTEND_PORT || '5373';
  const r = spawnSync('docker', ['exec', `bt-demo-ssh-${port}`, 'sh', '-c',
    'for f in /home/*/.beagle-term*/server*.log; do echo "== $f"; tail -n 120 "$f"; done'], {encoding: 'utf8'});
  say('host daemon log:\n' + (r.stdout || '') + (r.stderr || ''));
}

export default async (d) => {
  const {page} = d;
  const desk = fs.mkdtempSync(path.join(os.tmpdir(), 'demo-drop-'));
  for (const [name, text] of Object.entries(FILES)) {
    const file = path.join(desk, 'site-assets', name);
    fs.mkdirSync(path.dirname(file), {recursive: true});
    fs.writeFileSync(file, text);
  }
  // The fixture key as the stack account's default identity (see lib/ssh-host.mjs for why not IdentityFile).
  await stackSh('mkdir -p ~/.ssh && chmod 700 ~/.ssh && k=$(find / -path "*/ssh/id_demo" 2>/dev/null | head -1)'
    + ' && [ -n "$k" ] && cp "$k" ~/.ssh/id_ed25519 && chmod 600 ~/.ssh/id_ed25519');
  const frames = [];
  page.on('websocket', (ws) => ws.on('framereceived', ({payload}) => {
    const t = String(payload);
    if (/error|fail/i.test(t)) frames.push(t);
  }));
  await start(d);   // the film's first part: it opens the desktop that the later parts go on with
  // The SSH config's hosts become profiles in the connection picker.
  await page.evaluate(async () => {
    const m = await import('/src/lib/stores/session.svelte.ts');
    await m.sessionStore.importSshConfig();
  });
  await d.mark('ready');
  await d.sleep(400);

  let vo = d.say('n3', {wait: false});
  // The console's target button -> Connect to another machine… -> the picker's build-server profile.
  const target = page.locator(`${ACTIVE}[data-testid="console-target"]`);
  await clickOn(page, target);
  const dialog = page.getByTestId('console-target-dialog');
  await dialog.waitFor({state: 'visible', timeout: 10_000});
  await d.sleep(700);
  await clickOn(page, dialog.getByRole('gridcell', {name: 'Connect to another machine…'}));
  const picker = page.locator('.picker-popover');
  await picker.waitFor({state: 'visible', timeout: 10_000});
  await d.sleep(900);
  await clickOn(page, picker.locator('.picker-item', {hasText: 'build-server'}).first());
  await d.mark('connecting');
  // The first connect to a host asks before it installs the session server there.
  await clickOn(page, page.getByTestId('first-install-send'));
  try {
    // The button wears .other while another machine is the target ("Runs on build-server, …"), and
    // data-status="ready" once that machine's shell is up (the first connect deploys its server).
    await page.locator(`${ACTIVE}[data-testid="console-target"].other`).waitFor({state: 'visible', timeout: 15_000});
    await page.locator(`${ACTIVE}[data-testid="console-target"].other[data-status="ready"]`).waitFor({state: 'visible', timeout: 240_000});
    await waitReady(page, 60_000);
  } catch (e) {
    await explainStuckConnect(page, frames);
    throw e;
  }
  await d.mark('connected');
  await d.sleep(1200);

  await runCommand(page, 'Get-Process | Sort-Object WorkingSet64 -Descending | Select-Object -First 5 Name, Id, WorkingSet64');
  await frame(lastBlock(page));
  await d.mark('remote-objects');
  await d.sleep(1600);

  await vo;
  vo = d.say('n4', {wait: false});
  await runCommand(page, 'Get-ChildItem');
  const listing = page.locator(`${ACTIVE}[data-testid="file-listing"]`).first();   // not the last block: a drop adds its own
  await frame(listing);
  await dropFiles(page, listing, [path.join(desk, 'site-assets')], {label: 'site-assets'});
  await listing.getByText('site-assets').first().waitFor({timeout: 30_000});
  fs.rmSync(desk, {recursive: true});
  await d.mark('remote-drop');
  await d.sleep(3000);
  await runCommand(page, 'Get-ChildItem site-assets -Recurse -File | Select-Object Name, Length');
  for (const name of Object.keys(FILES)) await lastBlock(page).getByText(path.basename(name)).first().waitFor({timeout: 20_000});
  await d.mark('remote-landed');
  await d.sleep(1200);

  // Both machines live in one console: its target dialog lists this computer and build-server, and
  // one click on the home row runs the next command here again.
  await clickOn(page, target);
  await dialog.waitFor({state: 'visible', timeout: 10_000}).catch(() => {});
  await d.mark('switch');
  await targetHome(page, {pause: 2200});
  await vo;
  await d.sleep(800);
};
