// e2e: linux
/**
 * What the user works towards, on the planning pages: the pieces of work under their goals on All projects and on one
 * project, a piece's goal in its detail, and the goal itself. On a desktop, a tablet and a phone, light and dark: what is cut
 * off, what is too small to touch, what axe finds, the way through it by keyboard, and what a paired phone may only read.
 *
 * Needs only the frontend: the hosts' answers are the invented worlds of goal-fixtures.ts. Pictures go into
 * BEAGLE_E2E_UI_SWEEP_OUT. The same against the real session server: projects-goals-real.spec.ts.
 */
import { test, expect, type Locator } from '@playwright/test';
import { withGoals, withoutGoals } from '../../../src/BeagleTerm.Frontend/src/lib/components/plan/goal-fixtures';
import { faults, open, overflowing, picture, SIZES, tooSmall, type World } from '../fixtures/plan-world';

test.describe.configure({ timeout: 180_000 });
const BY_GOAL = { 'plan.groupBy': 'goal' };

const checkOf = (w: World) => async (name: string) => {
  expect(await overflowing(w.frame()), `${name}: cut off or scrolls sideways`).toEqual([]);
  if (w.size.touch) expect(await tooSmall(w.frame()), `${name}: too small to touch`).toEqual([]);
};
const goalNamed = (w: World, name: string) => w.frame().getByTestId('goal-head').getByRole('button', { name, exact: true });

for (const size of SIZES) {
  test(`goals fit and can be used: ${size.name}`, async ({ browser, baseURL }) => {
    await open(browser, baseURL, size, withGoals(), async (w) => {
      const check = checkOf(w);
      const detail = w.page.getByTestId('plan-detail');
      const close = () => w.press(w.page.getByRole('button', { name: 'Close the detail' }));
      await w.page.emulateMedia({ colorScheme: 'dark' });
      await w.openPage();
      await expect(w.frame().getByTestId('goal-group').first()).toBeVisible({ timeout: 30_000 });
      for (const scheme of ['dark', 'light'] as const) {
        await w.page.emulateMedia({ colorScheme: scheme });
        await check(`by goal, ${scheme}`);
        expect(await faults(w.page), `by goal, ${scheme}`).toEqual([]);
        await w.frame().getByTestId('goal-group').first().scrollIntoViewIfNeeded();
        await picture(w.page, `goals-${size.name}-${scheme}`);

        await w.press(goalNamed(w, 'Sign-in without passwords'));
        await expect(detail.getByTestId('goal-replaced')).toBeVisible();
        await check(`a goal, ${scheme}`);
        expect(await faults(w.page), `a goal, ${scheme}`).toEqual([]);
        await picture(w.page, `goal-${size.name}-${scheme}`);

        await w.press(detail.getByTestId('goal-pieces').getByRole('button', { name: /Move sign-in to passkeys/ }));
        await w.press(detail.getByTestId('piece-goal-change'));
        await expect(detail.getByTestId('goal-option')).toHaveCount(3);
        await check(`choosing, ${scheme}`);
        expect(await faults(w.page), `choosing, ${scheme}`).toEqual([]);
        await picture(w.page, `goal-choice-${size.name}-${scheme}`);
        await close();
      }

      // A new one, with what it takes to say its day.
      await w.press(w.frame().getByTestId('goals-set'));
      await detail.getByTestId('goal-name').fill('Autumn conference');
      await detail.getByTestId('goal-day').fill('2026-10-01');
      await expect(detail.getByTestId('goal-form')).toContainText('Oct 1');
      await check('a new goal');
      if (size.touch) for (const field of ['goal-name', 'goal-day']) expect((await detail.getByTestId(field).boundingBox())!.height).toBeGreaterThanOrEqual(43.5);
      await picture(w.page, `goal-new-${size.name}`);
      await w.press(detail.getByTestId('goal-save'));
      await expect(detail.getByTestId('goal-day-text')).toContainText('Oct 1');

      await w.press(detail.getByTestId('goal-delete'));
      await expect(detail).toHaveCount(0);
      const undo = w.frame().getByTestId('goal-undo');
      await expect(undo).toBeInViewport();
      await check('with a way back');
      await picture(w.page, `goal-undo-${size.name}`);
      await w.press(undo);
      await expect(goalNamed(w, 'Autumn conference')).toBeVisible();

      // One project has its own pieces under the same goals.
      await w.press(w.frame().getByRole('button', { name: 'Pieces', exact: true }));
      await w.press(w.frame().getByTestId('plan-project-name').filter({ hasText: 'orchard-api' }).first());
      await expect(w.frame().getByTestId('project-next')).toBeVisible({ timeout: 30_000 });
      await w.openTab('pieces');
      await expect(w.frame().getByTestId('goal-none')).toBeVisible({ timeout: 30_000 });
      await check('one project');
      expect(await faults(w.page), 'one project').toEqual([]);
      await w.frame().getByTestId('goal-head').first().scrollIntoViewIfNeeded();
      await picture(w.page, `project-goals-${size.name}`);
    }, BY_GOAL);
  });

  test(`before the first goal: ${size.name}`, async ({ browser, baseURL }) => {
    await open(browser, baseURL, size, withoutGoals(), async (w) => {
      await w.openPage();
      await expect(w.frame().getByTestId('goals-empty')).toBeVisible({ timeout: 30_000 });
      await checkOf(w)('no goals');
      expect(await faults(w.page)).toEqual([]);
      await w.frame().getByTestId('goals-empty').scrollIntoViewIfNeeded();
      await picture(w.page, `goals-none-${size.name}`);
    }, BY_GOAL);
  });
}

test('a piece gets its goal by keyboard alone', async ({ browser, baseURL }) => {
  await open(browser, baseURL, SIZES[0], withGoals(), async (w) => {
    const { page } = w;
    const detail = page.getByTestId('plan-detail');
    const tabTo = async (to: Locator) => {
      for (let i = 0; i < 80 && !(await to.evaluate((e) => e === document.activeElement)); i++) await page.keyboard.press('Tab');
      await expect(to).toBeFocused();
    };
    await w.openPage();
    const row = w.frame().getByTestId('plan-piece').filter({ hasText: 'Faster first sign-in' });
    await tabTo(row);
    await page.keyboard.press('Enter');
    await tabTo(detail.getByTestId('piece-goal-change'));
    await page.keyboard.press('Enter');
    await expect(detail.getByTestId('goal-find')).toBeFocused();
    // Escape puts the list away, not the detail under it.
    await page.keyboard.press('Escape');
    await expect(detail.getByTestId('goal-choice')).toHaveCount(0);
    await expect(detail.getByTestId('piece-goal-change')).toBeFocused();
    await page.keyboard.press('Enter');
    await page.keyboard.press('ArrowDown');
    await page.keyboard.press('ArrowDown');
    await page.keyboard.press('Enter');
    await expect(detail.getByTestId('piece-goal-name')).toHaveText('Sign-in without passwords');
    await expect(detail.locator(':focus')).toHaveCount(1);
    await tabTo(detail.getByTestId('piece-goal-off'));
    await page.keyboard.press('Enter');
    await expect(detail.getByTestId('piece-goal')).toContainText('No goal set');
    await expect(detail.getByTestId('piece-goal-change')).toBeFocused();
  });
});

test('a paired phone reads the goals, and says why it cannot change them', async ({ browser, baseURL }) => {
  await open(browser, baseURL, SIZES[2], withGoals(), async (w) => {
    await expect(w.page.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 60_000 });
    await w.page.getByTestId('mobile-tab-projects').tap();
    await w.frame().getByRole('button', { name: 'Goals', exact: true }).tap();
    await expect(w.frame().getByTestId('goal-group').first()).toBeVisible({ timeout: 30_000 });
    await expect(w.frame().getByTestId('goals-set')).toHaveCount(0);
    for (const scheme of ['dark', 'light'] as const) {
      await w.page.emulateMedia({ colorScheme: scheme });
      await checkOf(w)(`by goal, ${scheme}`);
      expect(await faults(w.page), scheme).toEqual([]);
      await picture(w.page, `phone-goals-${scheme}`);
    }
    await goalNamed(w, 'Sign-in without passwords').tap();
    const detail = w.page.getByTestId('plan-detail');
    await expect(detail.getByTestId('goal-day-text')).toBeVisible();
    await expect(detail.getByTestId('goal-delete')).toHaveCount(0);
    await checkOf(w)('a goal');
    await picture(w.page, 'phone-goal');
  }, {}, '/m/?scopes=agents');
});
