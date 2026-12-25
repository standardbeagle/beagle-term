// e2e: linux
/**
 * The sidebar's view switcher in a narrow sidebar: its icons stand apart, and the Inbox tab's icon and count are
 * whole at every sidebar width and text size. The count is a number where there is room beside the icon, a dot on the
 * icon's corner where there is none.
 *
 * Needs only the frontend: the page's socket is answered with a fixed desktop (fixtures/fixed-desktop.ts).
 */
import { test, expect } from '@playwright/test';
import { fixedDesktops, fixedTerminals, routeFixedHost } from '../fixtures/fixed-desktop';

// Each test loads the whole page: up to 60 s for the first one, on a cold dev server on a busy runner.
test.describe.configure({ timeout: 120_000 });

/** `more` desktops, each with one terminal that needs the user: the first desktop has one too. */
const needing = (more: number, now: number) => Array.from({ length: more }, (_, i) => {
  const from = fixedDesktops(now)[0];
  return { ...from, id: `need-${i}`, name: `Task ${i}`, terminals: [{ ...from.terminals[0], id: `need-${i}-a` }] };
});

for (const [rail, text, count, shown] of [
  [180, 14, 1, 'number'], [180, 32, 1, 'number'], [180, 14, 12, 'dot'], [180, 32, 12, 'dot'], [196, 14, 1, 'number'], [196, 14, 12, 'number'],
  [206, 14, 12, 'number'], [230, 14, 12, 'number'], [231, 14, 12, 'number'], [244, 14, 1, 'number'], [264, 14, 12, 'number'], [264, 32, 12, 'number']
] as const) {
  test(`rail ${rail}, text ${text}, ${count} waiting: every icon stands apart and the count, a ${shown}, is whole`, async ({ browser, baseURL }) => {
    const context = await browser.newContext({ baseURL, viewport: { width: 1400, height: 900 }, deviceScaleFactor: 2 });
    try {
      const page = await context.newPage();
      const now = Date.now();
      await routeFixedHost(page, { terminals: fixedTerminals(now).slice(0, 5), desktops: needing(count - 1, now), seen: [],
        prefs: { 'sidebar.width': String(rail), 'sidebar.introSeen': 'true', 'settings.font.uiSize': String(text) } });
      await page.goto('/');
      const inbox = page.locator('nav.sidebar [data-lens="inbox"]');
      await expect(inbox.getByTestId('lens-count')).toHaveText(String(count), { timeout: 60_000 });
      await expect(inbox).toHaveAttribute('title', count === 1 ? /\(1 needs you\)$/ : new RegExp(`\\(${count} need you\\)$`));
      await expect(page.locator('nav.sidebar .lens.icons')).toBeVisible();
      if (process.env.BEAGLE_E2E_UI_SWEEP_OUT) {
        await page.locator('nav.sidebar .sidebar-header').screenshot({ path: `${process.env.BEAGLE_E2E_UI_SWEEP_OUT}/tabs-${rail}-${text}-${count}.png` });
      }
      const at = await page.locator('nav.sidebar .lens').evaluate((lens) => {
        const box = (e: Element) => { const r = e.getBoundingClientRect(); return { left: r.left, right: r.right, top: r.top, bottom: r.bottom }; };
        const tabs = [...lens.querySelectorAll('.lens-tab')];
        const icons = tabs.map((t) => box(t.querySelector('.lens-ic')!));
        const cut = tabs.flatMap((t) => [...t.querySelectorAll('.lens-ic, .cnt')].filter((e) => {
          const [o, i] = [box(t), box(e)];
          return i.left < o.left - 0.5 || i.right > o.right + 0.5 || i.top < o.top || i.bottom > o.bottom;
        }).map((e) => `${(t as HTMLElement).dataset.lens} ${e.getAttribute('class')}`));
        const cnt = box(lens.querySelector('.cnt')!);
        const line = lens.querySelector<SVGPathElement>('.lens-ic path')!;
        const stroke = parseFloat(getComputedStyle(line).strokeWidth) * line.getScreenCTM()!.a;
        return { cut, gaps: icons.slice(1).map((r, i) => r.left - icons[i].right), count: { width: cnt.right - cnt.left, icon: icons[0].right - cnt.left, next: icons[1].left - cnt.right,
          // How far it reaches down over what the icon draws, not over the empty edge of its box.
          drawn: cnt.bottom - (box(line).top - stroke / 2) } };
      });
      expect(at.cut, JSON.stringify(at)).toEqual([]);
      expect(Math.min(...at.gaps), JSON.stringify(at)).toBeGreaterThanOrEqual(2);
      expect(at.count.width < 10 ? 'dot' : 'number', JSON.stringify(at)).toBe(shown);
      // A number stands beside the icon; a dot stands above the icon's lines.
      if (shown === 'dot') expect(at.count.drawn, JSON.stringify(at)).toBeLessThanOrEqual(0);
      else expect(at.count.icon, JSON.stringify(at)).toBeLessThanOrEqual(0);
      expect(at.count.next, JSON.stringify(at)).toBeGreaterThanOrEqual(0);
    } finally {
      await context.close();
    }
  });
}
