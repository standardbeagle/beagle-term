// Close a desktop tab: it detaches, keeps running under "Closed here", and reattaches whole.
import {installCursor, openApp, clickOn, waitForPty, sel, say} from '../../lib/beagle.mjs';
import {lastStep, waitStepAbove} from '../../lib/build-steps.mjs';

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL, {ready: false});   // desktop 1 is mid-build
  await waitForPty(page);
  d.mark('ready');
  const n6 = say(d, 'n6', {wait: false});
  await d.sleep(1200);
  const row = page.locator(sel.tabs).first();
  const name = (await row.locator('.tab-name').innerText()).trim();
  const before = await lastStep(page);
  await row.hover();
  await d.sleep(500);
  await clickOn(page, row.locator('.tab-close'));
  const item = page.locator('nav.sidebar .detached-list .detached-item').filter({hasText: name}).first();
  await item.waitFor({state: 'visible', timeout: 15_000});
  await n6;
  d.mark('detached');
  await say(d, 'n7');
  await clickOn(page, item.locator('.detached-name'));
  await page.locator(sel.tabs).filter({hasText: name}).first().waitFor({timeout: 15_000});
  // Reattach makes it a tab again; select it if it did not become the active one.
  const tab = page.locator(sel.tabs).filter({hasText: name}).first();
  if (!/\bactive\b/.test((await tab.getAttribute('class')) || '')) await clickOn(page, tab);
  await waitForPty(page);
  await waitStepAbove(page, before + 10);
  d.mark('reattached');
  console.log(`  detach: step ${before} at detach, ${await lastStep(page)} after reattach`);
  await say(d, 'n8');
  await d.sleep(1200);
};
