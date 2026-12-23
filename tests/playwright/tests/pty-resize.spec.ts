// e2e: windows: local shell or ConPTY terminal
import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  xtermContainer,
  activePty,
  focusXterm,
  readXtermContent,
  readXtermGeometry,
} from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('xterm refits after viewport resize and remains interactive', async ({ localPage: page }) => {
  await page.setViewportSize({ width: 900, height: 600 });
  await textarea(page).fill('/x pwsh -NoProfile');
  await textarea(page).press('Enter');

  await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
  await expect.poll(() => readXtermGeometry(page), { timeout: 10_000 }).not.toBeNull();
  const before = await readXtermGeometry(page);

  await page.setViewportSize({ width: 1400, height: 900 });
  await expect.poll(async () => {
    const current = await readXtermGeometry(page);
    return current && before && (current.cols !== before.cols || current.rows !== before.rows);
  }, { timeout: 10_000 }).toBe(true);

  await focusXterm(page);
  await page.keyboard.type('Write-Output "resize-still-interactive"');
  await page.keyboard.press('Enter');
  await expect.poll(() => readXtermContent(page), { timeout: 15_000 }).toContain('resize-still-interactive');

  await page.keyboard.type('exit');
  await page.keyboard.press('Enter');
  await expect(activePty(page)).toBeHidden({ timeout: 20_000 });
});

test('dragging the handle resizes the terminal and the height survives a desktop switch', async ({
  localPage: page
}) => {
  test.setTimeout(90_000);

  await textarea(page).fill('/x pwsh -NoProfile');
  await textarea(page).press('Enter');
  await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
  // Measure and drag a terminal that has finished starting. Before pwsh draws, the block is a
  // one-line stub that grows when the prompt lands; on the slower CI runner that happened mid-drag,
  // and the drag measured a 40px stub and moved a handle that was no longer under the mouse.
  await expect.poll(() => readXtermContent(page), { timeout: 30_000, message: 'pwsh never drew its prompt' })
    .toMatch(/PS .*>/);

  const wrapper = page.locator('.desktop-content:not(.hidden) .inline-pty');
  const handle = wrapper.locator('.pty-resize-handle');
  await expect(handle).toBeVisible({ timeout: 5_000 });

  const before = await wrapper.evaluate((el) => el.getBoundingClientRect().height);
  const box = await handle.boundingBox();
  if (!box) throw new Error('resize handle has no box');

  // Drag the bottom edge down. The wrapper's ResizeObserver reflows xterm and tells the PTY
  // about the new geometry, so this exercises the whole path, not just a CSS height.
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.down();
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2 + 120, { steps: 10 });
  await page.mouse.up();

  await expect
    .poll(async () => wrapper.evaluate((el) => el.getBoundingClientRect().height), {
      timeout: 5_000
    })
    .toBeGreaterThan(before + 50);

  const resized = await wrapper.evaluate((el) => el.getBoundingClientRect().height);

  // The terminal must still work at its new size — a resize that reflows xterm to a size the
  // PTY was never told about is exactly how a full-screen program gets corrupted.
  await focusXterm(page);
  await page.keyboard.type('Write-Output "resized-still-interactive"');
  await page.keyboard.press('Enter');
  await expect
    .poll(() => readXtermContent(page), { timeout: 15_000 })
    .toContain('resized-still-interactive');

  // Switching desktops destroys and rebuilds the component, so the height has to come from
  // the store, not the DOM (`.claude/rules/no-dom-state`).
  await page.locator('.tab-bar .tab').first().click();
  const tabCount = await page.locator('.tab-bar .tab').count();
  if (tabCount > 1) {
    await page.locator('.tab-bar .tab').nth(1).click();
    await page.locator('.tab-bar .tab').first().click();
    await expect(xtermContainer(page)).toBeVisible({ timeout: 15_000 });
    await expect
      .poll(async () => wrapper.evaluate((el) => Math.round(el.getBoundingClientRect().height)), {
        timeout: 5_000
      })
      .toBe(Math.round(resized));
  }

  await focusXterm(page);
  await page.keyboard.type('exit');
  await page.keyboard.press('Enter');
});

test('a running inline terminal fits its output instead of holding the full height', async ({
  localPage: page
}) => {
  test.setTimeout(90_000);

  await textarea(page).fill('/x pwsh -NoProfile');
  await textarea(page).press('Enter');
  await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
  await expect.poll(() => readXtermContent(page), { timeout: 20_000 }).toContain('PS ');

  const wrapper = page.locator('.desktop-content:not(.hidden) .inline-pty');
  const fitted = await wrapper.evaluate((el) => el.getBoundingClientRect().height);
  // A prompt and a banner line are not 500px of output.
  expect(fitted).toBeLessThan(300);

  // Fitting is cosmetic: the PTY keeps the full row count, so the program is never resized.
  const geometry = await readXtermGeometry(page);
  expect(geometry?.rows ?? 0).toBeGreaterThan(15);

  // More output grows the block (growth only, up to the full inline height).
  await focusXterm(page);
  await page.keyboard.type('1..60');
  await page.keyboard.press('Enter');
  await expect
    .poll(async () => wrapper.evaluate((el) => el.getBoundingClientRect().height), { timeout: 15_000 })
    .toBeGreaterThan(fitted + 100);
  expect((await readXtermGeometry(page))?.rows).toBe(geometry?.rows);

  await page.keyboard.type('exit');
  await page.keyboard.press('Enter');
  await expect(activePty(page)).toBeHidden({ timeout: 20_000 });
});
