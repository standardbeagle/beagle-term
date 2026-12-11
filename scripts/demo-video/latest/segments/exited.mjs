// An exited terminal tile offers Resume and Dismiss (#177), and a terminal whose exit status the
// daemon cannot know (adopted in a live upgrade) ends as "ended", not a failed -1 (#180).
import {installCursor, openApp, runCommand, newDesktop, showDesktop, frontConsole, openTile, clickOn, spotlight, say, waitAnyPty, allPtyText} from '../../lib/beagle.mjs';
import {upgradeDaemon, stackSh} from '../../lib/stack.mjs';

const ACTIVE = '.desktop-content:not(.hidden) ';

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  // The restored desktop may have a terminal in front (no "Enter command"): wait for the app, not a ready bar.
  await openApp(page, d.env.UPSTREAM_URL, {ready: 'app'});
  const desk = await newDesktop(page);
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  for (const [sid, task] of [['7c9e6679-7425-40de-944b-e07fc1f90ae7', 'Update the changelog'],
    ['3b1f2c9e-58d4-4a7b-9c11-2f6e8d0a4b52', 'Bump the version']]) {
    await showDesktop(page, desk);
    await openTile(page, 'claude', ['--role', 'quit', '--session-id', sid, task], '/home/demo/beagle-demo');
    await page.waitForTimeout(1500);
    await frontConsole(page).catch(() => {});
  }
  const actions = page.getByTestId('ended-tile-actions');
  await page.waitForFunction(() => document.querySelectorAll('[data-testid="ended-tile-resume"]').length >= 2, null, {timeout: 40_000})
    .catch(() => console.log('  exited: fewer than 2 Resume buttons'));
  await page.waitForTimeout(1000);
  d.mark('go');
  await showDesktop(page, desk);
  await spotlight(page, actions.first(), {ms: 2400});
  await say(d, 'n17');
  // Dismiss the second one: it leaves the desktop, nothing is killed.
  const dismiss = page.getByTestId('ended-tile-dismiss');
  if (await dismiss.count() > 1) await clickOn(page, dismiss.nth(1));
  await page.waitForTimeout(1200);
  d.mark('dismissed');
  const resume = page.getByTestId('ended-tile-resume').first();
  if (await resume.count()) await clickOn(page, resume);
  await waitAnyPty(page, /Resumed session/, 20_000).catch(() => console.log('  exited: no resumed line'));
  d.mark('resumed');
  await say(d, 'n18');

  // "ended": a terminal the daemon adopted in a live upgrade, whose status it cannot collect.
  await frontConsole(page).catch(() => {});
  await runCommand(page, 'count', {wait: 'started'});
  const [, pid] = await waitAnyPty(page, /counter pid (\d+)/, 20_000).catch(() => [null, null]);
  const up = await upgradeDaemon().catch((e) => `upgrade failed: ${e.message}`);
  console.log(`  exited: ${up}`);
  await page.waitForTimeout(4000);
  if (pid) await stackSh(`kill ${pid}`).catch((e) => console.log('  exited: kill:', e.message));
  const badge = page.locator(`${ACTIVE}[data-testid="exit-unknown"]`).last();
  await badge.waitFor({timeout: 15_000}).catch(() => console.log('  exited: no "ended" badge'));
  d.mark('ended');
  await showDesktop(page, desk);
  await spotlight(page, badge, {ms: 2600});
  await say(d, 'n19');
  console.log('  exited: screen', (await allPtyText(page)).slice(-200).replace(/\n/g, ' | '));
};
