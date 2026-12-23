// e2e: linux
/**
 * The sidebar's Desktops tab: its name, and what a desktop's row says first.
 *
 * The user's rule: "The summary text should never bury the project name". A row leads with the project its terminals work
 * in, and that is the strongest text in the row; the desktop's own name is beside or under it, quieter, unless the
 * name already says the project. Needs only the frontend (fixtures/fixed-desktop.ts). Screenshots, dark and light, at
 * the narrowest rail and a wide one, go to `test-results/dock-list-shots/` at the repository root.
 */
import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { test, expect, type Browser, type Page } from '@playwright/test';
import { AxeBuilder } from '@axe-core/playwright';
import { fixedDesktops, fixedTerminals, readableNames, routeFixedHost, type FixedDesktop, type FixedHost } from '../fixtures/fixed-desktop';

const SHOTS = process.env.BEAGLE_DOCK_LIST_SHOTS || resolve(__dirname, '../../../test-results/dock-list-shots');
const row = (page: Page, id: string) => page.locator(`nav.sidebar [data-row-key="desktop:${id}"]`);

// Each test loads the whole page: up to 60 s for the first one, on a cold dev server on a busy runner.
test.describe.configure({ timeout: 120_000 });

async function open(browser: Browser, baseURL: string | undefined, rail: number, colorScheme: 'dark' | 'light' = 'dark',
  more: { text?: number; desktops?: FixedDesktop[] } = {}) {
  mkdirSync(SHOTS, { recursive: true });
  const context = await browser.newContext({ baseURL, colorScheme, deviceScaleFactor: 2, viewport: { width: 1400, height: 900 } });
  const page = await context.newPage();
  const now = Date.now();
  const host: FixedHost = { terminals: fixedTerminals(now).slice(0, 3), desktops: more.desktops ?? fixedDesktops(now), seen: [],
    prefs: { 'sidebar.width': String(rail), 'sidebar.introSeen': 'true', ...(more.text ? { 'settings.font.uiSize': String(more.text) } : {}) } };
  await routeFixedHost(page, host);
  await page.goto('/');
  await expect(row(page, 'desk-5')).toBeVisible({ timeout: 30_000 });
  // The daemon has said which project each terminal is in.
  await expect(row(page, 'desk-3')).toContainText('dev-setup +2', { timeout: 15_000 });
  await page.mouse.move(700, 500);
  return { page, host, close: () => context.close() };
}

/** The same desktops, two of them on projects with real-length names that begin alike. */
function alikeDesktops(adds = ''): FixedDesktop[] {
  const desktops = fixedDesktops(Date.now());
  for (const [id, name] of Object.entries(ALIKE)) {
    const desktop = desktops.find((d) => d.id === id)!;
    if (adds) desktop.name = `${name} ${adds}`;
    for (const t of desktop.terminals) t.activity!.project = { key: `origin:github.com/acme/${name}`, name, branch: 'main' };
  }
  return desktops;
}
const ALIKE = { 'desk-2': 'standardbeagle-tools', 'desk-4': 'standardbeagle-tasks' };

for (const rail of [180, 264, 420]) {
  test(`rail ${rail}: the tab over the desktops is called Desktops`, async ({ browser, baseURL }) => {
    const { page, close } = await open(browser, baseURL, rail);
    try {
      const tabs = page.getByTestId('rail-lenses').getByRole('tab');
      const desktops = page.locator('[data-lens="sessions"]');
      await expect(desktops).toHaveAccessibleName(/^Desktops/);
      await expect(desktops).toHaveAttribute('title', /^Desktops/);
      await expect(page.locator('nav.sidebar')).not.toContainText('Sessions');
      // Where the words fit, the tabs say them; no tab's words or icon are cut.
      if (rail === 420) await expect(desktops.getByText('Desktops', { exact: true })).toBeVisible();
      expect(await tabs.evaluateAll((els) => els.filter((e) => e.scrollWidth > e.clientWidth + 1).map((e) => e.textContent?.trim()))).toEqual([]);
      // The Inbox's count covers no icon, and its number is still said.
      await expect(page.locator('[data-lens="inbox"]')).toHaveAttribute('title', /2 need you/);
      if (rail === 264) {
        await page.locator('nav.sidebar').getByRole('button', { name: 'Collapse sidebar' }).click();
        await expect(page.getByRole('tabpanel', { name: 'Desktops', exact: true })).toBeVisible();
      }
    } finally { await close(); }
  });
}

for (const rail of [180, 264, 420]) {
  test(`rail ${rail}: the project is the strongest text of a desktop's row, and the name is whole beside or under it`, async ({ browser, baseURL }) => {
    const { page, close } = await open(browser, baseURL, rail);
    try {
      const looks = await page.locator('nav.sidebar .card.tab').evaluateAll((cards) => cards.map((card) => {
        const cutOff = (e: HTMLElement) => e.scrollWidth > e.clientWidth + 1;
        // A narrow row draws a name in the parts it may break between (RailName.svelte): it is read as one text.
        const whole = (e: HTMLElement) => e.closest<HTMLElement>('.rn')?.parentElement ?? e;
        const leaves = [...card.querySelectorAll<HTMLElement>('.tx span, .tx bdi')].filter((e) => e.children.length === 0 && e.textContent!.trim() && e.getClientRects().length > 0);
        const texts = [...new Set(leaves.map(whole))]
          .map((e) => { const c = getComputedStyle(e); return { text: e.textContent!.trim(), size: parseFloat(c.fontSize), weight: Number(c.fontWeight), cut: [e, ...e.querySelectorAll<HTMLElement>('.ph, .pt')].some(cutOff) }; });
        const name = card.querySelector<HTMLElement>('.tab-name')!;
        return { key: (card as HTMLElement).dataset.rowKey, texts, name: name.textContent!.trim(), nameCut: cutOff(name) };
      }));
      const lead = Object.fromEntries(looks.map((l) => [l.key, l.texts[0].text]));
      expect(lead).toEqual({ 'desktop:desk-1': 'ledger +2', 'desktop:desk-2': 'storefront', 'desktop:desk-3': 'dev-setup +2',
        'desktop:desk-4': 'mapkit', 'desktop:desk-5': 'Notes' });
      for (const l of looks) {
        const [first, ...rest] = l.texts;
        expect(first.cut, `${l.key}: "${first.text}" is cut`).toBe(false);
        expect(l.nameCut, `${l.key}: the name "${l.name}" is cut`).toBe(false);
        for (const t of rest) {
          expect(t.size, `${l.key}: "${t.text}" is as big as "${first.text}"`).toBeLessThan(first.size);
          expect(t.weight, `${l.key}: "${t.text}" is as strong as "${first.text}"`).toBeLessThan(first.weight);
        }
      }
      // A name that is the project already is said once.
      await expect(row(page, 'desk-4').getByText('mapkit')).toHaveCount(1);
      // What needs the user is never what gives way.
      await expect(row(page, 'desk-2')).toContainText('1 needs you');
      const axe = await new AxeBuilder({ page }).include('nav.sidebar').analyze();
      expect(axe.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(' | ')}`)).toEqual([]);
    } finally { await close(); }
  });
}

test('rail 180: the row\'s buttons take no room, and no press, until the pointer is on it', async ({ browser, baseURL }) => {
  const { page, close } = await open(browser, baseURL, 180);
  try {
    const second = row(page, 'desk-2');
    const close2 = second.locator('.tab-close');
    await expect(second.locator('.acts')).toHaveCSS('opacity', '0');
    await expect(second.locator('.acts')).toHaveCSS('pointer-events', 'none');
    await second.hover({ position: { x: 60, y: 12 } });
    await expect(second.locator('.acts')).toHaveCSS('opacity', '1');
    // The press reaches the button, and the row's edge holds it.
    await close2.click({ trial: true });
    const [r, b] = [await second.boundingBox(), await close2.boundingBox()];
    expect(b!.x + b!.width).toBeLessThanOrEqual(r!.x + r!.width);
    expect(b!.y + b!.height).toBeLessThanOrEqual(r!.y + r!.height);
  } finally { await close(); }
});

for (const text of [32, 20, 14]) {
  test(`rail 180, text ${text}: two desktops on projects that begin alike are told apart, and a state changes no row's height`, async ({ browser, baseURL }) => {
    const { page, host, close } = await open(browser, baseURL, 180, 'dark', { text, desktops: alikeDesktops() });
    try {
      await expect.poll(() => page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--font-size').trim())).toBe(`${text}px`);
      const cards = page.locator('nav.sidebar .card.tab');
      const names = await readableNames(cards, '.p');
      for (const [id, whole] of Object.entries(ALIKE)) {
        const parts = names[`desktop:${id}`];
        expect(parts.join('').length, `${whole} reads "${parts.join('…')}"`).toBeGreaterThanOrEqual(10);
        expect(whole.endsWith(parts[1]), `${whole} keeps its end: "${parts[1]}"`).toBe(true);
        expect(parts[1].length).toBeGreaterThanOrEqual(4);
      }
      expect(names['desktop:desk-2'].join('…')).not.toBe(names['desktop:desk-4'].join('…'));
      // The hover has every word the row left out.
      await expect(row(page, 'desk-2').locator('.lead')).toHaveAttribute('title', /^standardbeagle-tools · Checkout rewrite — 1 needs you · 1 working/);

      // The words of the row that waits: on it, not past its cut-off edges.
      const waits = (id: string) => row(page, id).evaluate((el) => {
        const words = [...el.querySelectorAll<HTMLElement>('.pair *')].find((e) => e.children.length === 0 && /^needs you$/.test(e.textContent!.trim()));
        const [box, edge] = [words?.getBoundingClientRect(), el.querySelector('.pair')!.getBoundingClientRect()];
        // A line has some empty space under its letters.
        const whole = !!words && (words.scrollWidth <= words.clientWidth || getComputedStyle(words).textOverflow === 'ellipsis');
        return !!box && whole && box.height > 0 && box.right <= edge.right + 1 && box.bottom - 0.16 * parseFloat(getComputedStyle(words!).fontSize) <= edge.bottom;
      });
      if (text === 32) expect(await waits('desk-2'), 'a row that waits says so').toBe(true);

      const heights = () => cards.evaluateAll((els) => els.map((e) => Math.round(e.getBoundingClientRect().height)));
      const before = await heights();
      const was = host.desktops!.find((d) => d.id === 'desk-4')!.terminals[0];
      await host.push!('process:activity', { ...was.activity, processId: was.id, state: 'needs-input',
        why: { level: 'needs-you', rank: 0, headline: 'Needs you', detail: 'permission to run a command', ageStyle: 'headline', ageFrom: Date.now() - 240_000 } });
      await expect(row(page, 'desk-4').locator('.lead')).toHaveAttribute('title', /1 needs you/);
      await page.waitForTimeout(400);
      expect(await heights()).toEqual(before);
      if (text === 32) expect(await waits('desk-4'), 'a row that starts to wait says so').toBe(true);
    } finally { await close(); }
  });
}

for (const text of [32, 14]) {
  test(`rail 180, text ${text}: two desktops named for projects that begin alike are told apart too`, async ({ browser, baseURL }) => {
    const { page, close } = await open(browser, baseURL, 180, 'dark', { text, desktops: alikeDesktops('releases') });
    try {
      await expect.poll(() => page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--font-size').trim())).toBe(`${text}px`);
      const cards = page.locator('nav.sidebar .card.tab');
      const [projects, own] = [await readableNames(cards, '.p'), await readableNames(cards, '.tab-name')];
      for (const [id, whole] of Object.entries(ALIKE)) {
        const parts = projects[`desktop:${id}`];
        expect(parts.join('').length, `${whole} reads "${parts.join('…')}"`).toBeGreaterThanOrEqual(10);
        expect(whole.endsWith(parts[1]) && parts[1].length >= 4, `${whole} keeps its end: "${parts[1]}"`).toBe(true);
        expect(own[`desktop:${id}`].join('')).toBe('releases');
      }
    } finally { await close(); }
  });
}

for (const colorScheme of ['dark', 'light'] as const) {
  for (const text of [32, 14]) {
    test(`screenshots: ${colorScheme}, rail 180, text ${text}, projects that begin alike`, async ({ browser, baseURL }) => {
      test.skip(!process.env.BEAGLE_DOCK_LIST_SHOTS, 'Checks nothing: it only takes pictures, for BEAGLE_DOCK_LIST_SHOTS.');
      const { page, close } = await open(browser, baseURL, 180, colorScheme, { text, desktops: alikeDesktops() });
      try {
        await page.waitForTimeout(600);
        await page.locator('nav.sidebar').screenshot({ path: join(SHOTS, `desktops-alike-${colorScheme}-180-${text}.png`) });
      } finally { await close(); }
    });
  }
}

for (const colorScheme of ['dark', 'light'] as const) {
  for (const rail of [180, 264, 420]) {
    test(`screenshots: ${colorScheme}, rail ${rail}`, async ({ browser, baseURL }) => {
      test.skip(!process.env.BEAGLE_DOCK_LIST_SHOTS, 'Checks nothing: it only takes pictures, for BEAGLE_DOCK_LIST_SHOTS.');
      const { page, close } = await open(browser, baseURL, rail, colorScheme);
      try {
        await page.waitForTimeout(600);
        await page.locator('nav.sidebar').screenshot({ path: join(SHOTS, `desktops-${colorScheme}-${rail}.png`) });
      } finally { await close(); }
    });
  }
}
