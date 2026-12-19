/**
 * The console's live strip (it replaced the live shelf there): a running block has a chip that brings it
 * back into view, and the chip leaves when the block has ended.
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

// The console's live strip (docs/features/cli.md, Decision 3) replaced its live shelf: every live item the console
// started has a chip, in view or not, and activating it brings the item into view.
const stripOf = (page: Page) => page.locator(`${ACTIVE} [data-testid="live-strip"]`);
const chipsOf = (page: Page) => stripOf(page).locator('[data-testid="strip-chip"], [data-testid="strip-needs-you"]');

test('a running block has a chip in the strip that brings it back into view, and goes when it ends', async ({ localPage: page }) => {
  test.setTimeout(120_000);

  const { block, stop } = await startLongTerminal(page);
  const chip = chipsOf(page).filter({ hasText: '/x pwsh' });
  await expect(chip).toHaveCount(1, { timeout: 10_000 });
  await expect(stripOf(page).getByTestId('strip-count')).toContainText('1 live');

  // Later output, taller than the viewport; the history follows it and the terminal scrolls away.
  await runCommand(page, '1..300');
  await page.locator(HISTORY).evaluate((el) => { el.scrollTop = el.scrollHeight; });
  await expect(block).not.toBeInViewport({ timeout: 10_000 });
  await expect(chip).toHaveCount(1);

  // The chip brings the block back.
  await chip.click();
  await expect(block).toBeInViewport({ timeout: 5_000 });

  // End it: nothing live is left, so the strip goes. Its Stop is a hover control of the card's header.
  await block.locator('[data-block-header]').hover();
  await stop.click();
  await expect(stop).toHaveCount(0, { timeout: 30_000 });
  await expect(stripOf(page)).toHaveCount(0, { timeout: 10_000 });
});

test('another desktop\'s strip never shows this desktop\'s running block', async ({ localPage: page }) => {
  test.setTimeout(150_000);

  await startLongTerminal(page);
  await expect(chipsOf(page).filter({ hasText: '/x pwsh' })).toHaveCount(1, { timeout: 10_000 });

  // A second desktop: nothing of desktop 1 in its strip.
  await addDesktop(page, 'local');
  await runCommand(page, '1..300');
  await page.waitForTimeout(500);
  await expect(chipsOf(page)).toHaveCount(0);

  // Back on desktop 1, its own chip is there.
  await tabs(page).nth(0).click();
  await expect(chipsOf(page).filter({ hasText: '/x pwsh' })).toHaveCount(1, { timeout: 10_000 });
});
