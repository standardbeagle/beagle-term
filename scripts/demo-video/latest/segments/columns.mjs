// The dock is columns beside the tiles (#170/#171/#174): a Preview column of live, scaled screens,
// a Compact column of phone-style icons with one hover card, and the Background strip with its count.
import {installCursor, openApp, runCommand, clickOn, frontConsole, glide, spotlight, say, statusMenu, openTile} from '../../lib/beagle.mjs';
import {beaglectl, findTerminal} from '../../lib/stack.mjs';

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  // Each terminal opens as a tile IN the project (the store's own tile spawn with a cwd; `/tile`
  // opens in the home directory), so it is named by its project; then each is docked.
  for (const [command, args] of [
    ['claude', ['--role', 'api', 'Add retry with backoff to the payments client']],
    ['claude', ['--role', 'docs', 'Update the README for the retry options']],
    ['htop', []],
    ['claude', ['--role', 'migrate', 'Split the orders table']],
  ]) {
    await openTile(page, command, args, '/home/demo/beagle-demo');
    await page.waitForTimeout(1500);
    await frontConsole(page);
  }
  for (const needles of [['claude', 'api'], ['claude', 'docs'], ['htop'], ['claude', 'migrate']]) {
    const t = await findTerminal(needles, {timeout: 20_000}).catch((e) => console.log('  find:', e.message));
    if (t) await beaglectl('desktop', 'dock', t.processId, '--column', 'preview')
      .catch((e) => console.log('  dock:', e.message));
  }
  const dock = page.locator('aside.dock-sidebar');
  if (!(await dock.isVisible().catch(() => false))) await statusMenu(page, 'dock');
  const columns = dock.getByTestId('dock-column');
  await page.waitForFunction(() => document.querySelectorAll('aside.dock-sidebar [data-testid="dock-card"]').length >= 4, null, {timeout: 30_000})
    .catch(() => console.log('  columns: fewer than 4 cards'));
  await page.waitForTimeout(3000);
  console.log('  columns: cards', await dock.getByTestId('dock-card').count());
  d.mark('go');
  await spotlight(page, columns.first(), {ms: 2600});
  await say(d, 'n1');

  // Two cards into a new Compact column, by the card's ⋯ menu (the keyboard and touch way).
  for (const pick of ['migrate', 'docs']) {
    const card = columns.first().getByTestId('dock-card').filter({hasText: pick}).first();
    const target = (await card.count()) ? card : columns.first().getByTestId('dock-card').last();
    await target.hover();
    await clickOn(page, target.getByTestId('dock-tile-menu'));
    const compact = await columns.count() > 1 ? page.locator('[data-testid^="dock-move-to-"]').filter({hasText: /Compact/}).first()
      : page.getByTestId('dock-move-to-new-compact');
    await page.waitForTimeout(500);
    await clickOn(page, compact);
    await page.waitForTimeout(900);
  }
  d.mark('compact');
  const icons = columns.nth(1).getByTestId('dock-card');
  await spotlight(page, columns.nth(1), {ms: 2400});
  await say(d, 'n2');

  // One hover surface on a compact icon.
  const icon = icons.first();
  if (await icon.count()) {
    const b = await icon.boundingBox();
    await glide(page, b.x + b.width / 2, b.y + b.height / 2);
    await page.getByTestId('dock-hover').first().waitFor({timeout: 4000}).catch(() => console.log('  columns: no hover card'));
  }
  d.mark('hover');
  await say(d, 'n3');
  await glide(page, 700, 300);

  // Background work: counted on a strip; the dock never jumps.
  await runCommand(page, 'Start-Job { Start-Sleep 40 } | Out-Null', {delay: 30});
  const bg = dock.getByTestId('dock-background');
  const badge = bg.getByTestId('dock-background-badge');
  await badge.waitFor({timeout: 15_000}).catch(() => console.log('  columns: no background badge'));
  d.mark('background');
  await spotlight(page, bg, {ms: 2400});
  await say(d, 'n4');
  if (await bg.getByTestId('dock-background-expand').count()) {
    await clickOn(page, bg.getByTestId('dock-background-expand'));
    await d.sleep(2200);
    if (await bg.getByTestId('dock-background-collapse').count()) await clickOn(page, bg.getByTestId('dock-background-collapse'));
  }
  await d.sleep(1200);
};
