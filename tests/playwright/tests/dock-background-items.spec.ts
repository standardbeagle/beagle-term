// e2e: linux
/**
 * Background work in the dock: a monitor, a linter, a dev server, a script and a job, beside two agents. Each is an item
 * among the docked terminals, with the mark of its kind, as a miniature or an icon.
 *
 * Needs only the frontend, like dock-list.spec.ts: the page's socket is answered from fixtures/fixed-desktop.ts, which
 * also says what kind of work each is (the session server's own rule is tested in WorkKindRuleTests).
 * Pictures go to `test-results/dock-list-shots/` at the repository root. The tests that only take pictures run when
 * BEAGLE_DOCK_LIST_SHOTS names a folder for them.
 */
import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { AxeBuilder } from '@axe-core/playwright';
import { test, expect, type Browser, type Page } from '@playwright/test';
import { sidebar, workItems, workMenu } from '../fixtures';
import { FAILED_RUN, fixedBackground, fixedTerminals, fixedTestRun, routeFixedHost, type FixedHost } from '../fixtures/fixed-desktop';
import { dockOpen } from '../fixtures/dock';

const SHOTS = process.env.BEAGLE_DOCK_LIST_SHOTS || resolve(__dirname, '../../../test-results/dock-list-shots');

// The first page load on a cold dev server takes most of the default 30 s, which is also what open() waits for its rows.
test.describe.configure({ timeout: 90_000 });

interface Opened { page: Page; host: FixedHost; close: () => Promise<void> }

async function open(browser: Browser, baseURL: string | undefined, over: {
  colorScheme?: 'dark' | 'light'; width?: number; height?: number; testRun?: 'running' | 'failed'; prefs?: Record<string, string>;
} = {}): Promise<Opened> {
  const context = await browser.newContext({ baseURL, colorScheme: over.colorScheme ?? 'dark', deviceScaleFactor: 2,
    viewport: { width: over.width ?? 1500, height: over.height ?? 1000 } });
  const page = await context.newPage();
  const now = Date.now();
  const background = fixedBackground(now);
  if (over.testRun) background.commands!.push(fixedTestRun(now, over.testRun === 'failed'));
  const host: FixedHost = { terminals: fixedTerminals(now).slice(0, 2), background, seen: [], sent: [],
    prefs: { 'sidebar.width': '264', 'sidebar.introSeen': 'true', 'dock.view': 'both', ...over.prefs } };
  await routeFixedHost(page, host);
  await page.goto('/');
  await expect(workItems(page)).toHaveCount(over.testRun ? 6 : 5, { timeout: 30_000 });
  return { page, host, close: () => context.close() };
}

/** The column that holds the test run, and what is in it from the top: the docked terminals, then work by when it started. */
const runColumn = (page: Page) => sidebar(page).locator('.dock-column', { has: page.locator('[data-process-id="command:b-test"]') });
const columnOrder = (page: Page) => runColumn(page).locator('.dock-card').evaluateAll((els) => els.map((e) => (e as HTMLElement).dataset.processId));
const STORED_ORDER = ['t-ask', 't-work', 'terminal:u-htop', 'command:b-lint', 'command:b-script', 'command:b-test'];

const item = (page: Page, id: string) => workItems(page).and(page.locator(`[data-process-id="${id}"]`));

/** Anything drawn past the dock's edge, and any state that is cut: it is the shortest thing there and the one a glance is for. */
const overflowing = (page: Page): Promise<string[]> => page.evaluate(() => {
  const out: string[] = [];
  const box = document.querySelector('aside.dock-sidebar')!.getBoundingClientRect();
  for (const el of document.querySelectorAll<HTMLElement>('[data-testid="dock-work-item"], [data-testid="dock-work-item"] *')) {
    const r = el.getBoundingClientRect();
    if (r.width === 0 || el.closest('.screen, pre')) continue;
    if (r.left < box.left - 1 || r.right > box.right + 1) out.push(`${el.className}: "${el.textContent?.trim()}" is past the edge`);
    if (el.dataset.testid === 'dock-work-state' && el.scrollWidth > el.clientWidth + 1) out.push(`"${el.textContent}" is cut`);
  }
  return out;
});

for (const colorScheme of ['dark', 'light'] as const) {
  for (const view of ['both', 'icons', 'minis'] as const) {
    test(`pictures: ${view}, ${colorScheme}`, async ({ browser, baseURL }) => {
      test.skip(!process.env.BEAGLE_DOCK_LIST_SHOTS, 'Checks nothing: it only takes pictures, for BEAGLE_DOCK_LIST_SHOTS.');
      mkdirSync(SHOTS, { recursive: true });
      const { page, close } = await open(browser, baseURL, { colorScheme, prefs: { 'dock.view': view } });
      await page.waitForTimeout(3000);
      await page.screenshot({ path: join(SHOTS, `window-${view}-${colorScheme}.png`) });
      await sidebar(page).screenshot({ path: join(SHOTS, `dock-${view}-${colorScheme}.png`) });
      await close();
    });
  }

  test(`a narrow window, ${colorScheme}: nothing is cut or past the edge`, async ({ browser, baseURL }) => {
    mkdirSync(SHOTS, { recursive: true });
    const { page, close } = await open(browser, baseURL, { colorScheme, width: 860, height: 720 });
    await page.waitForTimeout(3000);
    await page.screenshot({ path: join(SHOTS, `window-narrow-${colorScheme}.png`) });
    expect(await overflowing(page)).toEqual([]);
    await close();
  });

  test(`a test run that failed, ${colorScheme}: in its own place, in words, not red`, async ({ browser, baseURL }) => {
    mkdirSync(SHOTS, { recursive: true });
    const { page, close } = await open(browser, baseURL, { colorScheme, testRun: 'failed' });
    // A failure moves nothing (list-order.ts): it is marked where it stands, and counted with its column.
    await expect.poll(() => columnOrder(page)).toEqual(STORED_ORDER);
    await expect(runColumn(page).locator('.dock-count')).toHaveText(String(STORED_ORDER.length));
    const failed = item(page, 'command:b-test');
    await expect(failed.getByTestId('dock-work-state')).toHaveText('2 failed');
    await expect(failed).not.toHaveClass(/\balarm\b/);
    expect(await overflowing(page)).toEqual([]);
    await page.screenshot({ path: join(SHOTS, `window-failed-${colorScheme}.png`) });
    await close();
  });
}

test('each is what it is, project first, a miniature where there is something to watch', async ({ browser, baseURL }) => {
  const { page, close } = await open(browser, baseURL);
  const expected = {
    'terminal:u-htop': ['monitor', 'mini'], 'command:b-lint': ['lint', 'mini'], 'command:b-script': ['script', 'mini'],
    'command:b-dev': ['server', 'icon'], 'job:j-backup': ['job', 'icon']
  };
  for (const [id, [kind, view]] of Object.entries(expected)) {
    await expect(item(page, id)).toHaveAttribute('data-kind', kind);
    await expect(item(page, id)).toHaveAttribute('data-view', view);
  }
  await expect(item(page, 'terminal:u-htop').getByTestId('dock-work-lead')).toHaveText('storefront');
  await expect(item(page, 'terminal:u-htop').getByTestId('dock-work-about')).toHaveText('htop');
  // The end of what it wrote, where it is a miniature.
  await expect(item(page, 'command:b-lint').getByTestId('dock-preview')).toContainText('Watching for changes...');
  // Lines too long for it end in an ellipsis, not mid-letter; each keeps its height.
  const lines = await item(page, 'command:b-lint').getByTestId('dock-preview').evaluate((el) =>
    [...el.children].map((l) => ({ text: l.textContent!, cut: l.scrollWidth > l.clientWidth, end: getComputedStyle(l).textOverflow, height: l.clientHeight })));
  expect(lines.filter((l) => l.cut).map((l) => l.text.trim())).toEqual([
    expect.stringContaining('is assigned but never used'), expect.stringContaining('Missing return type on function')]);
  expect(new Set(lines.map((l) => l.end))).toEqual(new Set(['ellipsis']));
  expect(new Set(lines.map((l) => l.height)).size).toBe(1);
  // A program's whole screen, not its first rows.
  const htop = item(page, 'terminal:u-htop');
  const [frame, screen] = await Promise.all([htop.getByTestId('dock-view').boundingBox(), htop.getByTestId('dock-mini').boundingBox()]);
  expect(screen!.height).toBeGreaterThan(60);
  expect(frame!.height).toBeGreaterThanOrEqual(screen!.height - 1);
  await expect(sidebar(page).getByTestId('dock-background')).toHaveCount(0);
  expect(await overflowing(page)).toEqual([]);
  await expect(dockOpen(item(page, 'command:b-lint'))).toHaveAttribute('aria-label', /^[^:]+: work, running 31m, pnpm eslint/);
  // Every card of the dock, a docked terminal's (as a miniature and as an icon) and background work's. The name rule is an
  // experimental one of axe's, off unless it is asked for. It reads a control's own text, and a card's button has none (its
  // words lie under it), so what the button is called is held to the card's words below.
  await expect(page.locator('aside.dock-sidebar .dock-card')).toHaveCount(7);
  const axe = await new AxeBuilder({ page }).include('.dock-card')
    .options({ rules: { 'label-content-name-mismatch': { enabled: true } } }).analyze();
  expect(axe.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(' | ')}`)).toEqual([]);
  const named = await page.locator('aside.dock-sidebar .dock-card').evaluateAll((cards) => cards.map((card) => {
    const name = card.querySelector('.dock-open')!.getAttribute('aria-label')!.toLowerCase();
    const words = ['dock-lead', 'dock-state', 'dock-branch', 'dock-icon-caption', 'dock-icon-about', 'dock-icon-state', 'dock-work-lead', 'dock-work-about', 'dock-work-state']
      .flatMap((id) => [...card.querySelectorAll(`[data-testid="${id}"]`)].flatMap((el) => el.textContent!.trim().toLowerCase().split(' · ')));
    return { name, shown: words.length, missing: words.filter((w) => !name.includes(w)) };
  }));
  expect(named.filter((n) => n.shown < 2 || n.missing.length)).toEqual([]);
  await close();
});

test('"Always show as" moves it to the other list and is kept for that command', async ({ browser, baseURL }) => {
  const { page, host, close } = await open(browser, baseURL);
  const dev = item(page, 'command:b-dev');
  await workMenu(page, dev, 'view');
  await expect(dev).toHaveAttribute('data-view', 'mini');
  await expect(dev.getByTestId('dock-preview')).toContainText('ready in 412 ms');
  await expect.poll(() => {
    const saved = host.sent!.filter((m) => m.type === 'ui:pref:set' && m.payload.key === 'dock.itemViews').at(-1);
    return saved && JSON.parse(String(saved.payload.value));
  }).toEqual({ 'pnpm dev': 'mini' });
  await close();
  const again = await open(browser, baseURL, { prefs: { 'dock.itemViews': JSON.stringify({ 'pnpm dev': 'mini' }) } });
  await expect(item(again.page, 'command:b-dev')).toHaveAttribute('data-view', 'mini');
  await again.close();
});

test('pressing one opens its output, and one press of X closes it', async ({ browser, baseURL }) => {
  const { page, close } = await open(browser, baseURL);
  await item(page, 'command:b-dev').click();
  const panel = page.getByTestId('work-output');
  await expect(panel.getByTestId('work-output-text')).toContainText('hmr update /src/cart/Total.tsx');
  await expect(panel.getByTestId('work-output-stop')).toBeVisible();
  await panel.getByTestId('work-output-close').click();
  await expect(panel).toHaveCount(0);
  await expect(item(page, 'command:b-dev')).toBeVisible();
  // The same from the keyboard.
  await dockOpen(item(page, 'job:j-backup')).focus();
  await page.keyboard.press('Enter');
  await expect(panel.getByTestId('work-output-text')).toContainText('Table 14 of 62');
  await close();
});

test('tests that fail stay in their place, marked and counted, until they are seen', async ({ browser, baseURL }) => {
  const { page, host, close } = await open(browser, baseURL, { testRun: 'running' });
  const run = item(page, 'command:b-test');
  await expect(run).toHaveAttribute('data-state', 'running');
  await expect.poll(() => columnOrder(page)).toEqual(STORED_ORDER);
  await host.push!('background:completed', { processId: 'b-test', ...FAILED_RUN });
  await expect(run).toHaveAttribute('data-state', 'failed');
  await expect(run.getByTestId('dock-work-state')).toHaveText('2 failed');
  await expect(dockOpen(run)).toHaveAttribute('aria-label', /2 failed/);
  await expect(run).not.toHaveClass(/\balarm\b/);
  expect(await columnOrder(page), 'the failure moved something').toEqual(STORED_ORDER);
  await expect(runColumn(page).locator('.dock-count')).toHaveText(String(STORED_ORDER.length));
  // Opened is seen: it goes when the output is closed.
  await run.click();
  await page.getByTestId('work-output-close').click();
  await expect(run).toHaveCount(0, { timeout: 15_000 });
  await close();
});

test('a failure the user has seen is not drawn again after a reload; one they have not seen is', async ({ browser, baseURL }) => {
  const { page, close } = await open(browser, baseURL, { testRun: 'failed' });
  const run = item(page, 'command:b-test');
  // Every frame from here on: a failure drawn for a moment and taken away again is what this is about.
  await page.addInitScript(() => {
    const w = window as unknown as { drewFailedRun?: boolean };
    new MutationObserver(() => { if (document.querySelector('[data-process-id="command:b-test"]')) w.drewFailedRun = true; })
      .observe(document, { childList: true, subtree: true, attributes: true, attributeFilter: ['data-process-id'] });
  });
  const drewIt = () => page.evaluate(() => !!(window as unknown as { drewFailedRun?: boolean }).drewFailedRun);

  await page.reload();
  await expect(run).toHaveAttribute('data-state', 'failed', { timeout: 20_000 });
  expect(await drewIt()).toBe(true);
  await run.click();
  await page.getByTestId('work-output-close').click();
  await expect(run).toHaveCount(0);

  await page.reload();
  // The rest of the same list is drawn, so the failure's time to appear has come and gone.
  await expect(workItems(page)).toHaveCount(5, { timeout: 20_000 });
  expect(await drewIt()).toBe(false);
  await sidebar(page).getByTestId('dock-view-menu').click();
  await expect(page.getByTestId('dock-menu-finished')).toHaveCount(1);
  await close();
});

test('a run that broke is red; a clean finish is not drawn', async ({ browser, baseURL }) => {
  const { page, host, close } = await open(browser, baseURL);
  await host.push!('background:completed', { processId: 'b-script', exitCode: 127, cancelled: false, outcome: { outcome: 'infra-failed', cause: 'tool-missing', alerts: true } });
  await expect(item(page, 'command:b-script')).toHaveClass(/\balarm\b/);
  await expect(item(page, 'command:b-script').getByTestId('dock-work-state')).toHaveText('failed · exit 127');
  await host.push!('background:completed', { processId: 'b-lint', exitCode: 0, cancelled: false, outcome: { outcome: 'passed', cause: '', alerts: false } });
  await expect(item(page, 'command:b-lint')).toHaveCount(0, { timeout: 15_000 });
  await close();
});

test('background work can be put away, and is still there when it comes back', async ({ browser, baseURL }) => {
  const { page, close } = await open(browser, baseURL);
  const toggle = async () => {
    await sidebar(page).getByTestId('dock-view-menu').click();
    await page.getByTestId('dock-menu-work').click();
  };
  await toggle();
  await expect(workItems(page)).toHaveCount(0);
  await toggle();
  await expect(workItems(page)).toHaveCount(5);
  await close();
});
