// e2e: linux
import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import { addDesktop, closeDockedProcesses, leaveOneShell, tabs, textarea } from '../fixtures/index';
import { waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';

/**
 * A terminal without a box on screen (docked, or on another desktop) waits for the browser to report one instead of
 * measuring itself on a timer (docs/states/terminal-first-box.md). What may not change: the frame it is first painted in
 * already has the size its box asks for, and it keeps that size.
 */
interface Seen { cols: number; screen: number; box: number; gpu: boolean }

const dock = async (page: Page) => {
  const block = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last();
  await block.getByTestId('pane-dock').click();
  await expect(page.locator('aside.dock-sidebar .dock-card')).toHaveCount(1, { timeout: 10_000 });
};
const undock = (page: Page) => page.locator('aside.dock-sidebar .dock-card .dock-restore').first().click();

/** What each painted frame showed of a live terminal, from now on. */
const watchFrames = (page: Page) => page.evaluate(() => {
  const w = window as unknown as { __seen: Seen[]; __watching: number };
  type Seen = { cols: number; screen: number; box: number; gpu: boolean };
  w.__seen = [];
  const run = (w.__watching = (w.__watching ?? 0) + 1);
  // A message posted from a frame's callback is handled once that frame is painted, so it reads what the frame showed.
  const after = new MessageChannel();
  after.port1.onmessage = () => {
    if (w.__watching !== run) return;
    for (const pty of document.querySelectorAll('.inline-pty:not(.exited)')) {
      const el = pty.querySelector('.xterm') as (HTMLElement & { __beagleXterm?: { cols: number } }) | null;
      const box = el?.parentElement?.getBoundingClientRect();
      if (!el?.__beagleXterm || !box || box.width < 100 || box.height < 30) continue;
      w.__seen.push({ cols: el.__beagleXterm.cols, screen: el.querySelector('.xterm-screen')!.getBoundingClientRect().width, box: box.width,
        gpu: !!el.querySelector('.xterm-screen canvas') });
    }
    requestAnimationFrame(() => after.port2.postMessage(0));
  };
  requestAnimationFrame(() => after.port2.postMessage(0));
});
const frames = (page: Page) => page.evaluate(() => (window as unknown as { __seen: Seen[] }).__seen) as Promise<Seen[]>;

/** Every frame it was painted in had one size, and that size fills its box: no wider, and less than three cells short. */
async function sizedOnce(page: Page): Promise<Seen> {
  await expect.poll(async () => (await frames(page)).length, { timeout: 15_000, message: 'it was never painted' }).toBeGreaterThan(0);
  await page.waitForTimeout(2_500);
  const seen = await frames(page);
  expect([...new Set(seen.map((s) => s.cols))], `sizes over ${seen.length} frames: ${[...new Set(seen.map((s) => JSON.stringify(s)))].slice(0, 8)}`).toHaveLength(1);
  const last = seen.at(-1)!;
  expect(last.screen).toBeLessThanOrEqual(last.box + 1);
  expect(last.screen).toBeGreaterThan(last.box - 3 * (last.screen / last.cols) - 20);
  return last;
}

const fontSize = (page: Page, size: number) => page.evaluate(async (terminalSize) => {
  (await import('/src/lib/theme/typography.svelte.ts' as string)).typographyStore.update({ terminalSize });
}, size);
const minimized = (page: Page, value: boolean) => page.evaluate(async (v) => {
  (await import('/src/lib/stores/page-visibility.svelte.ts' as string)).pageVisibility.setMinimized(v);
}, value);

/** Under automation a terminal draws in the DOM (gpu-renderer.ts); the app draws with WebGL, whose cells are another width. */
async function drawnByGpu(page: Page, run: () => Promise<void>) {
  await page.evaluate(() => { (window as unknown as { __beagleGpuTerminals?: boolean }).__beagleGpuTerminals = true; });
  try {
    // Alone: a second terminal on screen is resized with the window.
    await leaveOneShell(page);
    await expect(page.locator('.inline-pty:not(.exited)')).toHaveCount(0, { timeout: 10_000 });
    await textarea(page).fill('/x pwsh -NoProfile -NoLogo');
    await textarea(page).press('Enter');
    const block = page.locator('.desktop-content:not(.hidden) .inline-pty').last();
    await expect(block.locator('.xterm-screen canvas').first()).toBeAttached({ timeout: 30_000 });
    await run();
  } finally {
    await page.evaluate(() => { delete (window as unknown as { __beagleGpuTerminals?: boolean }).__beagleGpuTerminals; });
  }
}

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage: page }) => {
  await closeDockedProcesses(page);
  await leaveOneShell(page);
  await page.setViewportSize({ width: 1200, height: 800 });
  await textarea(page).fill('/x pwsh -NoProfile');
  await textarea(page).press('Enter');
  await expect(page.locator('.desktop-content:not(.hidden) .inline-pty .xterm').last()).toBeVisible({ timeout: 30_000 });
});
test.afterEach(async ({ localPage: page }) => {
  await fontSize(page, 14);
  await minimized(page, false);
  await closeDockedProcesses(page);
  await leaveOneShell(page);
});

test('undocked in a window that has changed since, it is painted at its size from the first frame', async ({ localPage: page }) => {
  await dock(page);
  await page.waitForTimeout(1_000);
  await page.setViewportSize({ width: 1500, height: 800 });
  await watchFrames(page);
  await undock(page);
  const wide = await sizedOnce(page);
  expect(wide.cols).toBeGreaterThan(80);
});

test('a font changed while it was docked is in its first frame', async ({ localPage: page }) => {
  await watchFrames(page);
  const before = await sizedOnce(page);
  await dock(page);
  await fontSize(page, 20);
  await page.waitForTimeout(500);
  await watchFrames(page);
  await undock(page);
  expect((await sizedOnce(page)).cols).toBeLessThan(before.cols);
});

test('a font changed while it is on screen fits it again', async ({ localPage: page }) => {
  await watchFrames(page);
  const before = await sizedOnce(page);
  for (const [size, wider] of [[20, false], [10, true]] as const) {
    await fontSize(page, size);
    await watchFrames(page);
    const cols = (await sizedOnce(page)).cols;
    if (wider) expect(cols).toBeGreaterThan(before.cols);
    else expect(cols).toBeLessThan(before.cols);
  }
});

test('drawn by the GPU, which it lost while another desktop was open, it is painted at one size', async ({ localPage: page }) => {
  await drawnByGpu(page, async () => {
    // Another desktop keeps the terminal and hides it; a docked one is made anew when it comes back.
    const mine = (await tabs(page).first().locator('.tab-name').textContent())!.trim();
    await addDesktop(page);
    // Its context is handed back after 5 s out of sight.
    await expect(page.locator('.inline-pty:not(.exited) .xterm-screen canvas')).toHaveCount(0, { timeout: 15_000 });
    await page.setViewportSize({ width: 1500, height: 800 });
    await watchFrames(page);
    // What the first frame is about to show. This observer is younger than the terminal's own, so it is told after it,
    // still before the frame is painted. Reading painted frames alone is too late: the context may be back by then anyway.
    await page.evaluate(() => {
      const w = window as unknown as { __first?: { gpu: boolean; cols: number } };
      delete w.__first;
      const el = document.querySelector('.inline-pty:not(.exited) .xterm') as HTMLElement & { __beagleXterm: { cols: number } };
      if (el.parentElement!.clientWidth) throw new Error('it still has a box');
      new ResizeObserver((entries, observer) => {
        const { width, height } = entries[entries.length - 1].contentRect;
        if (width < 100 || height < 30) return;
        observer.disconnect();
        w.__first = { gpu: !!el.querySelector('.xterm-screen canvas'), cols: el.__beagleXterm.cols };
      }).observe(el.parentElement!);
    });
    await tabs(page).filter({ hasText: mine }).first().click();
    const shown = await sizedOnce(page);
    // One drawn in the DOM first shows other cell widths for a moment.
    expect((await frames(page)).map((s) => s.gpu)).not.toContain(false);
    expect(await page.evaluate(() => (window as unknown as { __first?: unknown }).__first)).toEqual({ gpu: true, cols: shown.cols });
  });
});

test('drawn by the GPU, undocked in a window that has changed since, it is painted at one size', async ({ localPage: page }) => {
  await drawnByGpu(page, async () => {
    await dock(page);
    await page.setViewportSize({ width: 1500, height: 800 });
    await watchFrames(page);
    await undock(page);
    const wide = await sizedOnce(page);
    expect(wide.gpu).toBe(true);
    expect(wide.cols).toBeGreaterThan(80);
  });
});

test('undocked while the window draws nothing, it has its size when the window is back', async ({ localPage: page }) => {
  await dock(page);
  await minimized(page, true);
  await undock(page);
  await page.waitForTimeout(500);
  await minimized(page, false);
  await watchFrames(page);
  await sizedOnce(page);
});

test('restored on a desktop nobody looks at, it is painted at its size when its tab is opened', async ({ localPage: page }) => {
  test.setTimeout(150_000);
  const mine = await tabs(page).first().locator('.tab-name').textContent();
  await addDesktop(page);
  await waitForLayoutPersisted(page);
  await page.reload();
  await waitForRestoreSettled(page);
  await page.waitForTimeout(2_000);
  await watchFrames(page);
  await tabs(page).filter({ hasText: mine!.trim() }).first().click();
  await sizedOnce(page);
});
