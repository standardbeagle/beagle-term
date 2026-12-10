// A running inline terminal block carries the grip and the × a tile has (#169); a browser page
// beside it closes without rearranging anything else (#166).
import {installCursor, openApp, runCommand, newDesktop, waitForPty, clickOn, spotlight, say} from '../../lib/beagle.mjs';
import {beaglectl, stackSpawn, bridgeLoopback} from '../../lib/stack.mjs';

const ACTIVE = '.desktop-content:not(.hidden) ';
const page_ = (title, body, bg) => `printf '%s' '<!doctype html><meta charset=utf-8><title>${title}</title><body style="font:20px system-ui;background:${bg};color:#e8eef6;padding:36px"><h1>${title}</h1>${body}</body>'`;
const PAGES = [
  page_('Retry dashboard', '<p>502s retried: 41</p><p>Gave up: 0</p>', '#10223a') + ' > status.html',
  page_('API docs', '<p>POST /payments</p><p>Retries: 3, backoff 200ms</p>', '#1d2a1a') + ' > docs.html',
].join(' && ');

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  const web = stackSpawn(`mkdir -p ~/site && cd ~/site && ${PAGES} && exec python3 -m http.server 8099 --bind 127.0.0.1`);
  await bridgeLoopback(page);
  // The restored desktop may have a terminal in front (no "Enter command"): wait for the app, not a ready bar.
  await openApp(page, d.env.UPSTREAM_URL, {ready: false});
  await newDesktop(page);
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await runCommand(page, 'htop', {wait: 'started'});
  await waitForPty(page);
  await page.waitForTimeout(2500);
  d.mark('go');
  const block = page.locator(`${ACTIVE}.execution-block`).filter({has: page.locator('.inline-pty')}).last();
  const grip = block.getByTestId('pane-drag-handle').first();
  const close = block.getByTestId('pane-close').first();
  const n13 = say(d, 'n13', {wait: false});
  await page.waitForTimeout(1200);
  if (!(await spotlight(page, grip, {ms: 2000}))) console.log('  inline: no grip');
  await page.waitForTimeout(1800);
  if (!(await spotlight(page, close, {ms: 2000}))) console.log('  inline: no close');
  await n13;
  page.once('dialog', (dlg) => dlg.accept().catch(() => {}));
  if (await close.count()) await clickOn(page, close);
  await page.waitForTimeout(1500);
  d.mark('closed');

  // A page beside the shell, closed with its ✕: the rest stays exactly where it was.
  for (const f of ['status.html', 'docs.html']) {
    await beaglectl('open', '--panel', '--new', `http://127.0.0.1:8099/${f}`).catch((e) => console.log('  inline: open:', e.message));
    await page.waitForTimeout(2000);
  }
  const panels = page.locator(`${ACTIVE}[data-testid="browser-panel"]`);
  await panels.first().waitFor({timeout: 15_000}).catch(() => console.log('  inline: no browser panel'));
  console.log(`  inline: ${await panels.count()} browser panels`);
  const panel = panels.last();
  await page.waitForTimeout(2500);
  d.mark('browser');
  await say(d, 'n14', {wait: false});
  await page.waitForTimeout(1500);
  const x = panel.getByTestId('browser-panel-close');
  if (await x.count()) { await spotlight(page, x, {ms: 1500}); await page.waitForTimeout(900); await clickOn(page, x); }
  await d.sleep(2600);
  web.kill('SIGTERM');
};
