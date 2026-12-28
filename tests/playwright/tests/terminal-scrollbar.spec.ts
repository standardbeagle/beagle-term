// e2e: linux
import { test, expect } from '../fixtures/shared';
import type { Locator, Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeDockedProcesses, resetAppState, textarea } from '../fixtures/index';

/**
 * A live terminal with history to scroll shows a scrollbar before anyone points at it, and dragging it scrolls.
 *
 * xterm has no public option for that: keepScrollbarVisible (xterm-scrollbar.ts) sets a private field of its viewport
 * and gives up in silence when a later xterm moves it. Its unit test has a stand-in for xterm, so only this sees that.
 */

const ACTIVE = '.desktop-content:not(.hidden)';

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test.afterEach(async ({ localPage }) => {
  await closeDockedProcesses(localPage);
});

/** The bar as it is drawn, and where the terminal is scrolled to. `kept`: xterm shows it for good, not for a hover or a scroll. */
async function scrollbar(terminal: Locator) {
  return terminal.evaluate((root) => {
    const xterm = root.querySelector('.xterm') as HTMLElement & {
      __beagleXterm?: { buffer: { active: { viewportY: number; baseY: number } } };
    };
    const bar = root.querySelector<HTMLElement>('.xterm-scrollable-element > .scrollbar.vertical')!;
    const slider = bar.querySelector<HTMLElement>('.slider')!;
    const track = bar.getBoundingClientRect(), s = slider.getBoundingClientRect();
    const x = s.x + s.width / 2, y = s.y + s.height / 2;
    const { viewportY, baseY } = xterm.__beagleXterm!.buffer.active;
    return {
      kept: bar.classList.contains('visible'), opacity: Number(getComputedStyle(bar).opacity), x, y, top: track.y,
      reachable: document.elementFromPoint(x, y) === slider, viewportY, baseY
    };
  });
}

async function expectBarThatDrags(page: Page, terminal: Locator, where: string): Promise<void> {
  // Off the terminal: the bar must be there without a hover, which would show it by itself.
  await page.mouse.move(1, 1);
  await expect
    .poll(async () => {
      const { kept, opacity, reachable, viewportY, baseY } = await scrollbar(terminal);
      return { kept, opacity, reachable, atTheEnd: viewportY === baseY };
    }, { timeout: 5_000, message: `${where}: the bar is shown, and nothing covers it` })
    .toEqual({ kept: true, opacity: 1, reachable: true, atTheEnd: true });

  const before = await scrollbar(terminal);
  await page.mouse.move(before.x, before.y);
  await page.mouse.down();
  await page.mouse.move(before.x, before.top - 50, { steps: 10 });
  await page.mouse.up();
  await expect
    .poll(async () => (await scrollbar(terminal)).viewportY, { timeout: 5_000, message: `${where}: dragging scrolls` })
    .toBeLessThan(before.baseY / 2);
}

test('a live terminal with history shows a scrollbar that can be dragged, inline and full screen', async ({
  localPage: page
}) => {
  test.setTimeout(120_000);
  const token = randomUUID().slice(0, 8);
  // Prints on the normal screen, then stays until `q`: a finished block is text, without xterm's bar.
  const script =
    `1..2000 | ForEach-Object { 'line ' + $_ }; Write-Output ('sb-ready-' + '${token}');` +
    "while ($true) { $k = [Console]::ReadKey($true); if ($k.KeyChar -eq 'q') { break } }";
  await textarea(page).fill(`/x pwsh -NoProfile -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
  await textarea(page).press('Enter');

  const ready = page
    .locator(`${ACTIVE} .exec-slot:not(.parked) .execution-block`)
    .filter({ has: page.locator('.inline-pty:not(.exited)', { hasText: `sb-ready-${token}` }) });
  await expect(ready).toBeVisible({ timeout: 30_000 });
  // By its id from here on: scrolling takes the text out of the page.
  const block = page.locator(`${ACTIVE} .execution-block[data-execution-id="${await ready.getAttribute('data-execution-id')}"]`);
  const terminal = block.locator('.inline-pty:not(.exited)');
  await expect.poll(async () => (await scrollbar(terminal)).baseY, { timeout: 15_000 }).toBeGreaterThan(500);
  await expectBarThatDrags(page, terminal, 'inline');

  const size = block.locator('[data-action="fullscreen"]').first();
  await size.click();
  await expect(size).toHaveText(/Standard/, { timeout: 5_000 });
  await terminal.evaluate((root) => {
    (root.querySelector('.xterm') as HTMLElement & { __beagleXterm?: { scrollToBottom(): void } })
      .__beagleXterm!.scrollToBottom();
  });
  await expectBarThatDrags(page, terminal, 'full screen');

  await size.click();
  await terminal.locator('.xterm').click({ position: { x: 20, y: 6 } });
  await page.keyboard.press('q');
  await expect(terminal).toHaveCount(0, { timeout: 15_000 });
});
