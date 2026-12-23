// e2e: windows: local shell or ConPTY terminal
/**
 * The console's live list (the console header's count opens it; the live strip that carried it once is gone — nothing
 * renders between the output and the command bar): a running block has a row whose Go brings it back into view, and
 * the row leaves when the block has ended.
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

test.beforeEach(async ({ localPage: page }) => {
  await resetAppState(page);
  // A desktop of its own, with its console in front: the reset keeps whatever shells an earlier spec left on the first
  // one, and with a plain shell in front there is no console header and no live list.
  await addDesktop(page);
  await tabs(page).nth(0).locator('.tab-close').click({ force: true });
  await expect(tabs(page)).toHaveCount(1, { timeout: 10_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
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

// The console's live list (docs/features/cli.md): every live item the console started has a row, in view or not, and
// its Go brings the item into view. The console header's count opens it, and says how many are live.
const countOf = (page: Page) => page.locator(`${ACTIVE} [data-testid="console-header-count"]`);
const listOf = (page: Page) => page.locator(`${ACTIVE} [data-testid="live-list"]`);
async function openList(page: Page) {
  if (!(await listOf(page).isVisible())) await countOf(page).click();
  await expect(listOf(page)).toBeVisible();
}
const rowsOf = (page: Page) => listOf(page).getByRole('listitem');
/** The program's row, by what runs (`pwsh`, or `PowerShell` once the daemon has named it), never by the line typed. */
const programRow = (page: Page) => rowsOf(page).filter({ hasText: /pwsh|PowerShell/ });

test('a running block has a row in the live list that brings it back into view, and goes when it ends', async ({ localPage: page }) => {
  test.setTimeout(120_000);

  const { block, stop } = await startLongTerminal(page);
  await expect(countOf(page)).toContainText('1 live', { timeout: 10_000 });

  // Later output, taller than the viewport; the history follows it and the terminal scrolls away.
  await runCommand(page, '1..300');
  await page.locator(HISTORY).evaluate((el) => { el.scrollTop = el.scrollHeight; });
  await expect(block).not.toBeInViewport({ timeout: 10_000 });
  await openList(page);
  const row = programRow(page);
  await expect(row).toHaveCount(1);

  // Its Go brings the block back.
  await row.getByTestId('live-go').click();
  await expect(block).toBeInViewport({ timeout: 5_000 });

  // End it: nothing live is left, so the count goes. Its Stop is a hover control of the card's header.
  await block.locator('[data-block-header]').hover();
  await stop.click();
  await expect(stop).toHaveCount(0, { timeout: 30_000 });
  await expect(countOf(page)).toHaveCount(0, { timeout: 10_000 });
});

test('another desktop\'s live list never shows this desktop\'s running block', async ({ localPage: page }) => {
  test.setTimeout(150_000);

  await startLongTerminal(page);
  await expect(countOf(page)).toContainText('1 live', { timeout: 10_000 });

  // A second desktop: nothing of desktop 1 live in its console.
  await addDesktop(page, 'local');
  await runCommand(page, '1..300');
  await page.waitForTimeout(500);
  await expect(countOf(page)).toHaveCount(0);

  // Back on desktop 1, its own row is there.
  await tabs(page).nth(0).click();
  await openList(page);
  await expect(programRow(page)).toHaveCount(1, { timeout: 10_000 });
});
