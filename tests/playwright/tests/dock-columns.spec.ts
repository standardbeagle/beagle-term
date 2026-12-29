// e2e: linux
import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import { clearBackgroundWork, leaveOneShell, resetAppState, textarea, statusMenu } from '../fixtures/index';
import { dockOpen } from '../fixtures/dock';
import { fixedTerminals, routeFixedHost, type FixedHost } from '../fixtures/fixed-desktop';

/**
 * The dock's columns: a desktop's dock is a row of columns beside its tiles, each a preview
 * (the terminal's screen, scaled) or a compact (an icon with badges) column. The columns and which
 * terminal is in which are the desktop's, kept by its daemon — so both survive a reload.
 *
 * Moves are made both ways a user has: the card's ⋯ menu (keyboard and touch) and a drag.
 */

const dock = (page: Page) => page.locator('aside.dock-sidebar');
const columns = (page: Page) => dock(page).getByTestId('dock-column');
const column = (page: Page, n: number) => columns(page).nth(n);
const cardsIn = (page: Page, n: number) => column(page, n).getByTestId('dock-card');

/** Two processes on the active desktop, so the taskbar (where docking is reached) shows. */
async function addProcess(page: Page): Promise<void> {
  const folded = page.locator('[role="treeitem"][aria-selected="true"][aria-expanded="false"]');
  if (await folded.count()) {
    await folded.first().focus();
    await page.keyboard.press('ArrowRight');
  }
  const rows = page.locator('.children[data-active] [data-testid="process-row"]');
  const before = await rows.count();
  await statusMenu(page, 'new');
  const autocomplete = page.locator('.autocomplete-input');
  await expect(autocomplete).toBeVisible({ timeout: 5_000 });
  await autocomplete.fill('local');
  await page.locator('.autocomplete-item').first().click();
  await expect(rows).toHaveCount(Math.max(before + 1, 2), { timeout: 30_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
}

/** Docks the first process of the active desktop that is not docked yet; returns its id. */
async function dockOne(page: Page): Promise<string> {
  const before = new Set(await dock(page).getByTestId('dock-card')
    .evaluateAll((els) => els.map((e) => e.getAttribute('data-process-id'))).catch(() => [] as (string | null)[]));
  const rows = page.locator('.children[data-active] [data-testid="process-row"]');
  const menu = page.locator('.context-menu');
  for (let i = 0; i < await rows.count(); i++) {
    await rows.nth(i).click({ button: 'right' });
    await expect(menu).toBeVisible({ timeout: 3_000 });
    const item = menu.locator('.context-menu-item', { hasText: /Dock to/ });
    if (await item.count()) {
      await item.click();
      await expect(dock(page)).toBeVisible({ timeout: 5_000 });
      await expect.poll(async () => dock(page).getByTestId('dock-card').count()).toBe(before.size + 1);
      const now = await dock(page).getByTestId('dock-card').evaluateAll((els) => els.map((e) => e.getAttribute('data-process-id')));
      return now.find((id) => id && !before.has(id))!;
    }
    await page.keyboard.press('Escape');
    await expect(menu).toBeHidden({ timeout: 3_000 });
  }
  throw new Error('no undocked process on the active desktop');
}

/** Back to one preview column with nothing docked: the desktop's dock outlives a test. */
async function resetDock(page: Page): Promise<void> {
  if (!(await dock(page).isVisible().catch(() => false))) {
    if ((await dock(page).getByTestId('dock-card').count()) === 0 && (await columns(page).count()) <= 1) return;
    await statusMenu(page, 'dock');
  }
  for (let i = 0; i < 10 && (await dock(page).getByTestId('dock-card').count()) > 0; i++) {
    // A card's click undocks it, a preview's and an icon's alike.
    await dock(page).getByTestId('dock-card').first().click({ timeout: 5_000 });
  }
  await expect(dock(page).getByTestId('dock-card')).toHaveCount(0, { timeout: 5_000 });
  for (let i = 0; i < 6 && (await columns(page).count()) > 1; i++) {
    await column(page, 1).getByTestId('dock-column-menu').click({ timeout: 5_000 });
    await page.getByTestId('dock-column-remove').click({ timeout: 5_000 });
  }
}

test.describe('Dock columns', () => {
  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
    await resetDock(localPage);
  });

  // Bounded on its own: a cleanup that waits on a gone element must not fail the test it follows.
  test.afterEach(async ({ localPage }) => {
    await Promise.race([resetDock(localPage), new Promise((r) => setTimeout(r, 30_000))]).catch(() => {});
  });

  // The shells these tests add are the next spec's too: the worker page is shared.
  test.afterAll(async ({ localPage }) => {
    test.setTimeout(120_000);
    await leaveOneShell(localPage);
  });

  test('a card moves to a compact column by its menu and by a drag, and both stay across a reload', async ({ localPage: page }) => {
    test.setTimeout(210_000);

    await addProcess(page);
    await addProcess(page);
    await addProcess(page);
    const first = await dockOne(page);
    // One preview column to start: the default for every desktop.
    await expect(columns(page)).toHaveCount(1);
    await expect(column(page, 0)).toHaveAttribute('data-column-type', 'preview');
    await expect(cardsIn(page, 0)).toHaveCount(1);
    await expect(cardsIn(page, 0).first()).toHaveAttribute('data-view', 'preview');

    // The card's ⋯ menu: into a new compact column (the keyboard and touch way).
    await cardsIn(page, 0).first().getByTestId('dock-tile-menu').click();
    await page.getByTestId('dock-move-to-new-compact').click();
    await expect(columns(page)).toHaveCount(2);
    await expect(column(page, 1)).toHaveAttribute('data-column-type', 'compact');
    await expect(cardsIn(page, 1)).toHaveCount(1);
    await expect(cardsIn(page, 1).first()).toHaveAttribute('data-process-id', first);
    await expect(cardsIn(page, 1).first()).toHaveAttribute('data-view', 'compact');
    await expect(cardsIn(page, 0)).toHaveCount(0);

    // A second card, docked into the first column, dragged across to the compact one.
    const second = await dockOne(page);
    await expect(cardsIn(page, 0)).toHaveCount(1);
    const from = (await cardsIn(page, 0).first().boundingBox())!;
    const to = (await column(page, 1).boundingBox())!;
    await page.mouse.move(from.x + from.width / 2, from.y + 20);
    await page.mouse.down();
    await page.mouse.move(to.x + to.width / 2, to.y + to.height - 20, { steps: 12 });
    await page.mouse.up();
    await expect(cardsIn(page, 1)).toHaveCount(2, { timeout: 5_000 });
    await expect(cardsIn(page, 0)).toHaveCount(0);

    // Kept by the daemon: the columns, their types and who is where come back on a reload.
    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });
    await expect(columns(page)).toHaveCount(2, { timeout: 15_000 });
    await expect(column(page, 1)).toHaveAttribute('data-column-type', 'compact');
    await expect(cardsIn(page, 1)).toHaveCount(2, { timeout: 15_000 });
    const ids = await cardsIn(page, 1).evaluateAll((els) => els.map((e) => e.getAttribute('data-process-id')));
    expect(ids.sort()).toEqual([first, second].sort());
    // For review: the window with a preview column and a compact one.
    await page.screenshot({ path: test.info().outputPath('dock-columns-window.png') });

    // A column's type changes in place: its cards become previews.
    await column(page, 1).getByTestId('dock-column-menu').click();
    await page.getByTestId('dock-column-type-preview').click();
    await expect(column(page, 1)).toHaveAttribute('data-column-type', 'preview');
    await expect(cardsIn(page, 1).first()).toHaveAttribute('data-view', 'preview');
    await page.screenshot({ path: test.info().outputPath('dock-columns-two-previews.png') });
  });

  test('the buttons over an icon-wide column stand clear of its edges, at its narrowest too', async ({ localPage: page }) => {
    test.setTimeout(150_000);
    await addProcess(page);
    await dockOne(page);
    await clearBackgroundWork(page);
    await dock(page).getByTestId('dock-view-menu').click();
    await page.getByTestId('dock-column-type-compact').click();
    await expect(column(page, 0)).toHaveAttribute('data-column-type', 'compact');
    const gaps = () => dock(page).getByTestId('dock-bar').evaluate((bar) => {
      const edge = bar.getBoundingClientRect();
      const boxes = [...bar.querySelectorAll('button')].map((b) => b.getBoundingClientRect());
      return { buttons: boxes.length, left: boxes[0].left - edge.left, right: edge.right - boxes.at(-1)!.right,
        between: Math.min(...boxes.slice(1).map((b, i) => b.left - boxes[i].right)) };
    });
    const clear = async () => {
      const g = await gaps();
      expect(g.buttons).toBe(3);
      expect(Math.min(g.left, g.right), JSON.stringify(g)).toBeGreaterThanOrEqual(4);
      expect(g.between, JSON.stringify(g)).toBeGreaterThanOrEqual(0);
      await expect(dock(page).getByTestId('dock-bar'), 'nothing but the buttons in the room they need').toHaveText(/^\W*$/);
    };
    await clear();
    const handle = (await column(page, 0).getByTestId('dock-column-resize').boundingBox())!;
    await page.mouse.move(handle.x + handle.width / 2, handle.y + 200);
    await page.mouse.down();
    await page.mouse.move(handle.x + 200, handle.y + 200, { steps: 5 });
    await page.mouse.up();
    await expect.poll(async () => Math.round((await column(page, 0).boundingBox())!.width)).toBe(76);
    await clear();
    await column(page, 0).getByTestId('dock-column-resize').dblclick();
    await dock(page).getByTestId('dock-view-menu').click();
    await page.getByTestId('dock-column-type-preview').click();
  });

  test('background work has no column of its own to pay for: an icon while it runs, hidden and shown like the rest', async ({ localPage: page }) => {
    test.setTimeout(150_000);
    await addProcess(page);
    await dockOne(page);
    await clearBackgroundWork(page);
    const widths = async () => ({
      dock: Math.round((await dock(page).boundingBox())!.width),
      content: await page.locator('.desktop-content:not(.hidden)').first().evaluate((el) => Math.round(el.getBoundingClientRect().width))
    });
    const empty = await widths();
    const column0 = await column(page, 0).evaluate((el) => el.getBoundingClientRect().width);
    // The dock is its one column and its own edge, nothing else; and one column has one bar.
    expect(empty.dock - Math.round(column0)).toBeLessThanOrEqual(1);
    await expect(column(page, 0).locator('.dock-column-head')).toHaveCount(0);

    // A job is an icon, and this desktop has no icon column: one is drawn while there is something in it.
    await textarea(page).fill('Start-Job { Start-Sleep 120 } | Out-Null');
    await textarea(page).press('Enter');
    const icons = dock(page).locator('[data-work-column]');
    await expect(icons.getByTestId('dock-work-item')).toHaveCount(1, { timeout: 15_000 });
    const iconsW = await icons.evaluate((el) => Math.round(el.getBoundingClientRect().width));
    const busy = { dock: empty.dock + iconsW, content: empty.content - iconsW };
    await expect.poll(widths).toEqual(busy);
    await page.screenshot({ path: test.info().outputPath('dock-background-icon.png') });

    // Hidden like a docked column: 0 px, counted in the same line, one click back.
    await dock(page).getByTestId('dock-view-menu').click();
    await page.getByTestId('dock-menu-work').click();
    await expect.poll(widths).toEqual(empty);
    const hidden = page.getByTestId('status-dock-hidden');
    await expect(hidden).toHaveText('1 hidden in the dock');
    await hidden.click();
    await expect.poll(widths).toEqual(busy);
    await expect(hidden).toHaveCount(0);

    await textarea(page).fill('Get-Job | Remove-Job -Force');
    await textarea(page).press('Enter');
    await expect(icons).toHaveCount(0, { timeout: 30_000 });
    await expect.poll(widths).toEqual(empty);
  });
});

/** What one icon did while it was watched: every box it had (its top left out, since icons above it may leave), and how often it was moving. */
interface Watched { boxes: string[]; moving: number; scaled: number }

/** Looks at every icon of the compact column on each frame, until `stopWatching`. */
const watchIcons = (page: Page) => page.evaluate(() => {
  const seen: Record<string, { boxes: string[]; moving: number; scaled: number }> = {};
  const w = window as unknown as { __icons: typeof seen; __stop: boolean };
  w.__icons = seen;
  w.__stop = false;
  const look = () => {
    for (const el of document.querySelectorAll<HTMLElement>('.dock-column[data-column-type="compact"] .sortable-item')) {
      const s = (seen[el.dataset.sortableId!] ??= { boxes: [], moving: 0, scaled: 0 });
      const box = `${el.offsetLeft} ${el.offsetWidth}x${el.offsetHeight}`;
      if (!s.boxes.includes(box)) s.boxes.push(box);
      if (el.getAnimations().length) s.moving++;
      const m = new DOMMatrix(getComputedStyle(el).transform);
      if (Math.abs(m.a - 1) > 0.001 || Math.abs(m.d - 1) > 0.001) s.scaled++;
    }
    if (!w.__stop) requestAnimationFrame(look);
  };
  look();
});
const stopWatching = (page: Page) => page.evaluate(() => {
  const w = window as unknown as { __icons: Record<string, unknown>; __stop: boolean };
  w.__stop = true;
  return w.__icons;
}) as Promise<Record<string, Watched>>;

test.describe('The Icons column holds still', () => {
  test.describe.configure({ timeout: 90_000 });

  // The page's socket is answered from fixtures/fixed-desktop.ts: what each terminal says, and when, is the test's.
  test('a name that goes, a state that changes and a scrollbar move no icon, nor does one that needs you; one the user moves slides, unstretched', async ({ playwright, baseURL }) => {
    // Playwright hides scrollbars, and one that takes room is half of what is looked at here.
    const browser = await playwright.chromium.launch({ ignoreDefaultArgs: ['--hide-scrollbars'] });
    const context = await browser.newContext({ baseURL, viewport: { width: 1500, height: 1600 } });
    const page = await context.newPage();
    const host: FixedHost = { terminals: fixedTerminals(Date.now()), seen: [], prefs: { 'sidebar.introSeen': 'true', 'dock.view': 'icons' } };
    await routeFixedHost(page, host);
    await page.goto('/');
    const icons = dock(page).locator('.dock-column[data-column-type="compact"]').getByTestId('dock-card');
    await expect(icons).toHaveCount(host.terminals.length, { timeout: 30_000 });
    const about = icons.and(page.locator('[data-process-id="t-cdsp"]')).getByTestId('dock-icon-about');
    await expect(about).toHaveText('WP hosting: rebuild');
    const say = (id: string, over: Record<string, unknown>) =>
      host.push!('process:activity', { processId: id, ...host.terminals.find((t) => t.id === id)!.activity, ...over });
    // What moved while the page was still being filled is not what this looks at.
    await page.waitForTimeout(1000);

    await watchIcons(page);
    // Named as its project, it has nothing to say under it.
    await say('t-cdsp', { name: 'proj-manage' });
    await expect(about).toHaveCount(0);
    await say('t-cdsp', {});
    await expect(about).toHaveCount(1);
    // What a terminal's new size sets off: its program draws again, and is at work for a moment.
    for (const state of ['working', 'idle', 'working', 'idle']) {
      await say('t-idle', { state });
      await page.waitForTimeout(100);
    }
    // Less room, for the terminals and the column: it scrolls now.
    await page.setViewportSize({ width: 1300, height: 700 });
    const body = dock(page).locator('.dock-column[data-column-type="compact"] .dock-column-body');
    await expect.poll(() => body.evaluate((el) => el.scrollHeight > el.clientHeight)).toBe(true);
    expect(await body.evaluate((el) => (el as HTMLElement).offsetWidth - el.clientWidth), 'the scrollbar takes room').toBeGreaterThan(0);
    await page.waitForTimeout(400);
    const still = await stopWatching(page);
    expect(Object.keys(still)).toHaveLength(host.terminals.length);
    expect(Object.entries(still).filter(([, s]) => s.moving > 0 || s.boxes.length > 1)).toEqual([]);

    // One that needs the user is marked where it stands: it moves nothing (list-order.ts).
    const order = () => icons.evaluateAll((els) => els.map((e) => (e as HTMLElement).dataset.processId!));
    const before = await order();
    const idle = icons.and(page.locator('[data-process-id="t-idle"]'));
    await watchIcons(page);
    await say('t-idle', { state: 'needs-input' });
    await expect(idle).toHaveAttribute('data-status', 'needs-input');
    await page.waitForTimeout(400);
    const asked = await stopWatching(page);
    expect(await order(), 'asking moved an icon').toEqual(before);
    expect(Object.entries(asked).filter(([, s]) => s.moving > 0 || s.boxes.length > 1)).toEqual([]);

    // An order the user changes is shown: the icon slides to its new place, at its own size.
    const at = before.indexOf('t-idle');
    const moved = [...before.slice(0, at - 1), 't-idle', before[at - 1], ...before.slice(at + 1)];
    await watchIcons(page);
    await dockOpen(idle).focus();
    await page.keyboard.press('Alt+ArrowUp');
    await expect.poll(order).toEqual(moved);
    await page.waitForTimeout(400);
    const slid = await stopWatching(page);
    expect(slid['t-idle'].moving).toBeGreaterThan(0);
    expect(Object.entries(slid).filter(([, s]) => s.scaled > 0 || s.boxes.length > 1)).toEqual([]);
    await browser.close();
  });
});
