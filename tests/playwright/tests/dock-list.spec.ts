// e2e: linux
/**
 * The lists of running programs, the dock's two column types and the rail's rows, with one, five and twelve of them.
 *
 * Needs only the frontend: the page's socket is answered with a fixed desktop (fixtures/fixed-desktop.ts) of the kind that
 * was unreadable: several agents started by one command line, on several projects, some with a title. It asks the page
 * what a person reads: the project first, no command line's options anywhere, no two that read the same, the one that
 * needs the user marked in its own place, nothing cut out of its box. Screenshots, dark and light, go to
 * `test-results/dock-list-shots/` at the repository root.
 */
import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { test, expect, type Browser, type Page } from '@playwright/test';
import { AxeBuilder } from '@axe-core/playwright';
import { fixedTerminals, readableNames, routeFixedHost, DESKTOP_ID, type FixedHost, type FixedTerminal } from '../fixtures/fixed-desktop';
import { dockOpen } from '../fixtures/dock';

const SHOTS = process.env.BEAGLE_DOCK_LIST_SHOTS || resolve(__dirname, '../../../test-results/dock-list-shots');

interface Opened { page: Page; host: FixedHost; close: () => Promise<void> }

async function open(browser: Browser, baseURL: string | undefined, opts: {
  count: number; colorScheme?: 'dark' | 'light'; rail?: number; width?: number; height?: number;
  /** Settings › Appearance › Interface size. */
  text?: number;
  /** Other project names, by terminal. */
  projects?: Record<string, string>;
  /** Terminals besides the first `count`. */
  more?: FixedTerminal[];
}): Promise<Opened> {
  mkdirSync(SHOTS, { recursive: true });
  const context = await browser.newContext({ baseURL, colorScheme: opts.colorScheme ?? 'dark', deviceScaleFactor: 2,
    viewport: { width: opts.width ?? 1500, height: opts.height ?? 1000 } });
  const page = await context.newPage();
  const terminals = [...fixedTerminals(Date.now()).slice(0, opts.count), ...(opts.more ?? [])];
  for (const [id, name] of Object.entries(opts.projects ?? {})) {
    terminals.find((t) => t.id === id)!.activity!.project = { key: `origin:github.com/acme/${name}`, name, branch: 'main' };
  }
  const host: FixedHost = { terminals, seen: [],
    prefs: { 'sidebar.width': String(opts.rail ?? 264), 'sidebar.introSeen': 'true',
      ...(opts.text ? { 'settings.font.uiSize': String(opts.text) } : {}) } };
  await routeFixedHost(page, host);
  await page.goto('/');
  await expect(cards(page)).toHaveCount(terminals.length, { timeout: 30_000 });
  await expect(page.locator(`[data-row-key="desktop:${DESKTOP_ID}"]`)).toBeVisible();
  if (await rows(page).count() === 0) await page.locator(`[data-row-key="desktop:${DESKTOP_ID}"] .chev`).click();
  // The console's own row and every terminal's; a chat is listed there once it is attached.
  await expect(rows(page)).toHaveCount(1 + host.terminals.filter((t) => t.activity).length);
  // The daemon's words are in: before them a row has only its launch line to go by.
  await expect(page.locator('.dock-card [data-testid="dock-project"][data-mark="Le"]').first()).toBeVisible({ timeout: 15_000 });
  await page.mouse.move(700, 500);
  return { page, host, close: () => context.close() };
}

const cards = (page: Page) => page.locator('aside.dock-sidebar .dock-card');
const rows = (page: Page) => page.locator('nav.sidebar [data-testid="process-row"]');

/** What in `root` is drawn past its own card, row or column, in words; empty when everything fits. */
function overflowing(page: Page, root: string): Promise<string[]> {
  return page.evaluate((root) => {
    const out: string[] = [];
    const box = document.querySelector(root)!.getBoundingClientRect();
    for (const item of document.querySelectorAll<HTMLElement>(`${root} .dock-card, ${root} [data-testid="process-row"]`)) {
      const r = item.getBoundingClientRect();
      if (r.left < box.left - 1 || r.right > box.right + 1) out.push(`${item.dataset.processId} is past its column`);
      for (const el of item.querySelectorAll<HTMLElement>('.dock-name, .dock-state, .dock-sub, .icon-lead, .icon-about, .icon-state, .p, .a, .s, .d2')) {
        const t = el.getBoundingClientRect();
        if (t.width === 0) continue;
        if (t.left < box.left - 1 || t.right > box.right + 1) out.push(`${item.dataset.processId}: "${el.textContent}" is past the edge`);
        // A state is never cut: it is the shortest thing there and the one a glance is for.
        if (el.matches('.dock-state, .s') && el.scrollWidth > el.clientWidth + 1) out.push(`${item.dataset.processId}: "${el.textContent}" is cut`);
      }
    }
    return out;
  }, root);
}

for (const count of [1, 5, 12]) {
  test(`${count} running: each says its project, none its command line, and nothing is cut out of its box`, async ({ browser, baseURL }) => {
    const { page, close } = await open(browser, baseURL, { count });
    try {
      await page.screenshot({ path: join(SHOTS, `count-${count}.png`) });
      for (const list of [cards(page), rows(page)]) {
        const said = await list.evaluateAll((els) => els.map((e) => ({ text: (e as HTMLElement).innerText, name: e.querySelector(':scope > .dock-open')?.getAttribute('aria-label') ?? e.getAttribute('aria-label') ?? '' })));
        for (const s of said) expect(`${s.text} ${s.name}`).not.toMatch(/--dangerously|--open|\d+ · agy/);
        // What it is, without what it is doing: two that differ only by a state are not told apart.
        const names = said.map((s) => s.name.replace(/(, | — )(needs you|working|idle|quiet|running|disconnected|suspended|failed)( now| \d+[smhd])?(?=[,;.]|$)/, ''));
        expect(new Set(names).size, `two read the same: ${names.join(' | ')}`).toBe(names.length);
      }
      expect(await overflowing(page, 'aside.dock-sidebar')).toEqual([]);
      expect(await overflowing(page, 'nav.sidebar')).toEqual([]);
      // Nothing an accessibility check finds in the rail: a row's name has the words it shows.
      const axe = await new AxeBuilder({ page }).include('nav.sidebar').analyze();
      expect(axe.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(' | ')}`)).toEqual([]);
      // The one waiting for the user stands where the user has it, which is first here; in the rail right after the console.
      await expect(cards(page).first()).toHaveAttribute('data-process-id', 't-ask');
      await expect(rows(page).nth(1)).toHaveAttribute('data-process-id', 't-ask');
      await expect(rows(page).nth(1)).toContainText('Ship the billing migration');
    } finally {
      await close();
    }
  });
}

for (const colorScheme of ['dark', 'light'] as const) {
  test(`a terminal that runs no agent wears the drawing of its kind of work, ${colorScheme}`, async ({ browser, baseURL }) => {
    const plain = (id: string, commandLine: string, kind: string, column: string, project?: string): FixedTerminal => ({
      id, name: commandLine, command: commandLine, column, work: { kind, view: 'icon', commandKey: null },
      activity: { state: 'unknown', name: commandLine, nameSource: 'command', commandLine,
        ...(project ? { project: { key: `origin:github.com/acme/${project}`, name: project, branch: 'main' } } : {}) }
    });
    const { page, close } = await open(browser, baseURL, { count: 5, colorScheme, more: [
      plain('m-dev', 'pnpm dev', 'server', 'main', 'storefront'), plain('m-top', 'htop', 'monitor', 'main'),
      plain('i-test', 'pnpm test', 'test', 'icons', 'storefront'), plain('i-top', 'btop', 'monitor', 'icons')
    ] });
    try {
      for (const [id, kind] of [['m-dev', 'server'], ['m-top', 'monitor'], ['i-test', 'test'], ['i-top', 'monitor']]) {
        const glyph = page.locator(`.dock-card[data-process-id="${id}"] [data-glyph]`);
        await expect(glyph).toHaveCount(1);
        await expect(glyph).toHaveAttribute('data-glyph', kind);
        await expect(glyph).toBeVisible();
      }
      await expect(page.locator('.dock-card[data-process-id="t-ask"] [data-glyph]')).toHaveCount(0);
      expect(await overflowing(page, 'aside.dock-sidebar')).toEqual([]);
      await page.locator('aside.dock-sidebar').screenshot({ path: join(SHOTS, `kinds-${colorScheme}.png`) });
    } finally {
      await close();
    }
  });
}

test('a state that changes marks that one and moves nothing', async ({ browser, baseURL }) => {
  const { page, host, close } = await open(browser, baseURL, { count: 12 });
  try {
    const order = () => cards(page).evaluateAll((els) => els.map((e) => (e as HTMLElement).dataset.processId));
    const railOrder = () => rows(page).evaluateAll((els) => els.map((e) => (e as HTMLElement).dataset.processId));
    const before = await order();
    const railBefore = await railOrder();
    const asks = page.locator('.dock-card[data-process-id="t-idle"]');
    await expect(asks).not.toContainText('needs you', { ignoreCase: true });
    await host.push!('process:activity', { ...host.terminals.find((t) => t.id === 't-idle')!.activity, processId: 't-idle', state: 'needs-input' });
    await expect(asks).toContainText('needs you', { ignoreCase: true });
    expect(await order(), 'asking moved a card').toEqual(before);
    expect(await railOrder(), 'asking moved a row').toEqual(railBefore);
    await host.push!('process:activity', { ...host.terminals.find((t) => t.id === 't-idle')!.activity, processId: 't-idle' });
    await expect(asks).not.toContainText('needs you', { ignoreCase: true });
    expect(await order(), 'an answer moved a card').toEqual(before);
    expect(await railOrder(), 'an answer moved a row').toEqual(railBefore);
  } finally {
    await close();
  }
});

test('an ended program leaves both lists by itself; a failed one once it has been seen', async ({ browser, baseURL }) => {
  test.setTimeout(60_000);
  const { page, host, close } = await open(browser, baseURL, { count: 5 });
  try {
    await expect(rows(page)).toHaveCount(6);
    await host.push!('process:exited', { processId: 't-idle', exitCode: 0 });
    await expect(cards(page)).toHaveCount(4, { timeout: 5_000 });
    await expect(rows(page)).toHaveCount(5);
    await host.push!('process:exited', { processId: 't-work', exitCode: 2, outcome: { outcome: 'failed-verdict', cause: 'tests-failed', alerts: false } });
    // Failing tests are a verdict: said plainly, never as the terminal's own failure.
    await expect(rows(page).filter({ hasText: 'tests failed' })).toHaveCount(1);
    // Nobody at the window: it waits. Somebody is: it goes after a few seconds.
    await page.mouse.move(600, 400);
    await expect(cards(page)).toHaveCount(3, { timeout: 15_000 });
    await expect(rows(page)).toHaveCount(4);
  } finally {
    await close();
  }
});

test('the arrows walk the dock in the order it is drawn', async ({ browser, baseURL }) => {
  const { page, close } = await open(browser, baseURL, { count: 5 });
  try {
    const ids = await cards(page).evaluateAll((els) => els.map((e) => (e as HTMLElement).dataset.processId));
    await dockOpen(cards(page).first()).focus();
    await page.keyboard.press('ArrowDown');
    await expect(dockOpen(cards(page).nth(1))).toBeFocused();
    await page.keyboard.press('End');
    await expect(dockOpen(page.locator(`.dock-card[data-process-id="${ids.at(-1)}"]`))).toBeFocused();
  } finally {
    await close();
  }
});

/** Each program row's key, height and whether its title is on a line of its own, by process. */
const lines = (page: Page) => rows(page).evaluateAll((els) => Object.fromEntries(els.slice(1).map((e) =>
  [(e as HTMLElement).dataset.processId!, e.querySelector('.d2') ? 2 : 1])));

test('twelve fit the rail of a 1280 x 800 tablet, every title on its own line', async ({ browser, baseURL }) => {
  const { page, close } = await open(browser, baseURL, { count: 12, width: 1280, height: 800 });
  try {
    await page.screenshot({ path: join(SHOTS, 'tablet.png') });
    await expect(rows(page).last()).toBeInViewport({ ratio: 1 });
    expect(new Set(Object.values(await lines(page)))).toEqual(new Set([2]));
    // One too long for the rail is cut, and whole in its tooltip.
    await expect(rows(page).filter({ hasText: 'mapkit' }).getByTestId('rail-about')).toHaveAttribute('title', /^Summit transparent feature rendering/);
    // The first-run hint has nothing left to say.
    await expect(page.getByTestId('rail-lens-intro')).toHaveCount(0);
  } finally {
    await close();
  }
});

test('out of height, the longest idle go to one line, and only a resize or a new row changes that', async ({ browser, baseURL }) => {
  const { page, host, close } = await open(browser, baseURL, { count: 12, width: 1280, height: 620 });
  try {
    await page.screenshot({ path: join(SHOTS, 'short-window.png') });
    const before = await lines(page);
    expect(before['t-ask'], 'the one that needs the user keeps its title line').toBe(2);
    const folded = Object.keys(before).filter((id) => before[id] === 1);
    expect(folded.length).toBeGreaterThan(0);
    const working = host.terminals.find((t) => t.id === 't-work')!;
    if (before['t-work'] === 1) expect(folded, 'idle ones go before one that works').toContain('t-idle');
    await expect(rows(page).last()).toBeInViewport({ ratio: 1 });
    // A state that changes moves no line.
    await host.push!('process:activity', { ...working.activity, processId: 't-work', state: 'idle' });
    await expect(page.locator('nav.sidebar [data-process-id="t-work"] [data-testid="rail-state"]')).toContainText('idle');
    expect(await lines(page)).toEqual(before);
    await page.setViewportSize({ width: 1280, height: 1000 });
    await expect.poll(async () => Object.values(await lines(page)).every((n) => n === 2)).toBe(true);
  } finally {
    await close();
  }
});

/** Each program's project as it can be read without the mouse. */
const readable = async (page: Page) => {
  const all = await readableNames(rows(page));
  delete all[`desktop:${DESKTOP_ID}`];
  return all;
};

/** The desktop's own row: whether its project's and its own name can be read whole, the letters its tile cuts, and its height. */
const card = (page: Page) => page.locator(`[data-row-key="desktop:${DESKTOP_ID}"]`).evaluate((el) => {
  const pair = el.querySelector('.pair')!.getBoundingClientRect();
  const whole = (name: string) => {
    const parts = [...el.querySelectorAll<HTMLElement>(`${name} .ph, ${name} .pt`)];
    return parts.length > 0 && parts.every((p) => p.scrollWidth <= p.clientWidth + 1 && p.getBoundingClientRect().bottom <= pair.bottom + 2);
  };
  const tile = el.querySelector<HTMLElement>('.card-initials')!;
  return {
    project: whole('.p'),
    own: whole('.tab-name'),
    tileCut: parseFloat(getComputedStyle(tile, '::before').width) > tile.clientWidth + 1,
    height: Math.round(el.getBoundingClientRect().height)
  };
});

const heights = (page: Page) => rows(page).evaluateAll((els) => Object.fromEntries(els.slice(1).map((e) =>
  [(e as HTMLElement).dataset.processId!, Math.round(e.getBoundingClientRect().height)])));

const ALIKE = { 't-work': 'standardbeagle-tools', 't-idle': 'standardbeagle-tasks' };

test('a name that fits is whole, however long its last word', async ({ browser, baseURL }) => {
  const { page, close } = await open(browser, baseURL, { count: 5, rail: 300, projects: { 't-work': 'api-documentation' } });
  try {
    expect((await readable(page))['t-work'].join('')).toBe('api-documentation');
  } finally {
    await close();
  }
});

for (const [rail, text] of [[180, 32], [180, 20], [180, 14], [230, 14], [264, 20]]) {
  test(`rail ${rail}, text ${text}: two projects that begin alike are told apart, and a state changes no row's height`, async ({ browser, baseURL }) => {
    const { page, host, close } = await open(browser, baseURL, { count: 5, rail, text, projects: ALIKE });
    try {
      await expect.poll(() => page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--font-size').trim())).toBe(`${text}px`);
      const names = await readable(page);
      for (const [id, whole] of Object.entries(ALIKE)) {
        const said = names[id].join('');
        expect(said.length, `${whole} reads "${names[id].join('…')}"`).toBeGreaterThanOrEqual(10);
        expect(whole.endsWith(names[id][1]), `${whole} keeps its end: "${names[id][1]}"`).toBe(true);
        expect(names[id][1].length).toBeGreaterThanOrEqual(4);
      }
      expect(names['t-work'].join('…')).not.toBe(names['t-idle'].join('…'));
      expect(await rows(page).evaluateAll((els) => els.map((e) => (e as HTMLElement)).filter((e) => e.scrollWidth > e.clientWidth + 6).length)).toBe(0);

      const desktop = await card(page);
      expect(desktop, 'the desktop\'s project and its own name are said in full').toMatchObject({ project: true, own: true, tileCut: false });

      const before = await heights(page);
      expect(new Set(Object.values(before)).size, JSON.stringify(before)).toBe(1);
      const work = host.terminals.find((t) => t.id === 't-work')!.activity!;
      const orbOf = page.locator('nav.sidebar [data-process-id="t-work"] .badge .orb');
      const push = (change: Record<string, unknown>) => host.push!('process:activity', { ...work, processId: 't-work', flowing: false, why: undefined, ...change });
      await push({ state: 'needs-input', why: { level: 'needs-you', rank: 0, headline: 'Needs you', detail: 'permission to run a command', ageStyle: 'headline', ageFrom: Date.now() - 240_000 } });
      await expect(orbOf).toHaveAttribute('data-s', 'needs');
      // What the row has no room for is in the hover.
      await expect(page.locator('nav.sidebar [data-process-id="t-work"] [data-testid="rail-lead"]')).toHaveAttribute('title', /standardbeagle-tools.*needs you/i);
      await page.waitForTimeout(400);
      expect(await heights(page)).toEqual(before);
      await push({ state: 'idle' });
      await expect(orbOf).not.toHaveAttribute('data-s', 'needs');
      await page.waitForTimeout(400);
      expect(await heights(page)).toEqual(before);
      await host.push!('process:exited', { processId: 't-work', exitCode: 2, outcome: { outcome: 'failed-verdict', cause: 'tests-failed', alerts: false } });
      await expect(page.locator('nav.sidebar [data-process-id="t-work"]')).toHaveAttribute('data-status', 'exited');
      await page.waitForTimeout(400);
      expect(await heights(page)).toEqual(before);
      expect((await card(page)).height, 'the desktop\'s row keeps its height too').toBe(desktop.height);
    } finally {
      await close();
    }
  });
}

for (const colorScheme of ['dark', 'light'] as const) {
  for (const [rail, text] of [[180, 32], [180, 14], [230, 14]]) {
    test(`screenshots: ${colorScheme}, rail ${rail}, text ${text}`, async ({ browser, baseURL }) => {
      const { page, close } = await open(browser, baseURL, { count: 5, colorScheme, rail, text, projects: ALIKE });
      try {
        await page.waitForTimeout(800);
        await page.locator('nav.sidebar').screenshot({ path: join(SHOTS, `narrow-${colorScheme}-${rail}-${text}.png`) });
      } finally {
        await close();
      }
    });
  }
}

for (const colorScheme of ['dark', 'light'] as const) {
  for (const rail of [264, 420]) {
    test(`screenshots: ${colorScheme}, rail ${rail}`, async ({ browser, baseURL }) => {
      const { page, close } = await open(browser, baseURL, { count: 12, colorScheme, rail });
      try {
        await page.waitForTimeout(800);
        await page.screenshot({ path: join(SHOTS, `window-${colorScheme}-${rail}.png`) });
        await page.locator('nav.sidebar').screenshot({ path: join(SHOTS, `rail-${colorScheme}-${rail}.png`) });
        await page.locator('aside.dock-sidebar').screenshot({ path: join(SHOTS, `dock-${colorScheme}-${rail}.png`) });
      } finally {
        await close();
      }
    });
  }
}
