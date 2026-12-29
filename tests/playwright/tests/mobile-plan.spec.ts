// e2e: linux
/**
 * The planning pages on the phone: the same pages over the phone's lists, with the ways between them at the bottom. The hosts'
 * answers are the invented scenes of plan-fixtures.ts. Pictures go into BEAGLE_E2E_UI_SWEEP_OUT; BEAGLE_PLAN_SCENE_FILE names a
 * JSON file with one `PlanScene` to draw in place of the invented ones, and such pictures stay out of the repo.
 */
import { readFileSync } from 'node:fs';
import { test, expect } from '@playwright/test';
import { scenes, type PlanScene } from '../../../src/BeagleTerm.Frontend/src/lib/components/plan/plan-fixtures';
import { faults, open, overflowing, picture, SCENE_FILE, SIZES, tooSmall, type World } from '../fixtures/plan-world';

test.describe.configure({ timeout: 180_000 });
const PHONE = SIZES[2];
const tab = (w: World, name: string) => w.page.getByTestId('mobile-plan-tabs').getByRole('button', { name, exact: true });
async function openPages(w: World) {
  await expect(w.page.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 60_000 });
  await w.page.getByTestId('mobile-tab-projects').tap();
  await expect(w.frame()).toBeVisible({ timeout: 60_000 });
}
const scene = () => (SCENE_FILE ? JSON.parse(readFileSync(SCENE_FILE, 'utf8')) as PlanScene : scenes.readyWork());

test('pictures of each page, light and dark', async ({ browser, baseURL }) => {
  await open(browser, baseURL, PHONE, scene(), async (w) => {
    await openPages(w);
    for (const scheme of ['dark', 'light'] as const) {
      await w.page.emulateMedia({ colorScheme: scheme });
      for (const [name, file] of [['All projects', 'all'], ['One project', 'one'], ['Next days', 'days']] as const) {
        await tab(w, name).tap();
        await expect(tab(w, name)).toHaveAttribute('aria-current', 'page');
        await expect(w.frame().getByRole('heading').first()).toBeVisible({ timeout: 30_000 });
        if (!SCENE_FILE) {
          expect(await overflowing(w.frame()), `${name}, ${scheme}: cut off or scrolls sideways`).toEqual([]);
          expect(await tooSmall(w.page.getByTestId('mobile-plan')), `${name}, ${scheme}: too small to touch`).toEqual([]);
          expect(await faults(w.page), `${name}, ${scheme}`).toEqual([]);
        }
        await picture(w.page, `phone-${file}-${scheme}`);
      }
    }
  }, {}, '/m/?scopes=agents');
});

if (!SCENE_FILE) {
  test('work is read, started, moved and added; X goes back to the lists', async ({ browser, baseURL }) => {
    await open(browser, baseURL, PHONE, scenes.readyWork(), async (w) => {
      w.host.sent = [];
      w.host.refuse = { 'backlog:hold': 'It has begun' };
      await openPages(w);
      await tab(w, 'Next days').tap();
      await expect(w.frame().getByTestId('work-ready').getByTestId('work-row')).toHaveCount(6);
      // Pausing, retrying and removing are the computer's.
      await expect(w.frame().getByTestId('work-pause-host')).toHaveCount(0);

      // Where it comes from is the first of the page, and leaves the height to the work once it is scrolled.
      const from = w.frame().getByRole('list', { name: 'Where this comes from' });
      await expect(from).toBeInViewport();
      await w.frame().getByTestId('work-entered').scrollIntoViewIfNeeded();
      await expect(from).not.toBeInViewport();

      const row = w.frame().locator('[data-item="b-guide"]');
      await row.getByTestId('work-more').tap();
      await picture(w.page, 'phone-menu');
      await w.page.getByTestId('move-earlier').tap();
      await expect(w.frame().getByTestId('move-effect')).toContainText('from 3 to 1 in line');
      await expect(w.frame().getByTestId('move-apply')).toBeInViewport();
      await picture(w.page, 'phone-move');
      await w.frame().getByTestId('move-cancel').tap();

      // The detail lies over the whole page here: a move chosen in it must show what it does, and a refusal must be seen in it.
      await row.locator('[data-work-key]').tap();
      await w.frame().getByTestId('detail-move-earlier').tap();
      await expect(w.frame().getByTestId('work-detail')).toHaveCount(0);
      await expect(w.frame().getByTestId('move-apply')).toBeInViewport();
      await w.frame().getByTestId('move-cancel').tap();
      await row.locator('[data-work-key]').tap();
      await w.frame().getByRole('button', { name: 'Back to entered' }).tap();
      await expect.poll(() => w.host.sent!.some((m) => m.type === 'backlog:hold')).toBe(true);
      await expect(w.frame().getByTestId('work-refused')).toHaveCount(1);
      await expect(w.frame().getByTestId('work-detail').getByTestId('work-refused')).toBeInViewport();
      await expect(w.frame().getByTestId('work-refused')).toContainText('It has begun');
      expect(await tooSmall(w.frame().getByTestId('work-detail'))).toEqual([]);
      await w.frame().getByRole('button', { name: 'Close the detail' }).tap();

      await row.getByTestId('work-more').tap();
      await w.page.getByTestId('menu-start').tap();
      await expect.poll(() => w.host.sent!.find((m) => m.type === 'backlog:start')?.payload.id).toBe('b-guide');
      await expect(w.frame().getByTestId('work-refused')).toHaveCount(0);

      await w.frame().locator('[data-item="e-colour"] [data-work-key]').tap();
      await expect(w.frame().getByTestId('work-question')).toBeVisible();
      expect(await overflowing(w.frame())).toEqual([]);
      await picture(w.page, 'phone-detail');
      await tab(w, 'All projects').tap();
      await tab(w, 'Next days').tap();

      await w.frame().getByTestId('days-add').tap();
      const form = w.page.getByTestId('add-work');
      await form.getByTestId('add-work-prompt').fill('Let people download their harvest as one file');
      expect(await tooSmall(form)).toEqual([]);
      await picture(w.page, 'phone-add');
      await form.getByRole('button', { name: 'Cancel' }).tap();
      await expect(form).toHaveCount(0);

      await w.frame().getByRole('button', { name: /^Close/ }).first().tap();
      await expect(w.page.getByTestId('mobile-plan')).toHaveCount(0);
      await expect(w.page.getByTestId('mobile-dock')).toBeVisible();
    }, {}, '/m/?scopes=agents');
  });

  test('a plan\'s question opens in the inbox, where every question is answered', async ({ browser, baseURL }) => {
    await open(browser, baseURL, PHONE, scenes.readyWork(), async (w) => {
      await openPages(w);
      await tab(w, 'Next days').tap();
      await w.frame().locator('[data-item="e-colour"]').getByTestId('work-answer').tap();
      await expect(w.page.getByTestId('mobile-plan')).toHaveCount(0);
      const card = w.page.getByTestId('mobile-round');
      await expect(card).toBeInViewport();
      await expect(card.getByTestId('post-round-option')).toHaveCount(2);
      expect(await tooSmall(card)).toEqual([]);
      await picture(w.page, 'phone-plan-question');
    }, {}, '/m/?scopes=respond');
  });

  test('a phone that may not start agents sees the order, and why it can change nothing', async ({ browser, baseURL }) => {
    await open(browser, baseURL, PHONE, scenes.readyWork(), async (w) => {
      await openPages(w);
      await tab(w, 'Next days').tap();
      await expect(w.frame().getByTestId('work-may-not')).toContainText('may not start agents');
      await expect(w.frame().getByTestId('days-add')).toHaveCount(0);
      const row = w.frame().locator('[data-item="b-guide"]');
      await row.getByTestId('work-more').tap();
      await expect(w.page.getByTestId('menu-start')).toHaveCount(0);
      await w.page.getByTestId('move-earlier').tap();
      await expect(w.frame().getByTestId('move-elsewhere')).toContainText('may not start agents');
      await expect(w.frame().getByTestId('move-apply')).toHaveCount(0);
    }, {}, '/m/');
  });
}
