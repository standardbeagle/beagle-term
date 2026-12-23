// e2e: linux
/**
 * A window too narrow for the rail beside the work (rail-width.ts railCrowdsWork): a phone-sized or snapped window.
 * The 264 px rail used to stay open beside a 390 px window and leave the pane 126 px, until the user collapsed it.
 * Now the rail shows collapsed there, opening it lays it OVER the work (the pane keeps its width, so its terminals
 * are not resized), Esc or a press on the work puts it away, and the user's stored choice is untouched: widened
 * again, the window shows the rail as it was left.
 */
import { test, expect, type Page, type Locator } from '@playwright/test';
import { waitForSession } from '../fixtures';

const rail = (page: Page) => page.locator('nav.sidebar');
const toggle = (page: Page) => page.getByTestId('rail-collapse');
const work = (page: Page) => page.locator('main.main');
const width = (l: Locator) => l.evaluate((el) => el.getBoundingClientRect().width);
const COLLAPSED = 48;

async function railOpen(page: Page, open: boolean) {
  await expect(toggle(page)).toHaveAttribute('aria-label', open ? 'Collapse sidebar' : 'Expand sidebar');
}

test('a narrow window shows the rail collapsed, and opened it lies over the work', async ({ page }) => {
  await page.setViewportSize({ width: 1400, height: 820 });
  await waitForSession(page, '/?auto-session');
  // The user's choice: the rail open.
  if ((await toggle(page).getAttribute('aria-label')) === 'Expand sidebar') await toggle(page).click();
  await railOpen(page, true);
  const wideRail = await width(rail(page));
  expect(wideRail).toBeGreaterThan(COLLAPSED);

  for (const [w, h] of [[390, 844], [600, 800]] as const) {
    await page.setViewportSize({ width: w, height: h });
    await railOpen(page, false);
    await expect.poll(() => width(work(page)), { message: `the work is crowded at ${w} px` }).toBeGreaterThanOrEqual(w - COLLAPSED - 1);

    // Opened: over the work, which keeps its width.
    await toggle(page).click();
    await railOpen(page, true);
    await expect.poll(() => width(rail(page))).toBeGreaterThan(COLLAPSED);
    expect(await width(work(page)), 'the open rail pushed the work').toBeGreaterThanOrEqual(w - COLLAPSED - 1);
    const box = (await rail(page).boundingBox())!;
    expect(box.x).toBeGreaterThanOrEqual(0);
    expect(box.x + box.width, 'the open rail runs past the window').toBeLessThanOrEqual(w);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), 'the window scrolls sideways').toBe(true);

    // Esc puts it away (focus is on its toggle) ...
    await toggle(page).focus();
    await page.keyboard.press('Escape');
    await railOpen(page, false);

    // ... and so does a press on the work.
    await toggle(page).click();
    await railOpen(page, true);
    const workBox = (await work(page).boundingBox())!;
    await page.mouse.click(workBox.x + workBox.width - 16, workBox.y + workBox.height / 2);
    await railOpen(page, false);
  }

  // Widened again: the rail is as the user left it, open, at its width.
  await page.setViewportSize({ width: 1400, height: 820 });
  await railOpen(page, true);
  await expect.poll(() => width(rail(page))).toBe(wideRail);
});
