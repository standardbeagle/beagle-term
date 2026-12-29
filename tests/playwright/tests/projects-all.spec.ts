// e2e: linux
/**
 * The page "All projects", from the sidebar's Projects list: on a desktop, a tablet and a phone, light and dark, every state it
 * has; what is cut off, what is too small to touch, what axe finds, and the way through it by keyboard.
 *
 * Needs only the frontend: the page's socket is answered with a fixed desktop and the invented scenes of plan-fixtures.ts.
 *
 * It makes the pictures too, into BEAGLE_E2E_UI_SWEEP_OUT. BEAGLE_PLAN_SCENE_FILE names a JSON file with one `PlanScene` to
 * draw in place of the invented ones; then only the pictures are made. Such a file and its pictures stay out of the repo.
 */
import { readFileSync } from 'node:fs';
import { test, expect, type Locator } from '@playwright/test';
import { scenes, type PlanScene, type SceneName } from '../../../src/BeagleTerm.Frontend/src/lib/components/plan/plan-fixtures';
import { faults, open, overflowing, picture, SCENE_FILE, SIZES, tooSmall } from '../fixtures/plan-world';

// Each test loads the whole page: up to 60 s for the first one, on a cold dev server on a busy runner.
test.describe.configure({ timeout: 180_000 });

if (SCENE_FILE) {
  for (const size of SIZES) for (const scheme of ['dark', 'light'] as const) {
    test(`pictures of the scene in the file: ${size.name}, ${scheme}`, async ({ browser, baseURL }) => {
      await open(browser, baseURL, size, JSON.parse(readFileSync(SCENE_FILE!, 'utf8')) as PlanScene, async (w) => {
        await w.page.emulateMedia({ colorScheme: scheme });
        await w.openPage();
        await expect(w.frame().getByTestId('plan-say')).toBeVisible();
        await picture(w.page, `scene-${size.name}-${scheme}`);
      });
    });
  }
} else {
  const SIGNS: Array<[SceneName, (f: Locator) => Locator]> = [
    ['nothingWaits', (f) => f.getByText('No question, permission or sign-in waits for you')],
    ['hostAway', (f) => f.getByTestId('plan-say').getByText('does not answer.')],
    ['olderHost', (f) => f.getByText('needs a newer BeagleTerm').first()],
    ['oldData', (f) => f.getByTestId('plan-caution').getByText('last read')],
    ['cutShort', (f) => f.getByText('At least 13.')],
    ['standsStill', (f) => f.getByText('Merge queue stands still')],
    ['heldBack', (f) => f.getByTestId('plan-caution').getByText('read again from')],
    ['firstRead', (f) => f.getByTestId('plan-caution').getByText('still being read')],
    ['longTitles', (f) => f.getByTestId('plan-say')],
    ['many', (f) => f.getByText('Nothing open:')],
    ['noSources', (f) => f.getByRole('list', { name: 'Machines' }).getByText('laptop')],
    ['empty', (f) => f.getByText('No projects yet')]
  ];

  for (const size of SIZES) {
    test(`every state fits and can be used: ${size.name}`, async ({ browser, baseURL }) => {
      await open(browser, baseURL, size, scenes.normal(), async (w) => {
        const check = async (name: string) => {
          expect(await overflowing(w.frame()), `${name}: cut off or scrolls sideways`).toEqual([]);
          if (size.touch) expect(await tooSmall(w.frame()), `${name}: too small to touch`).toEqual([]);
        };
        await w.page.emulateMedia({ colorScheme: 'dark' });
        await w.openProjects();
        await expect(w.page.getByTestId('project-plan-line').first()).toBeVisible({ timeout: 15_000 });
        await picture(w.page, `sidebar-${size.name}`);
        if (size.touch) expect(await tooSmall(w.page.getByTestId('plan-nav'))).toEqual([]);
        await w.press(w.page.getByTestId('plan-nav').getByRole('button', { name: /All projects/ }));
        await expect(w.frame().getByTestId('plan-piece').first()).toBeVisible({ timeout: 30_000 });
        // A sidebar that lay over the page is gone.
        if (size.name === 'phone') await expect(w.page.getByTestId('plan-nav')).toBeHidden();

        for (const scheme of ['dark', 'light'] as const) {
          await w.page.emulateMedia({ colorScheme: scheme });
          await check(`normal, ${scheme}`);
          expect(await faults(w.page), scheme).toEqual([]);
          await picture(w.page, `normal-${size.name}-${scheme}`);
        }
        await w.press(w.frame().getByTestId('plan-piece').nth(1));
        await expect(w.page.getByTestId('plan-detail')).toBeVisible();
        await check('detail');
        expect(await faults(w.page), 'detail').toEqual([]);
        await picture(w.page, `detail-${size.name}`);
        await w.press(w.page.getByRole('button', { name: 'Close the detail' }));

        await w.page.emulateMedia({ colorScheme: 'dark' });
        for (const [name, sign] of SIGNS) {
          await w.change(scenes[name](), sign(w.frame()));
          await check(name);
          await picture(w.page, `${name}-${size.name}`);
        }
      });
    });
  }

  for (const size of SIZES) {
    test(`a plan's question waits under "Needs you" and is answered in the question panel: ${size.name}`, async ({ browser, baseURL }) => {
      await open(browser, baseURL, size, scenes.readyWork(), async (w) => {
        await w.openPage();
        const ask = w.frame().getByTestId('plan-waits').filter({ hasText: 'Should the new palette be the one everybody gets at first?' });
        await expect(ask).toHaveCount(1);
        await ask.scrollIntoViewIfNeeded();
        for (const scheme of ['dark', 'light'] as const) {
          await w.page.emulateMedia({ colorScheme: scheme });
          await picture(w.page, `plan-asks-${size.name}-${scheme}`);
        }
        expect(await overflowing(w.frame())).toEqual([]);
        await w.press(ask.getByRole('button'));
        const panel = w.page.getByTestId('notice-column');
        await expect(panel.getByTestId('post-round')).toBeInViewport();
        await expect(panel).toContainText('Colours for people who mix up red and green');
        await expect(panel.getByTestId('post-round-option')).toHaveCount(2);
        await expect(w.frame()).toHaveCount(0);
        await picture(w.page, `plan-asked-${size.name}`);
      });
    });
  }

  test('all the way through by keyboard', async ({ browser, baseURL }) => {
    await open(browser, baseURL, SIZES[0], scenes.normal(), async (w) => {
      const { page } = w;
      await w.openProjects();
      // The list's filter button lies over the corner: the first entry ends before it.
      const first = (await page.getByTestId('plan-nav').getByRole('button').first().boundingBox())!;
      expect(first.x + first.width).toBeLessThanOrEqual((await page.getByTestId('rail-filter-button').boundingBox())!.x);
      const entry = page.getByTestId('plan-nav').getByRole('button', { name: /All projects/ });
      await entry.focus();
      await page.keyboard.press('Enter');
      await expect(w.frame().getByRole('heading', { name: 'All projects' })).toBeFocused();
      await expect(entry).toHaveAttribute('aria-current', 'page');
      const piece = w.frame().getByTestId('plan-piece').first();
      await expect(piece).toBeVisible();
      const met: string[] = [];
      for (let i = 0; i < 40 && !(await piece.evaluate((e) => e === document.activeElement)); i++) {
        await page.keyboard.press('Tab');
        met.push(await page.evaluate(() => document.activeElement?.textContent?.trim() ?? ''));
      }
      await expect(piece).toBeFocused();
      expect(met).toContain('Answer');
      expect(await piece.evaluate((e) => getComputedStyle(e).outlineStyle)).not.toBe('none');
      await page.keyboard.press('Enter');
      await expect(page.getByTestId('plan-detail')).toBeVisible();
      await page.keyboard.press('Escape');
      await expect(page.getByTestId('plan-detail')).toHaveCount(0);
      await expect(piece).toBeFocused();
      await page.keyboard.press('Escape');
      await expect(w.frame()).toHaveCount(0);
    });
  });

  test('larger text: the page folds, and nothing is cut off', async ({ browser, baseURL }) => {
    await open(browser, baseURL, SIZES[0], scenes.normal(), async (w) => {
      await w.openPage();
      // A browser panel under the page would show itself again, and take the keyboard there.
      await expect(w.page.locator('.desktops-row')).toHaveAttribute('inert', '');
      await expect(w.frame().getByTestId('plan-piece').first()).toBeVisible();
      expect(await w.frame().evaluate((e) => parseFloat(getComputedStyle(e.querySelector('h3')!).fontSize))).toBeGreaterThan(20);
      expect(await overflowing(w.frame())).toEqual([]);
      await picture(w.page, 'large-text-desktop');
    }, { 'settings.font.uiSize': '24' });
  });
}
