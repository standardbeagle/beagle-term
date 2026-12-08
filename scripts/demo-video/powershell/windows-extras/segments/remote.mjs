// Local and SSH side by side: a second desktop on an SSH host (its session server deployed on
// first connect), PowerShell objects from the remote machine, and a folder dropped on a REMOTE
// listing — streamed to the host over the session's own SSH connection.
import {guardSay, installCursor, openApp, clickOn, waitReady, sel, lastBlock, runCommand, frame, dropPaths} from '../../lib/ps.mjs';
import {stackSh} from '../../../lib/stack.mjs';
import {spawnSync} from 'node:child_process';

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
  guardSay(d);
  const home = (await stackSh('printf %s "$HOME"')).trim();
  // The fixture key as the stack account's default identity (see upstream.mjs for why not IdentityFile).
  await stackSh('mkdir -p ~/.ssh && chmod 700 ~/.ssh && k=$(find / -path "*/ssh/id_demo" 2>/dev/null | head -1)'
    + ' && [ -n "$k" ] && cp "$k" ~/.ssh/id_ed25519 && chmod 600 ~/.ssh/id_ed25519');
  const frames = [];
  page.on('websocket', (ws) => ws.on('framereceived', ({payload}) => {
    const t = String(payload);
    if (/error|fail/i.test(t)) frames.push(t);
  }));
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL);
  // The SSH config's hosts become profiles in the "+ New" picker.
  await page.evaluate(async () => {
    const m = await import('/src/lib/stores/session.svelte.ts');
    await m.sessionStore.importSshConfig();
  });
  await d.mark('ready');
  await d.sleep(400);

  let vo = d.say('n3', {wait: false});
  const before = await page.locator(sel.tabs).count();
  await clickOn(page, sel.newDesktop);
  const picker = page.locator('.picker-popover');
  await picker.waitFor({state: 'visible', timeout: 10_000});
  await d.sleep(900);
  await clickOn(page, picker.locator('.picker-item', {hasText: 'build-server'}).first());
  await d.mark('connecting');
  await page.waitForFunction(([s, n]) => document.querySelectorAll(s).length > n, [sel.tabs, before], {timeout: 15_000});
  try {
    await waitReady(page, 240_000);
  } catch (e) {
    await explainStuckConnect(page, frames);
    throw e;
  }
  await page.locator('.desktop-content:not(.hidden) .connection-badge, .connection-badge').first()
    .waitFor({state: 'visible', timeout: 60_000}).catch(() => {});
  await d.mark('connected');
  await d.sleep(1200);

  await runCommand(page, 'Get-Process | Sort-Object WorkingSet64 -Descending | Select-Object -First 5 Name, Id, WorkingSet64');
  await frame(lastBlock(page));
  await d.mark('remote-objects');
  await d.sleep(1600);

  await vo;
  vo = d.say('n4', {wait: false});
  await runCommand(page, 'Get-ChildItem');
  const listing = lastBlock(page).locator('[data-testid="file-listing"]').first();
  await frame(listing);
  await dropPaths(page, listing, [{name: 'site-assets', path: `${home}/Desktop/site-assets`, dir: true}]);
  await d.mark('remote-drop');
  await d.sleep(3000);
  await runCommand(page, 'Get-ChildItem site-assets -Recurse -File | Select-Object Name, Length');
  await d.mark('remote-landed');
  await d.sleep(1200);

  // Back to the local desktop: both live, side by side in the rail.
  await clickOn(page, page.locator(sel.tabs).first());
  await d.sleep(1600);
  await clickOn(page, page.locator(sel.tabs).nth(before));
  await d.mark('switch');
  await vo;
  await d.sleep(800);
};
