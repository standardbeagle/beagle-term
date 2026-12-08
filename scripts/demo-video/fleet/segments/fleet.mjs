// Several agents at once, docked as cards with the shared activity states; the one that needs you
// lights its desktop tab; answer it and it carries on. Agents are lib/fake-agent.sh (`claude`).
// The restart-and-continue beat lives in restart.mjs, rehearsal only, until it works (see index.md).
import {installCursor, openApp, runCommand, clickOn, frontConsole, waitAnyPty, say} from '../../lib/beagle.mjs';
import {beaglectl, findTerminal} from '../../lib/stack.mjs';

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
  await say(d, 'n1');
  d.mark('states');
  await say(d, 'n2');

  // The api agent asks permission: its card and its tab say so.
  const card = page.locator('[data-testid="dock-card"]').filter({has: page.locator('.state-ring[data-state="needs-input"]')}).first();
  await card.waitFor({timeout: 60_000});
  d.mark('needs-input');
  await say(d, 'n3');
  await page.evaluate(() => window.dispatchEvent(new Event('blur')));   // the user looked away
  await d.sleep(600);
  d.mark('attention');
  await say(d, 'n4');
  await page.evaluate(() => window.dispatchEvent(new Event('focus')));
  await d.sleep(800);

  // Answer it: open the card, press 1.
  const n5 = say(d, 'n5', {wait: false});
  await clickOn(page, card);
  await d.sleep(1200);
  await page.keyboard.press('1');
  d.mark('answered');
  await waitAnyPty(page, /Running vitest/, 20_000).catch(() => console.log('  fleet: no "Running vitest" after the answer'));
  await n5;
  await d.sleep(2500);
};
