// Several agents at once: each on its own desktop, docked as cards with the shared activity
// states; the one that needs you lights its tab; answer it; restart the session server and watch
// the interrupted agent come back and continue by itself. Agents are lib/fake-agent.sh (`claude`).
import {installCursor, openApp, runCommand, clickOn, frontConsole, sel, waitAnyPty} from '../../lib/beagle.mjs';
import {beaglectl, findTerminal, stackSh} from '../../lib/stack.mjs';

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  for (const [role, task] of [
    ['api', 'Add retry with backoff to the payments client'],
    ['docs', 'Update the README for the retry options'],
    ['migrate', 'Split the orders table'],
    ['lint', 'Lint the payments package'],
  ]) {
    await runCommand(page, `/tile claude --role ${role} "${task}"`, {delay: 0, jitter: 0, wait: false});
    await page.waitForTimeout(1200);
    await frontConsole(page);
  }
  // Dock every agent into the main desktop's drawer, so their cards sit side by side.
  // All at once: the lint agent finishes and exits within seconds, and must be docked before it does.
  await Promise.all(['api', 'docs', 'migrate', 'lint'].map(async (role) => {
    const t = await findTerminal(['claude', role], {timeout: 15_000}).catch((e) => console.log('  find:', e.message));
    if (t) await beaglectl('desktop', 'dock', t.processId).then((o) => console.log(`  dock ${role}: ${o.trim().slice(0, 160)}`))
      .catch((e) => console.log('  dock:', e.message));
  }));
  const toggle = page.locator('.status-btn.dock-toggle');
  if (await page.locator('aside.dock-sidebar.hidden').count()) await clickOn(page, toggle);
  d.mark('tiles');
  await page.locator('[data-testid="dock-card"]').first().waitFor({timeout: 30_000});
  d.mark('ready');
  await d.sleep(4000);
  d.mark('states');

  // The api agent asks permission: its card and its tab say so.
  const card = page.locator('[data-testid="dock-card"]').filter({has: page.locator('.state-ring[data-state="needs-input"]')}).first();
  await card.waitFor({timeout: 60_000});
  d.mark('needs-input');
  await d.sleep(3500);
  await page.evaluate(() => window.dispatchEvent(new Event('blur')));   // the user looked away
  await d.sleep(2500);
  d.mark('attention');
  await page.evaluate(() => window.dispatchEvent(new Event('focus')));
  await d.sleep(1500);

  // Answer it: open the card, press 1.
  await clickOn(page, card);
  await d.sleep(1500);
  await page.keyboard.press('1');
  d.mark('answered');
  await waitAnyPty(page, /Running vitest/, 20_000).catch(() => {});
  await d.sleep(2500);

  // Restart the session server while the agent works; it comes back and is told to continue.
  d.mark('restart');
  await stackSh('beaglectl shutdown announce --immediately --reason "demo restart"').catch((e) => console.log('  announce:', e.message));
  const note = page.locator('[data-testid^="surface-beagle-autocontinue-"]').first();
  await note.waitFor({timeout: 120_000}).catch(() => console.log('  no auto-continue note appeared'));
  d.mark('continued');
  await waitAnyPty(page, /Back on track/, 60_000).catch(() => {});
  await d.sleep(4000);
};
