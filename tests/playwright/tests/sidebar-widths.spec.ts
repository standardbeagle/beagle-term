// e2e: windows: Linux font metrics overflow the measured rows (Linux tier run 2026-12-13)
/**
 * The rail's width rules (spec v11 §7.7), measured in the real app: at 180, 208 and 264px, and at
 * 264px with a 16px UI font, nothing in a desktop row overflows its box — the header's lens tabs,
 * a desktop's name (from 208 up), its host tag — and no meta line starts with a "·". Plus the
 * rail's text contrast as the browser computed it, against the tokens rail-contrast.test.ts checks
 * from source.
 *
 * Local rows only: the e2e instance's desktops here run on the local daemon, so the host tag
 * assertions run whenever a remote desktop happens to be restored and are vacuous otherwise.
 * rail/DesktopRow.mounted.test.ts covers the tag itself.
 */
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { AxeBuilder } from '@axe-core/playwright';
import { clickNewDesktop, desktopSidebar, resetAppState, sessionsList, tabs } from '../fixtures';

const RAIL_DEFAULT = 264;

async function railWidth(page: Page): Promise<number> {
  return desktopSidebar(page).evaluate((el) => Math.round(el.getBoundingClientRect().width));
}

/** Drags the resize handle to `target` px (the drag is 1:1 with the pointer), then waits for it. */
async function setRailWidth(page: Page, target: number): Promise<void> {
  const handle = desktopSidebar(page).locator('.resize-handle');
  await handle.dblclick();
  await expect.poll(() => railWidth(page), { timeout: 3_000 }).toBe(RAIL_DEFAULT);
  if (target === RAIL_DEFAULT) return;
  const box = await handle.boundingBox();
  if (!box) throw new Error('resize handle not found');
  const x = box.x + box.width / 2;
  const y = box.y + box.height / 2;
  await page.mouse.move(x, y);
  await page.mouse.down();
  await page.mouse.move(x + (target - RAIL_DEFAULT), y, { steps: 6 });
  await page.mouse.up();
  await expect.poll(() => railWidth(page), { timeout: 3_000 }).toBe(target);
}

interface Overflow {
  what: string;
  scroll: number;
  client: number;
}

/** Every element of the rail that is wider than its own box, by selector. */
async function overflows(page: Page, names: boolean): Promise<Overflow[]> {
  return desktopSidebar(page).evaluate((nav, checkNames) => {
    const out: { what: string; scroll: number; client: number }[] = [];
    const check = (sel: string) => {
      for (const el of nav.querySelectorAll<HTMLElement>(sel)) {
        if (el.scrollWidth > el.clientWidth + 1) {
          out.push({ what: `${sel} "${el.textContent?.trim()}"`, scroll: el.scrollWidth, client: el.clientWidth });
        }
      }
    };
    check('.lens-tab');
    check('.connection-badge');
    if (checkNames) check('.tab-bar .tab .tab-name');
    // A row's own box never scrolls sideways.
    check('.tab-bar .tab');
    return out;
  }, names);
}

/**
 * Meta-line phrases a reader can see that break the line rules: one whose separator is showing
 * with no phrase before it on its line (a line starting with "·"), or one cut on the right that
 * may not be cut.
 */
async function metaLineFaults(page: Page): Promise<string[]> {
  return desktopSidebar(page).evaluate((nav) => {
    const faults: string[] = [];
    for (const line of nav.querySelectorAll<HTMLElement>('.tab-bar .tab .m')) {
      const box = line.getBoundingClientRect();
      const phrases = [...line.querySelectorAll<HTMLElement>('.sg')];
      const shown = phrases.filter((p) => {
        const r = p.getBoundingClientRect();
        return r.top >= box.top - 0.5 && r.bottom <= box.bottom + 0.5;
      });
      for (const p of shown) {
        const r = p.getBoundingClientRect();
        const separatorShowing = p.classList.contains('d') && r.left >= box.left - 0.5;
        const before = shown.some((q) => q !== p && Math.abs(q.getBoundingClientRect().top - r.top) < 1 && q.getBoundingClientRect().left < r.left);
        if (separatorShowing && !before) faults.push(`line starts with "·": ${p.textContent}`);
        if (!p.classList.contains('elide') && r.right > box.right + 0.5) faults.push(`cut: ${p.textContent}`);
      }
    }
    return faults;
  });
}

test.describe('rail widths', () => {
  test.beforeAll(async ({ localPage: page }) => {
    await resetAppState(page);
    // Two rows: the open one carries a meta line (its path), the other a plain name.
    await clickNewDesktop(page);
    await expect(tabs(page)).toHaveCount(2, { timeout: 10_000 });
    await tabs(page).nth(0).click();
  });

  test.afterAll(async ({ localPage: page }) => {
    await page.evaluate(() => document.documentElement.style.removeProperty('--font-size')).catch(() => {});
    await setRailWidth(page, RAIL_DEFAULT).catch(() => {});
    await resetAppState(page).catch(() => {});
  });

  for (const width of [180, 208, 264]) {
    test(`at ${width}px nothing in a row overflows`, async ({ localPage: page }) => {
      await setRailWidth(page, width);
      expect(await overflows(page, width >= 208)).toEqual([]);
      expect(await metaLineFaults(page)).toEqual([]);
      await expect(sessionsList(page).locator('.tab.active .tab-name')).toBeVisible();
    });
  }

  test('at 264px with a 16px UI font nothing overflows either', async ({ localPage: page }) => {
    await setRailWidth(page, RAIL_DEFAULT);
    await page.evaluate(() => document.documentElement.style.setProperty('--font-size', '16px'));
    try {
      // The lens header re-measures on a ResizeObserver and a frame: the font change lands first.
      await expect.poll(() => overflows(page, true)).toEqual([]);
      expect(await metaLineFaults(page)).toEqual([]);
    } finally {
      await page.evaluate(() => document.documentElement.style.removeProperty('--font-size'));
    }
  });

  test('the rail text clears 4.5:1 against the rail as computed', async ({ localPage: page }) => {
    await setRailWidth(page, RAIL_DEFAULT);
    const ratios = await desktopSidebar(page).evaluate((nav) => {
      const rgb = (s: string) => s.match(/[\d.]+/g)!.slice(0, 3).map(Number);
      const lum = ([r, g, b]: number[]) => {
        const f = (c: number) => ((c /= 255) <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4);
        return 0.2126 * f(r) + 0.7152 * f(g) + 0.0722 * f(b);
      };
      const ratio = (a: number[], b: number[]) => {
        const [hi, lo] = [lum(a), lum(b)].sort((x, y) => y - x);
        return (hi + 0.05) / (lo + 0.05);
      };
      const railBg = rgb(getComputedStyle(nav).backgroundColor);
      const out: Record<string, number> = {};
      const inactive = nav.querySelector<HTMLElement>('.tab-bar .tab:not(.active) .tab-name');
      if (inactive) out['name on rail'] = ratio(rgb(getComputedStyle(inactive).color), railBg);
      const active = nav.querySelector<HTMLElement>('.tab-bar .tab.active');
      const activeName = active?.querySelector<HTMLElement>('.tab-name');
      if (active && activeName) {
        out['name on open desktop'] = ratio(rgb(getComputedStyle(activeName).color), rgb(getComputedStyle(active).backgroundColor));
      }
      const meta = active?.querySelector<HTMLElement>('.m');
      if (active && meta) out['meta on open desktop'] = ratio(rgb(getComputedStyle(meta).color), rgb(getComputedStyle(active).backgroundColor));
      const tile = active?.querySelector<HTMLElement>('.card-initials');
      if (tile) out['open tile'] = ratio(rgb(getComputedStyle(tile).color), rgb(getComputedStyle(tile).backgroundColor));
      return out;
    });
    expect(Object.keys(ratios).length, 'no rail text was measured').toBeGreaterThanOrEqual(3);
    for (const [what, r] of Object.entries(ratios)) expect(r, `${what}: ${r.toFixed(2)}:1`).toBeGreaterThanOrEqual(4.5);
  });

  /**
   * The rail, minus an unreachable host's listing: those rows are disabled and dimmed on purpose,
   * and WCAG 1.4.3 exempts inactive controls — axe still measures their text. Which hosts are
   * unreachable depends on what earlier specs left in the e2e database, so without this the
   * verdict would too.
   */
  const railAxe = (page: Page) => new AxeBuilder({ page }).include('nav.sidebar').exclude('.host-list.host-down');

  /** One line per finding: the rule, then each node with axe's own reason (contrast ratios included). */
  const axeFinding = (v: { id: string; nodes: { target: unknown[]; failureSummary?: string }[] }) =>
    `${v.id}: ${v.nodes.map((n) => `${n.target.join(' ')} — ${(n.failureSummary ?? '').replace(/\s+/g, ' ')}`).join(' | ')}`;

  test('the rail has no axe findings, expanded and collapsed', async ({ localPage: page }) => {
    await setRailWidth(page, RAIL_DEFAULT);
    const expanded = await railAxe(page).analyze();
    expect(expanded.violations.map(axeFinding)).toEqual([]);
    await page.keyboard.press('Control+b'); await page.keyboard.press('b'); // prefix, then b: toggle the sidebar
    await expect(desktopSidebar(page)).toHaveClass(/collapsed/, { timeout: 3_000 });
    try {
      const collapsed = await railAxe(page).analyze();
      expect(collapsed.violations.map(axeFinding)).toEqual([]);
    } finally {
      await page.keyboard.press('Control+b'); await page.keyboard.press('b'); // prefix, then b: toggle the sidebar
      await expect(desktopSidebar(page)).not.toHaveClass(/collapsed/, { timeout: 3_000 });
    }
  });
});
