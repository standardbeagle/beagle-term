// e2e: linux
/**
 * The page "Next days", as projects-all.spec.ts does it for the first page: three sizes, light and dark, every state; and a
 * move looked at, made and undone by pointer, by touch and by keyboard. The hosts' answers are the invented scenes.
 *
 * Pictures go into BEAGLE_E2E_UI_SWEEP_OUT. BEAGLE_PLAN_SCENE_FILE names a JSON file with one `PlanScene` to draw in place of
 * the invented ones; such a file and its pictures stay out of the repo.
 */
import { readFileSync } from 'node:fs';
import { test, expect, type Locator } from '@playwright/test';
import { scenes, type PlanScene, type SceneName } from '../../../src/BeagleTerm.Frontend/src/lib/components/plan/plan-fixtures';
import { faults, open, overflowing, picture, SCENE_FILE, SIZES, tooSmall, type World } from '../fixtures/plan-world';

// Each test loads the whole page: up to 60 s for the first one, on a cold dev server on a busy runner.
test.describe.configure({ timeout: 180_000 });

async function openDays(w: World) {
  await w.openProjects();
  await w.press(w.page.getByTestId('plan-nav').getByRole('button', { name: /Next days/ }));
  await expect(w.frame().getByRole('heading', { name: 'Next days', exact: true })).toBeVisible({ timeout: 30_000 });
}
const row = (w: World, item: string) => w.frame().locator(`[data-item="${item}"]`);
const mover = (w: World, item: string) => row(w, item).locator('[data-work-key]');
/** Looks at the item as the first of its project: from the menu of a narrow page, with the keys on a wide one. */
async function lookFirst(w: World, item: string, menu?: string) {
  const more = row(w, item).getByTestId('work-more');
  if (await more.isVisible()) {
    await w.press(more);
    await expect(w.page.getByTestId('move-first')).toBeVisible();
    if (menu) await picture(w.page, menu);
    await w.press(w.page.getByTestId('move-first'));
  } else {
    await mover(w, item).focus();
    await w.page.keyboard.press('Alt+Home');
  }
}
const queue = (w: World) => w.frame().getByTestId('work-queued').locator('[data-item^="b-"]').evaluateAll((l) => l.map((e) => (e as HTMLElement).dataset.item));

async function wholePage(w: World, name: string) {
  await picture(w.page, name);
  await w.frame().getByTestId('days-machines').scrollIntoViewIfNeeded().catch(() => {});
  await picture(w.page, `${name}-machines`);
  await w.frame().getByTestId('days-assumes').scrollIntoViewIfNeeded();
  await picture(w.page, `${name}-end`);
  await w.frame().getByTestId('days-assumes').evaluate((e) => {
    for (let p = e.parentElement; p; p = p.parentElement) if (p.scrollTop > 0) p.scrollTop = 0;
  });
}

if (SCENE_FILE) {
  for (const size of SIZES) for (const scheme of ['dark', 'light'] as const) {
    test(`pictures of the scene in the file: ${size.name}, ${scheme}`, async ({ browser, baseURL }) => {
      const scene = JSON.parse(readFileSync(SCENE_FILE!, 'utf8')) as PlanScene;
      await open(browser, baseURL, size, scene, async (w) => {
        await w.page.emulateMedia({ colorScheme: scheme });
        await openDays(w);
        await expect(w.frame().getByTestId('days-assumes')).toBeVisible();
        await wholePage(w, `scene-days-${size.name}-${scheme}`);
        const last = w.frame().locator('[data-testid="work-row"]:has([data-testid="work-up"]) [data-work-key]').last();
        if (await last.count()) {
          await last.focus();
          await w.page.keyboard.press('Alt+ArrowUp');
          await expect(w.frame().getByTestId('move-effect')).toBeVisible();
          await picture(w.page, `scene-move-${size.name}-${scheme}`);
        }
      });
    });
  }
} else {
  const SIGNS: Array<[SceneName, (f: Locator) => Locator]> = [
    ['normal', (f) => f.getByTestId('work-queued')],
    ['empty', (f) => f.getByTestId('work-empty')],
    ['noSources', (f) => f.getByTestId('days-assumes')],
    ['hostAway', (f) => f.getByText('did not answer in time').first()],
    ['olderHost', (f) => f.getByText('needs a newer BeagleTerm').first()],
    ['oldData', (f) => f.getByTestId('days-assumes')],
    ['longTitles', (f) => f.getByTestId('days-assumes')],
    // Last: a host that gives no list later keeps the one it gave.
    ['readyWork', (f) => f.getByTestId('work-entered')]
  ];

  for (const size of SIZES) {
    test(`every state fits and can be used: ${size.name}`, async ({ browser, baseURL }) => {
      await open(browser, baseURL, size, scenes.busyLine(), async (w) => {
        const check = async (name: string) => {
          expect(await overflowing(w.frame()), `${name}: cut off or scrolls sideways`).toEqual([]);
          if (size.touch) expect(await tooSmall(w.frame()), `${name}: too small to touch`).toEqual([]);
        };
        await openDays(w);
        await expect(mover(w, 'b-storms')).toBeVisible();
        for (const scheme of ['dark', 'light'] as const) {
          await w.page.emulateMedia({ colorScheme: scheme });
          await check(`busy, ${scheme}`);
          expect(await faults(w.page), scheme).toEqual([]);
          await wholePage(w, `days-${size.name}-${scheme}`);
        }
        await w.page.emulateMedia({ colorScheme: 'dark' });
        for (const span of ['8 hours', '3 days']) {
          await w.press(w.frame().getByRole('button', { name: span, exact: true }));
          await check(span);
        }
        for (const [name, sign] of SIGNS) {
          await w.change(scenes[name](), sign(w.frame()));
          await check(name);
          if (name === 'longTitles') {
            // Beside a long project name the work's own title still shows.
            const shares = await w.frame().getByTestId('work-row').locator('.title b').evaluateAll((l) => l.map((b) => b.getBoundingClientRect().width / b.closest('.title')!.getBoundingClientRect().width));
            expect(shares.length).toBeGreaterThan(0);
            expect(Math.max(...shares)).toBeLessThan(0.6);
          }
          await picture(w.page, `days-${name}-${size.name}`);
        }
      });
    });

    test(`a move is looked at, made and undone: ${size.name}`, async ({ browser, baseURL }) => {
      await open(browser, baseURL, size, scenes.busyLine(), async (w) => {
        await openDays(w);
        // Far down the line, where the top of the page is out of sight.
        const item = mover(w, 'b-dutch');
        await item.scrollIntoViewIfNeeded();
        await lookFirst(w, 'b-dutch', `move-menu-${size.name}`);

        const effect = w.frame().getByTestId('move-effect');
        await expect(effect).toContainText('from 5 to 1 in line');
        await expect(effect).toBeInViewport();
        await expect(effect).toContainText('4 later: 2 in orchard-api, 2 in tidepool');
        await expect(effect).toContainText('You can undo this afterwards');
        expect(await overflowing(w.frame())).toEqual([]);
        if (size.touch) expect(await tooSmall(w.frame())).toEqual([]);
        expect(await faults(w.page), 'the preview').toEqual([]);
        await picture(w.page, `move-preview-${size.name}`);
        expect(w.host.seen.filter((m) => m === 'plan:move')).toHaveLength(0);

        await w.press(w.frame().getByTestId('move-apply'));
        const bar = w.frame().getByTestId('move-undo-bar');
        await expect(bar).toContainText('Dutch text for the sign-in page is now 1 in line, it was 5');
        await expect(bar).toBeInViewport({ ratio: 0.99 });
        await expect.poll(() => queue(w)).toEqual(['b-dutch', 'b-load', 'b-digest', 'b-guide', 'b-tiles', 'b-storms', 'b-relay']);
        await w.frame().getByTestId('days-assumes').scrollIntoViewIfNeeded();
        await expect(bar).toBeInViewport({ ratio: 0.99 });
        await w.frame().locator('[data-item="b-passkeys"]').scrollIntoViewIfNeeded();
        await expect(bar).toBeInViewport({ ratio: 0.99 });
        expect(await overflowing(w.frame())).toEqual([]);
        if (size.touch) expect(await tooSmall(w.frame())).toEqual([]);
        await picture(w.page, `move-undo-${size.name}`);

        await w.press(w.frame().getByTestId('move-undo'));
        await expect(bar).toHaveCount(0);
        await expect.poll(() => queue(w)).toEqual(['b-load', 'b-digest', 'b-guide', 'b-tiles', 'b-dutch', 'b-storms', 'b-relay']);
      });
    });
  }

  for (const size of SIZES) {
    test(`what is ready and what is entered, with a plan and the form over it: ${size.name}`, async ({ browser, baseURL }) => {
      await open(browser, baseURL, size, scenes.readyWork(), async (w) => {
        const check = async (name: string, within: Locator) => {
          expect(await overflowing(within), `${name}: cut off or scrolls sideways`).toEqual([]);
          if (size.touch) expect(await tooSmall(within), `${name}: too small to touch`).toEqual([]);
        };
        await openDays(w);
        await expect(w.frame().getByTestId('work-ready').getByTestId('work-row')).toHaveCount(6);
        await expect(w.frame().getByTestId('work-entered').getByTestId('work-row')).toHaveCount(5);
        for (const scheme of ['dark', 'light'] as const) {
          await w.page.emulateMedia({ colorScheme: scheme });
          await check(`ready, ${scheme}`, w.frame());
          expect(await faults(w.page), scheme).toEqual([]);
          await picture(w.page, `work-${size.name}-${scheme}`);
        }
        await w.page.emulateMedia({ colorScheme: 'dark' });
        await w.frame().getByTestId('work-entered').scrollIntoViewIfNeeded();
        await picture(w.page, `work-entered-${size.name}`);
        await w.press(mover(w, 'e-colour'));
        await expect(w.frame().getByTestId('work-answer-form')).toBeVisible();
        await check('a plan with a question', w.frame());
        await picture(w.page, `work-detail-${size.name}`);
        await w.page.keyboard.press('Escape');
        await w.press(w.frame().getByTestId('days-add'));
        const form = w.page.getByTestId('add-work');
        await form.getByTestId('add-work-prompt').fill('Let people download their harvest as one file');
        await check('Add work', form);
        await picture(w.page, `work-add-${size.name}`);
      });
    });
  }

  for (const size of SIZES.filter((s) => s.touch)) {
    test(`a device that may not start agents sees the order and why it cannot change it: ${size.name}`, async ({ browser, baseURL }) => {
      await open(browser, baseURL, size, scenes.busyLine(), async (w) => {
        await openDays(w);
        const access = '/src/lib/stores/plan-access.svelte.ts';
        await w.page.evaluate(async (path) => { (await import(/* @vite-ignore */ path)).planAccess.ofDevice(false); }, access);
        const why = 'This device may not start agents, so it can\'t change the order.';
        await lookFirst(w, 'b-dutch');
        await expect(w.frame().getByTestId('move-elsewhere')).toContainText(why);
        await expect(w.frame().getByTestId('move-apply')).toHaveCount(0);
        expect(await overflowing(w.frame())).toEqual([]);
        expect(await tooSmall(w.frame())).toEqual([]);
        expect(await faults(w.page)).toEqual([]);
        await picture(w.page, `move-not-allowed-${size.name}`);
      });
    });
  }

  test('all the way through by keyboard', async ({ browser, baseURL }) => {
    await open(browser, baseURL, SIZES[0], scenes.busyLine(), async (w) => {
      const { page } = w;
      await openDays(w);
      const item = mover(w, 'b-guide');
      await expect(item).toBeVisible();
      for (let i = 0; i < 60 && !(await item.evaluate((e) => e === document.activeElement)); i++) await page.keyboard.press('Tab');
      await expect(item).toBeFocused();
      expect(await item.evaluate((e) => getComputedStyle(e).outlineStyle)).not.toBe('none');

      await page.keyboard.press('Alt+ArrowUp');
      await expect(w.frame().getByTestId('move-effect')).toContainText('from 3 to 1 in line');
      await expect(item).toBeFocused();
      // Escape lets the move go, and not the page.
      await page.keyboard.press('Escape');
      await expect(w.frame().getByTestId('move-effect')).toHaveCount(0);
      await expect(w.frame()).toBeVisible();
      await expect(item).toBeFocused();

      await page.keyboard.press('Alt+ArrowUp');
      await expect(w.frame().getByTestId('move-effect')).toContainText('from 3 to 1 in line');
      await expect(item).toBeFocused();
      await expect(w.frame().getByTestId('move-apply')).toHaveAttribute('aria-disabled', 'false');
      await page.keyboard.press('Enter');
      await expect(w.frame().getByTestId('move-undo-bar')).toBeVisible();
      await expect(w.frame().getByTestId('move-effect')).toHaveCount(0);
      await page.keyboard.press('Escape');
      await expect(w.frame()).toHaveCount(0);
    });
  });

  test('larger text: the page folds, and nothing is cut off', async ({ browser, baseURL }) => {
    await open(browser, baseURL, SIZES[0], scenes.busyLine(), async (w) => {
      await openDays(w);
      await lookFirst(w, 'b-dutch');
      await expect(w.frame().getByTestId('move-effect')).toContainText('from 5 to 1');
      expect(await overflowing(w.frame())).toEqual([]);
      await picture(w.page, 'days-large-text-desktop');
    }, { 'settings.font.uiSize': '24' });
  });
}
