// e2e: linux
/**
 * The tasks as a picture of what waits for what, on All projects and on one project: lines and groups, a change of state while it is
 * open, a finished task with its design beside its result, the keyboard, and the list that a narrow window has in its place.
 *
 * Needs only the frontend: the hosts answer with the scene `tasks` of plan-fixtures.ts. Pictures go into BEAGLE_E2E_UI_SWEEP_OUT.
 */
import { test, expect, type Locator } from '@playwright/test';
import { manyTasks } from '../../../src/BeagleTerm.Frontend/src/lib/components/plan/graph-fixtures';
import { host as answered, scenes } from '../../../src/BeagleTerm.Frontend/src/lib/components/plan/plan-fixtures';
import { faults, open, overflowing, picture, SIZES, tooSmall, type World } from '../fixtures/plan-world';

test.describe.configure({ timeout: 180_000 });

const DESKTOP = SIZES[0];
const box = (w: World, id: string) => w.frame().locator(`[data-testid="task-box"][data-task="${id}"]`);
const placeOf = async (l: Locator) => { const b = (await l.boundingBox())!; return [Math.round(b.x), Math.round(b.y)]; };
const groupsOf = (w: World) => w.frame().getByTestId('task-group').evaluateAll((l) => l.map((e) => (e as HTMLElement).dataset.group));
async function openOrchard(w: World) {
  await w.openPage();
  await w.press(w.frame().getByTestId('plan-project-name').filter({ hasText: 'orchard-api' }).first());
  await expect(w.frame().getByTestId('project-next')).toBeVisible({ timeout: 30_000 });
}

for (const size of SIZES) {
  test(`the tasks of all projects and of one fit and can be used: ${size.name}`, async ({ browser, baseURL }) => {
    await open(browser, baseURL, size, scenes.tasks(), async (w) => {
      const narrow = size.name === 'phone';
      const check = async (name: string) => {
        expect(await overflowing(w.frame()), `${name}: cut off or scrolls sideways`).toEqual([]);
        if (size.touch) expect(await tooSmall(w.frame()), `${name}: too small to touch`).toEqual([]);
      };
      const shown = narrow ? 'task-list' : 'task-picture';
      await w.openPage();
      await expect(w.frame().getByTestId(shown)).toBeVisible({ timeout: 30_000 });
      await expect(w.frame().getByTestId(narrow ? 'task-picture' : 'task-list')).toHaveCount(0);
      for (const scheme of ['dark', 'light'] as const) {
        await w.page.emulateMedia({ colorScheme: scheme });
        await check(`all, ${scheme}`);
        expect(await faults(w.page), `all, ${scheme}`).toEqual([]);
        await picture(w.page, `tasks-all-${size.name}-${scheme}`);
      }
      await openOrchard(w);
      await expect(w.frame().locator('[data-tab="now"]')).toHaveAttribute('aria-selected', 'true');
      await w.openTab('tasks');
      await expect(w.frame().getByTestId(shown)).toBeVisible();
      for (const scheme of ['dark', 'light'] as const) {
        await w.page.emulateMedia({ colorScheme: scheme });
        await check(`one, ${scheme}`);
        expect(await faults(w.page), `one, ${scheme}`).toEqual([]);
        await picture(w.page, `tasks-one-${size.name}-${scheme}`);
      }

      // A finished one: what was wanted beside what came of it.
      await w.press(w.frame().getByTestId('tasks-finished').first());
      await w.press(w.frame().locator('[data-task="b-done"]'));
      const detail = w.page.getByTestId('work-detail');
      await expect(detail.getByTestId('work-result')).toBeVisible();
      await expect(detail.getByRole('heading', { name: 'Design' })).toBeVisible();
      await expect(detail.getByRole('heading', { name: 'Result' })).toBeVisible();
      const [design, result] = [(await detail.getByRole('heading', { name: 'Design' }).boundingBox())!, (await detail.getByRole('heading', { name: 'Result' }).boundingBox())!];
      if (narrow) expect(result.y).toBeGreaterThan(design.y);
      else expect(result.x, 'beside each other').toBeGreaterThan(design.x + 100);
      await check('a finished task');
      expect(await faults(w.page), 'a finished task').toEqual([]);
      await picture(w.page, `task-finished-${size.name}`);
    });
  });
}

test('a change of state shows without a press, and no task moves', async ({ browser, baseURL }) => {
  await open(browser, baseURL, DESKTOP, scenes.tasks(), async (w) => {
    await openOrchard(w);
    await w.openTab('tasks');
    await expect(box(w, 'b-prices')).toHaveAttribute('data-state', 'ready');
    const ids = await w.frame().getByTestId('task-box').evaluateAll((l) => l.map((e) => (e as HTMLElement).dataset.task!));
    const before = await Promise.all(ids.map((id) => placeOf(box(w, id))));
    const next = scenes.tasks();
    const graph = next.graph![0].result!;
    const at = (id: string) => graph.tasks.find((t) => t.id === id)!;
    Object.assign(at('b-prices'), { state: 'running' });
    Object.assign(at('b-store'), { state: 'finished', solved: true, endedAt: graph.at });
    for (const wait of graph.waits) if (wait.from === 'b-store') wait.open = false;
    w.scene = next;
    // The window reads the tasks again by itself.
    await expect(box(w, 'b-prices')).toHaveAttribute('data-state', 'running', { timeout: 60_000 });
    await expect(box(w, 'b-store')).toHaveAttribute('data-state', 'finished');
    expect(await Promise.all(ids.map((id) => placeOf(box(w, id))))).toEqual(before);
  });
});

test('the lines tell the two kinds of waiting apart, and the tasks are grouped and found', async ({ browser, baseURL }) => {
  await open(browser, baseURL, DESKTOP, scenes.tasks(), async (w) => {
    await w.openPage();
    const line = (kind: string) => w.frame().locator(`[data-testid="task-line"][data-kind="${kind}"]`);
    await expect(line('files')).toHaveCount(1);
    expect(await line('files').evaluate((e) => getComputedStyle(e).strokeDasharray)).not.toBe('none');
    expect(await line('result').first().evaluate((e) => getComputedStyle(e).strokeDasharray)).toBe('none');
    await expect(w.frame().getByTestId('tasks-hold')).toContainText('One session store for every region');

    expect(await groupsOf(w)).toEqual(['orchard-api', 'tidepool']);
    const by = w.frame().getByTestId('task-group-by');
    await by.selectOption('machine');
    expect(await groupsOf(w)).toEqual(expect.arrayContaining(['cellar', 'laptop']));
    await by.selectOption('kind');
    expect(await groupsOf(w)).toEqual(expect.arrayContaining(['Fixes', 'Features']));
    await picture(w.page, 'tasks-by-kind');
    await w.frame().getByTestId('task-search').fill('prices');
    expect(Number(await box(w, 'b-prices').evaluate((e) => getComputedStyle(e).opacity))).toBe(1);
    expect(Number(await box(w, 'b-store').evaluate((e) => getComputedStyle(e).opacity))).toBeLessThan(0.5);
    await w.frame().getByTestId('task-search').fill('');

    // An arrow goes to the nearest box that way: in its project that is the one that waits for it.
    await by.selectOption('project');
    await box(w, 'b-store').focus();
    await w.page.keyboard.press('ArrowRight');
    await expect(box(w, 'b-passkeys')).toBeFocused();
    await w.page.keyboard.press('Enter');
    await expect(box(w, 'b-passkeys')).toHaveAttribute('aria-current', 'true');
  });
});

for (const n of [60, 300]) {
  test(`${n} tasks can be read, and come up quickly`, async ({ browser, baseURL }) => {
    await open(browser, baseURL, DESKTOP, { ...scenes.tasks(), graph: [answered(manyTasks(n, 8))] }, async (w) => {
      await w.openPage();
      await expect(w.frame().getByTestId('task-box').first()).toBeVisible({ timeout: 30_000 });
      await picture(w.page, `tasks-${n}`);
      const seen = await w.frame().getByTestId('task-box').evaluateAll((l) => {
        const at = l.map((e) => e.getBoundingClientRect());
        return { boxes: l.length, overlaps: at.flatMap((a, i) => at.slice(i + 1).filter((b) => a.left < b.right - 1 && b.left < a.right - 1 && a.top < b.bottom - 1 && b.top < a.bottom - 1)).length, smallest: Math.min(...l.map((e) => parseFloat(getComputedStyle(e).fontSize))) };
      });
      expect(seen.boxes).toBeGreaterThan(n / 2);
      expect(seen.overlaps).toBe(0);
      expect(seen.smallest).toBeGreaterThanOrEqual(10);
    });
  });
}
