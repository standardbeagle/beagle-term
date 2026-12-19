/**
 * The live shelf: a running block that scrolls out of view gets a one-line stub pinned above the
 * history, the stub jumps back to it, and it leaves when the block is back in view or has ended.
 *
 * The long-running command is an inline terminal (`/x pwsh … Start-Sleep`): it holds no PowerShell
 * runspace, so the commands that scroll it away run beside it instead of queueing behind it.
 */
import { test, expect } from '../fixtures/shared';
import { addDesktop, resetAppState, runCommand, tabs, textarea } from '../fixtures';
import type { Page } from '@playwright/test';

const ACTIVE = '.desktop-content:not(.hidden)';
const HISTORY = `${ACTIVE} .output-container`;

function encodedPwsh(script: string): string {
  return Buffer.from(script, 'utf16le').toString('base64');
}

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

// The program sleeps for five minutes; the next spec on this worker page must not inherit it.
test.afterEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

/** Start a five-minute inline terminal on the active desktop and wait until it is running. */
async function startLongTerminal(page: Page) {
  await textarea(page).fill(
    `/x pwsh -NoProfile -NoLogo -EncodedCommand ${encodedPwsh("Write-Output 'shelf-marker'; Start-Sleep -Seconds 300")}`
  );
  await textarea(page).press('Enter');
  // By its command: the inset card's header title is a template (project first, #450). Its Stop is a hover control of
  // the card's header (mouse/pen), so the header is hovered first, as a user reaching for it does.
  const block = page.locator(`${ACTIVE} .exec-slot:not(.parked) .execution-block[data-command*="EncodedCommand"]`);
  const stop = block.locator('[data-testid="execution-stop"]');
  await expect(block.locator('.xterm')).toBeVisible({ timeout: 30_000 });
  await block.locator('[data-block-header]').hover();
  await expect(stop).toBeVisible({ timeout: 30_000 });
  return { block, stop };
}

const shelfOf = (page: Page) => page.locator(`${ACTIVE} [data-testid="live-shelf"]`);

test('a running block scrolled out of view gets a stub that jumps back to it, and goes when it ends', async ({ localPage: page }) => {
  test.setTimeout(120_000);

  const { block, stop } = await startLongTerminal(page);
  const shelf = shelfOf(page);
  const stub = shelf.locator('[data-testid="live-shelf-stub"]');
  // In view: no stub, and the empty shelf is not in the page at all.
  await expect(shelf).toHaveCount(0);

  // Later output, taller than the viewport; the history follows it and the terminal scrolls away.
  await runCommand(page, '1..300');
  await expect(block).not.toBeInViewport({ timeout: 10_000 });

  await expect(stub).toHaveCount(1, { timeout: 10_000 });
  await expect(stub).toContainText('/x pwsh');
  await expect(stub).toHaveAttribute('aria-label', /^Jump to \/x pwsh/);
  // The last line is the daemon's screen preview, pulled every 2s.
  await expect(stub).toContainText('shelf-marker', { timeout: 20_000 });

  // The jump brings the block back, and a block in view has no stub.
  await stub.click();
  await expect(block).toBeInViewport({ timeout: 5_000 });
  await expect(stub).toHaveCount(0, { timeout: 5_000 });

  // End it, then scroll it away again: an ended block is not live, so no stub returns.
  await block.locator('[data-block-header]').hover();
  await stop.click();
  await expect(stop).toHaveCount(0, { timeout: 30_000 });
  await page.locator(HISTORY).evaluate((el) => { el.scrollTop = el.scrollHeight; });
  await expect(block).not.toBeInViewport({ timeout: 5_000 });
  // Give the observer a frame to report before asserting the absence.
  await page.waitForTimeout(500);
  await expect(shelf).toHaveCount(0);
});

test('another desktop\'s shelf never shows this desktop\'s running block', async ({ localPage: page }) => {
  test.setTimeout(150_000);

  const { block } = await startLongTerminal(page);
  await runCommand(page, '1..300');
  await expect(block).not.toBeInViewport({ timeout: 10_000 });
  await expect(shelfOf(page).locator('[data-testid="live-shelf-stub"]')).toHaveCount(1, { timeout: 10_000 });

  // A second desktop, with its own history scrolled the same way: nothing of desktop 1 on its shelf.
  await addDesktop(page, 'local');
  await runCommand(page, '1..300');
  await page.waitForTimeout(500);
  await expect(shelfOf(page)).toHaveCount(0);

  // Back on desktop 1 (its history scrolled to the bottom again, in case the hidden desktop's
  // scroll offset was not kept), its own stub is there.
  await tabs(page).nth(0).click();
  await expect(page.locator(HISTORY)).toBeVisible();
  await page.locator(HISTORY).evaluate((el) => { el.scrollTop = el.scrollHeight; });
  await expect(block).not.toBeInViewport({ timeout: 5_000 });
  await expect(shelfOf(page).locator('[data-testid="live-shelf-stub"]')).toContainText('/x pwsh', { timeout: 10_000 });
});
