// Fleet and Projects are lenses of the left rail, opened from the slim status bar's ⋯ menu (#172/#173), and
// the rail's rows lead with their project (#168/#175).
import {installCursor, openApp, clickOn, spotlight, say, moreMenuItem} from '../../lib/beagle.mjs';
import {enableFleet} from '../../lib/stack.mjs';

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await enableFleet().catch((e) => console.log('  fleet:', e.message));
  await openApp(page, d.env.UPSTREAM_URL);
  await page.waitForTimeout(4000);
  d.mark('go');
  // The slim bar: state on the left, the main entries on the right.
  await spotlight(page, page.locator('.status-bar'), {ms: 2600, pad: 2});
  await say(d, 'n5');

  await moreMenuItem(page, 'status-fleet', {show: 900});
  const fleet = page.getByTestId('fleet-lens');
  await fleet.waitFor({timeout: 8000}).catch(() => console.log('  rail: no fleet lens'));
  const expand = fleet.getByTestId('dock-fleet-expand').first();
  await expand.waitFor({timeout: 20_000}).catch(() => console.log('  rail: no fleet machine to expand'));
  if (await expand.count()) await clickOn(page, expand);
  d.mark('fleet');
  await spotlight(page, fleet, {ms: 2600});
  await say(d, 'n6');

  await moreMenuItem(page, 'status-projects', {show: 600});
  const projects = page.getByTestId('projects-lens');
  await projects.waitFor({timeout: 8000}).catch(() => console.log('  rail: no projects lens'));
  d.mark('projects');
  await spotlight(page, projects, {ms: 2600});
  await say(d, 'n7');

  // Back to Sessions: every row leads with its project, the command beneath.
  const sessions = page.locator('[data-testid="rail-lenses"] [data-lens="sessions"]');
  if (await sessions.count()) await clickOn(page, sessions);
  await page.waitForTimeout(800);
  const folded = page.locator('[role="treeitem"][aria-selected="true"][aria-expanded="false"]').first();
  if (await folded.count()) { await folded.focus(); await page.keyboard.press('ArrowRight'); }
  await page.waitForTimeout(800);
  d.mark('sessions');
  const rows = page.locator('[data-testid="process-row"]');
  if (await rows.count() > 1) await spotlight(page, rows.nth(1), {ms: 2600});
  await say(d, 'n8');
};
