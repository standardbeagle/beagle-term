// e2e: linux
import { randomUUID } from 'node:crypto';
import type { Locator } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand } from '../fixtures';

/**
 * A long `Get-ChildItem` listing, scrolled: its column header (name / size / modified / mode / owner)
 * is `position: sticky; top: 0`, and a sticky element sticks to its scroller's PADDING edge. The
 * console scroller had a 16px padding-top, so the header stuck 16px below the top of the visible area
 * and the rows it had scrolled past showed above it — the header seemed to float between rows.
 *
 * Measured, not eyeballed: once scrolled, the header's top is the scroller's visible top, and no row
 * is visible above it.
 */

test.describe.configure({ mode: 'serial' });

const ACTIVE = '.desktop-content:not(.hidden)';
const ROWS = 60;

function longListCommand(): string {
  return [
    `$d = Join-Path ([IO.Path]::GetTempPath()) ("flsticky_" + "${randomUUID().slice(0, 8)}")`,
    'New-Item -ItemType Directory -Path $d -Force | Out-Null',
    `1..${ROWS} | ForEach-Object { Set-Content -Path (Join-Path $d ("f{0:d3}.txt" -f $_)) -Value "x" }`,
    'Get-ChildItem $d -File',
  ].join('; ');
}

interface Geometry {
  scrollerTop: number;
  headerTop: number;
  headerBottom: number;
  /** Rows with any part visible between the scroller's top and the header's top. */
  rowsAboveHeader: string[];
  /** What is painted 2px below the scroller's top edge, in the header's column. */
  topHitIsHeader: boolean;
  scrolled: number;
  /** The listing's own top: above the scroller's top means the header is held by sticky. */
  listingTop: number;
}

/** Scrolls the listing's scroller so row `rowIndex` is at its top, then measures. */
async function scrollAndMeasure(listing: Locator, rowIndex: number): Promise<Geometry> {
  return listing.evaluate((el, idx) => {
    let scroller: HTMLElement | null = el.parentElement;
    while (scroller) {
      const oy = getComputedStyle(scroller).overflowY;
      if ((oy === 'auto' || oy === 'scroll') && scroller.scrollHeight > scroller.clientHeight) break;
      scroller = scroller.parentElement;
    }
    if (!scroller) throw new Error('listing has no scroller');
    const header = el.querySelector<HTMLElement>('.fl-long .row.header');
    if (!header) throw new Error('no long-view header');
    const rows = Array.from(el.querySelectorAll<HTMLElement>('.fl-long [data-tree-row]'));
    const target = rows[idx];
    if (!target) throw new Error(`row ${idx} not rendered (${rows.length} rows)`);

    const visibleTop = () => scroller!.getBoundingClientRect().top + scroller!.clientTop;
    const before = scroller.scrollTop;
    scroller.scrollTop += target.getBoundingClientRect().top - visibleTop();

    const scrollerTop = visibleTop();
    const h = header.getBoundingClientRect();
    const rowsAboveHeader = Array.from(el.querySelectorAll<HTMLElement>('.fl-long [data-tree-row]'))
      .filter((r) => {
        const b = r.getBoundingClientRect();
        return Math.min(b.bottom, h.top) - Math.max(b.top, scrollerTop) > 0.5;
      })
      .map((r) => r.textContent?.trim().slice(0, 40) ?? '');
    const hit = document.elementFromPoint(h.left + Math.min(40, h.width / 2), scrollerTop + 2);
    return {
      scrollerTop,
      headerTop: h.top,
      headerBottom: h.bottom,
      rowsAboveHeader,
      topHitIsHeader: !!hit && header.contains(hit),
      scrolled: scroller.scrollTop - before,
      listingTop: el.getBoundingClientRect().top,
    };
  }, rowIndex);
}

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('a scrolled long listing keeps its header at the top of the visible area, over no rows', async ({ localPage: page }) => {
  await runCommand(page, longListCommand());
  const listing = page.locator(`${ACTIVE} .exec-slot:not(.parked) [data-testid="file-listing"]`).last();
  await expect(listing).toBeVisible({ timeout: 15_000 });
  const mode = await listing.getAttribute('data-file-mode');
  if (mode !== 'long') {
    await listing.locator('[data-file-mode-button="long"]').click();
    await expect(listing).toHaveAttribute('data-file-mode', 'long');
  }
  await expect(listing.locator('[data-tree-row]').first()).toBeVisible();

  // Scroll so a row well inside the listing sits at the top — the header has scrolled past its own
  // place and is held by `sticky`.
  await scrollAndMeasure(listing, 12);
  // Let content-visibility settle on the new position, then measure again (re-aligning row 12).
  await page.waitForTimeout(150);
  const g = await scrollAndMeasure(listing, 12);

  expect(g.listingTop, 'the listing scrolled past the top, so sticky holds the header')
    .toBeLessThan(g.scrollerTop - 50);
  expect(g.rowsAboveHeader, 'rows visible above the sticky header').toEqual([]);
  expect(Math.abs(g.headerTop - g.scrollerTop), `header top ${g.headerTop} vs scroller top ${g.scrollerTop}`)
    .toBeLessThanOrEqual(1);
  expect(g.topHitIsHeader, 'the header is what is painted at the top of the scroller').toBe(true);
});
