// e2e: linux
/**
 * One project's page with a piece's detail, as projects-all.spec.ts does it for the page above: three sizes, light and dark,
 * every state; what is cut off, what is too small to touch, what axe finds, and the way through it by keyboard.
 *
 * Pictures go into BEAGLE_E2E_UI_SWEEP_OUT. BEAGLE_PLAN_SCENE_FILE names a JSON file with one `PlanScene` to draw in place of
 * the invented ones (its first project, and that one's first piece); such a file and its pictures stay out of the repo.
 */
import { readFileSync } from 'node:fs';
import { test, expect, type Locator } from '@playwright/test';
import { NOW, ORCHARD, scenes, type PlanScene, type SceneName } from '../../../src/BeagleTerm.Frontend/src/lib/components/plan/plan-fixtures';
import { faults, open, overflowing, picture, SCENE_FILE, SIZES, tooSmall, type World } from '../fixtures/plan-world';

// Each test loads the whole page: up to 60 s for the first one, on a cold dev server on a busy runner.
test.describe.configure({ timeout: 180_000 });

/** Through All projects, by the project's name. */
async function openProject(w: World, name: string) {
  await w.openPage();
  await w.press(w.frame().getByTestId('plan-project-name').filter({ hasText: name }).first());
  await expect(w.frame().getByTestId('project-next')).toBeVisible({ timeout: 30_000 });
}

const wholePage = async (w: World, name: string) => {
  await picture(w.page, name);
  // What is below the fold, a screen at a time.
  const more = await w.frame().evaluate((el) => {
    const scroller = [el, ...el.querySelectorAll<HTMLElement>('*')].find((e) => e.scrollHeight > e.clientHeight + 40 && ['auto', 'scroll'].includes(getComputedStyle(e).overflowY));
    scroller?.setAttribute('data-e2e-scroller', '');
    return scroller ? Math.ceil(scroller.scrollHeight / scroller.clientHeight) - 1 : 0;
  });
  const scroller = w.page.locator('[data-e2e-scroller]').first();
  for (let i = 1; i <= Math.min(more, 5); i++) {
    await scroller.evaluate((e, n) => { e.scrollTop = n * e.clientHeight * 0.95; }, i);
    await picture(w.page, `${name}-${i + 1}`);
  }
  if (more > 0) await scroller.evaluate((e) => { e.scrollTop = 0; });
};

if (SCENE_FILE) {
  for (const size of SIZES) for (const scheme of ['dark', 'light'] as const) {
    test(`pictures of the scene in the file: ${size.name}, ${scheme}`, async ({ browser, baseURL }) => {
      const scene = JSON.parse(readFileSync(SCENE_FILE!, 'utf8')) as PlanScene;
      await open(browser, baseURL, size, scene, async (w) => {
        await w.page.emulateMedia({ colorScheme: scheme });
        await openProject(w, scene.overview.find((h) => h.result)!.result!.projects[0].name);
        await wholePage(w, `scene-project-${size.name}-${scheme}`);
        await w.press(w.frame().getByTestId('plan-piece').first());
        await expect(w.page.getByTestId('plan-detail')).toBeVisible();
        await picture(w.page, `scene-piece-${size.name}-${scheme}`);
      });
    });
  }
} else {
  const SIGNS: Array<[SceneName, (f: Locator) => Locator]> = [
    ['lateWork', (f) => f.getByTestId('project-late')],
    ['lateUnread', (f) => f.getByTestId('project-late').getByText('At least 2')],
    ['cutShort', (f) => f.getByText('At least 12.')],
    ['heldBack', (f) => f.getByTestId('project-pull-requests').getByText('read again from')],
    ['nothingWaits', (f) => f.getByText('No question, permission or sign-in waits for you')],
    ['hostAway', (f) => f.getByText('did not answer in time').first()],
    ['olderHost', (f) => f.getByText('needs a newer BeagleTerm').first()],
    ['oldData', (f) => f.getByTestId('project-pull-requests').getByText('As read')],
    ['longTitles', (f) => f.getByTestId('plan-piece').first().getByText('Keep every customer')]
  ];

  for (const size of SIZES) {
    test(`every state fits and can be used: ${size.name}`, async ({ browser, baseURL }) => {
      await open(browser, baseURL, size, scenes.normal(), async (w) => {
        const check = async (name: string) => {
          expect(await overflowing(w.frame()), `${name}: cut off or scrolls sideways`).toEqual([]);
          if (size.touch) expect(await tooSmall(w.frame()), `${name}: too small to touch`).toEqual([]);
        };
        await w.page.emulateMedia({ colorScheme: 'dark' });
        await openProject(w, 'orchard-api');
        await expect(w.frame().getByTestId('project-pull-requests').getByText('#41')).toBeVisible();
        for (const scheme of ['dark', 'light'] as const) {
          await w.page.emulateMedia({ colorScheme: scheme });
          await check(`normal, ${scheme}`);
          expect(await faults(w.page), scheme).toEqual([]);
          await wholePage(w, `project-${size.name}-${scheme}`);
        }

        await w.page.emulateMedia({ colorScheme: 'dark' });
        await w.change(scenes.lateWork(), w.frame().getByTestId('project-late'));
        const row = w.frame().getByTestId('plan-piece').nth(1);
        await w.press(row);
        const detail = w.page.getByTestId('plan-detail');
        await expect(detail.getByTestId('plan-missing')).toBeVisible();
        if (size.name !== 'phone') {
          // Beside the page: the times of the piece that is open stay in sight.
          const lane = (await row.locator('.lane').first().boundingBox())!;
          const box = (await detail.boundingBox())!;
          expect(lane.x + lane.width, 'the detail covers the times').toBeLessThanOrEqual(box.x + 1);
          expect(lane.width).toBeGreaterThan(80);
        }
        await check('detail');
        expect(await faults(w.page), 'detail').toEqual([]);
        await picture(w.page, `piece-${size.name}`);
        await w.press(w.page.getByRole('button', { name: 'Close the detail' }));

        const more = w.frame().getByTestId('project-more');
        await w.press(more);
        await expect(more).toHaveAttribute('aria-expanded', 'true');
        await check('prompts, folders, time and resources');
        await w.press(more);

        for (const [name, sign] of SIGNS) {
          await w.change(scenes[name](), sign(w.frame()));
          await check(name);
          await picture(w.page, `project-${name}-${size.name}`);
        }
        // It went away while its page was open.
        await w.change(scenes.empty(), w.frame().getByTestId('project-not-here'));
        await check('not here');
      });
    });

    test(`Plan work opens its choices within the window: ${size.name}`, async ({ browser, baseURL }) => {
      const seen = new Date(NOW).toISOString();
      const registered = { projects: [{ key: ORCHARD, kind: 'git', name: 'orchard-api', mainRoot: '/home/mira/orchard', checkouts: [], firstSeen: seen, lastActive: seen, pinned: false, offered: true }] };
      await open(browser, baseURL, size, { ...scenes.readyWork(), registered }, async (w) => {
        await openProject(w, 'orchard-api');
        const button = w.frame().getByTestId('project-talk');
        await expect(button).toBeVisible({ timeout: 30_000 });
        expect(await overflowing(w.frame())).toEqual([]);
        await w.press(button);
        const panel = w.page.getByTestId('project-talk-panel');
        await expect(panel.getByTestId('project-talk-agent')).toBeVisible();
        for (const scheme of ['dark', 'light'] as const) {
          await w.page.emulateMedia({ colorScheme: scheme });
          expect(await faults(w.page), scheme).toEqual([]);
          await picture(w.page, `plan-work-${size.name}-${scheme}`);
        }
        const box = (await panel.boundingBox())!;
        expect(box.x).toBeGreaterThanOrEqual(0);
        expect(box.x + box.width).toBeLessThanOrEqual(size.width);
        expect(box.y + box.height).toBeLessThanOrEqual(size.height);
        const below = (await button.boundingBox())!;
        expect(box.y, 'under its button').toBeGreaterThanOrEqual(below.y + below.height);
        if (size.touch) expect(await tooSmall(panel)).toEqual([]);
        await panel.getByTestId('project-talk-terminal').check();
        await panel.getByTestId('project-talk-agent').selectOption('agy');
        await panel.getByTestId('project-talk-model').selectOption('gemini-helium-high');
        await expect(panel.getByTestId('project-talk-effort')).toHaveCount(0);
        await w.page.keyboard.press('Escape');
        await expect(panel).toHaveCount(0);
        await expect(w.frame()).toBeVisible();
      });
    });

    test(`one laptop without GitHub, tracker or scheduler: ${size.name}`, async ({ browser, baseURL }) => {
      await open(browser, baseURL, size, scenes.noSources(), async (w) => {
        await openProject(w, 'paperkite');
        await expect(w.frame().getByTestId('project-pull-requests')).toBeVisible();
        await expect(w.frame().getByRole('alert')).toHaveCount(0);
        expect(await overflowing(w.frame())).toEqual([]);
        await wholePage(w, `project-noSources-${size.name}`);
      });
    });
  }

  test('all the way through by keyboard, its menu too', async ({ browser, baseURL }) => {
    await open(browser, baseURL, SIZES[0], scenes.normal(), async (w) => {
      const { page } = w;
      const tabTo = async (to: Locator) => {
        for (let i = 0; i < 60 && !(await to.evaluate((e) => e === document.activeElement)); i++) await page.keyboard.press('Tab');
        await expect(to).toBeFocused();
        expect(await to.evaluate((e) => getComputedStyle(e).outlineStyle)).not.toBe('none');
      };
      await w.openPage();
      await tabTo(w.frame().getByTestId('plan-project-name').first());
      await page.keyboard.press('Enter');
      await expect(w.frame().getByRole('heading', { name: 'orchard-api', exact: true })).toBeFocused();

      const menu = w.frame().getByTestId('project-menu');
      await expect(menu).toBeVisible();
      await tabTo(menu);
      await page.keyboard.press('Enter');
      const item = page.getByRole('menuitem', { name: 'Open the repository in your browser' });
      await expect(item).toBeVisible();
      await page.keyboard.press('Escape');
      await expect(item).toHaveCount(0);
      // Escape closed the menu, not the page under it.
      await expect(w.frame()).toBeVisible();
      await expect(menu).toBeFocused();

      const piece = w.frame().getByTestId('plan-piece').first();
      await tabTo(piece);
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
    await open(browser, baseURL, SIZES[0], scenes.lateWork(), async (w) => {
      await openProject(w, 'orchard-api');
      await expect(w.frame().getByTestId('project-late')).toBeVisible();
      expect(await overflowing(w.frame())).toEqual([]);
      await w.press(w.frame().getByTestId('plan-piece').nth(1));
      await expect(w.page.getByTestId('plan-detail')).toBeVisible();
      expect(await overflowing(w.frame())).toEqual([]);
      await picture(w.page, 'project-large-text-desktop');
    }, { 'settings.font.uiSize': '24' });
  });
}
