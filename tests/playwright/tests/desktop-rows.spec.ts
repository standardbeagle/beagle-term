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
import { fixedDesktops, fixedTerminals, routeFixedHost } from '../fixtures/fixed-desktop';

const SHOTS = process.env.BEAGLE_DOCK_LIST_SHOTS || resolve(__dirname, '../../../test-results/dock-list-shots');
const row = (page: Page, id: string) => page.locator(`nav.sidebar [data-row-key="desktop:${id}"]`);

// Each test loads the whole page: up to 60 s for the first one, on a cold dev server on a busy runner.
test.describe.configure({ timeout: 120_000 });

async function open(browser: Browser, baseURL: string | undefined, rail: number, colorScheme: 'dark' | 'light' = 'dark') {
  mkdirSync(SHOTS, { recursive: true });
  const context = await browser.newContext({ baseURL, colorScheme, deviceScaleFactor: 2, viewport: { width: 1400, height: 900 } });
  const page = await context.newPage();
  const now = Date.now();
  await routeFixedHost(page, { terminals: fixedTerminals(now).slice(0, 3), desktops: fixedDesktops(now), seen: [],
    prefs: { 'sidebar.width': String(rail), 'sidebar.introSeen': 'true' } });
  await page.goto('/');
  await expect(row(page, 'desk-5')).toBeVisible({ timeout: 30_000 });
  // The daemon has said which project each terminal is in.
  await expect(row(page, 'desk-3')).toContainText('dev-setup +2', { timeout: 15_000 });
  await page.mouse.move(700, 500);
  return { page, close: () => context.close() };
}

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
        const texts = [...card.querySelectorAll<HTMLElement>('.tx span')].filter((e) => e.children.length === 0 && e.textContent!.trim() && e.getClientRects().length > 0)
          .map((e) => { const c = getComputedStyle(e); return { text: e.textContent!.trim(), size: parseFloat(c.fontSize), weight: Number(c.fontWeight), cut: e.scrollWidth > e.clientWidth + 1 }; });
        const name = card.querySelector<HTMLElement>('.tab-name')!;
        return { key: (card as HTMLElement).dataset.rowKey, texts, name: name.textContent!.trim(), nameCut: name.scrollWidth > name.clientWidth + 1 };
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
