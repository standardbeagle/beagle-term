// e2e: windows: local shell or ConPTY terminal
/**
 * Two regressions with the same shape: a DISPLAY change (which process tab is in front, whether
 * a desktop is a tab) was being treated as a LIFETIME change (kill the PTY, close the agent).
 *
 *  1. Switching process tabs within one desktop unmounted the inline terminal and killed the
 *     PTY. A unique marker written before the switch cannot survive a killed+respawned pwsh.
 *  2. Detaching a desktop (the tab close) closed its /claude agent and forgot its attachment
 *     row, so reattaching from the sidebar's Detached list brought back an empty desktop.
 */

import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import {
  resetAppState,
  textarea,
  tabs,
  newTabButton,
  desktopSidebar,
  xtermContainer,
  claudeChat,
  chatMessages,
  focusXterm,
  readXtermContent,
  clickNewDesktop, statusMenu
} from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');

/**
 * Add a second process to the ACTIVE desktop (not a second desktop) — the same path
 * dock.spec.ts uses. The taskbar only renders once a desktop has more than one process.
 */
async function addSecondProcess(page: Page): Promise<void> {
  const before = await processTabs(page).count();
  await statusMenu(page, 'new');

  const autocomplete = page.locator('.autocomplete-input');
  await expect(autocomplete).toBeVisible({ timeout: 5_000 });
  await autocomplete.fill('local');
  // Click the entry rather than pressing Enter: with an empty filter list Enter falls
  // through to onRunCommand and executes "local" as a shell command instead.
  await page.locator('.autocomplete-item').first().click();

  await expect(processTabs(page)).toHaveCount(Math.max(before + 1, 2), { timeout: 30_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
}

test('inline PTY survives switching PowerShell tabs within the same desktop', async ({ localPage: page }) => {
  const marker = 'beagle-proc-tab-marker-4e7b2';

  await textarea(page).fill('/x pwsh -NoProfile');
  await textarea(page).press('Enter');
  await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
  await expect(xtermContainer(page)).toContainText('PS', { timeout: 15_000 });

  // Write a unique marker into THIS pwsh session's scrollback.
  await focusXterm(page);
  await page.keyboard.type(`Write-Output "${marker}"`);
  await page.keyboard.press('Enter');
  await expect.poll(() => readXtermContent(page), { timeout: 15_000 }).toContain(marker);

  // Which process tab holds this terminal. Not necessarily the first: resetAppState prunes extra
  // desktops, not extra processes, so a spec run before this one (dock.spec) can leave its own
  // PowerShell processes ahead of ours. The taskbar is absent while there is only one process.
  const ownTab = await processTabs(page).evaluateAll((els) =>
    Math.max(0, els.findIndex((el) => el.classList.contains('active'))));

  // A second PowerShell process on the SAME desktop takes the foreground.
  await addSecondProcess(page);
  const count = await processTabs(page).count();
  await expect(processTabs(page).nth(count - 1)).toHaveClass(/foreground/);

  // Back to the first process tab: the terminal must come back with its buffer intact.
  await processTabs(page).nth(ownTab).click();
  await expect(processTabs(page).nth(ownTab)).toHaveClass(/foreground/, { timeout: 5_000 });
  await expect(xtermContainer(page)).toBeVisible({ timeout: 5_000 });

  // A killed+respawned pwsh would have a fresh buffer — a new prompt and no marker.
  await expect.poll(() => readXtermContent(page), { timeout: 10_000 }).toContain(marker);

  // And the SAME session must still be live: a follow-up command joins the original
  // marker in one continuous buffer.
  const liveMarker = 'beagle-proc-tab-alive-4e7b2';
  await focusXterm(page);
  await page.keyboard.type(`Write-Output "${liveMarker}"`);
  await page.keyboard.press('Enter');
  await expect.poll(() => readXtermContent(page), { timeout: 15_000 }).toContain(liveMarker);

  const content = await readXtermContent(page);
  expect(content).toContain(marker);
  expect(content).toContain(liveMarker);
});

test('detaching a desktop keeps its /claude chat, and reattach shows it', async ({ localPage: page }) => {
  const message = 'test-message-for-detach';

  // The only legitimate skip is a missing FIXTURE. playwright.config.ts sets BEAGLE_CLAUDE_PATH
  // to the mock for the backend it starts and for every worker; a hand-started backend must be
  // launched with -ClaudeMock (the backend-e2e alias does). Once the fixture is present, the chat
  // NOT appearing is the defect this spec exists to catch — turning it into a skip is how the
  // /claude restore path reported green for months while broken.
  test.skip(!process.env.BEAGLE_CLAUDE_PATH, 'BEAGLE_CLAUDE_PATH is not set — start the backend with the mock-claude fixture');

  await textarea(page).fill(`/claude ${message}`);
  await textarea(page).press('Enter');
  await expect(claudeChat(page)).toBeVisible({ timeout: 15_000 });
  await expect(chatMessages(page)).toContainText('Echo:', { timeout: 20_000 });

  // The tab close is only offered when another desktop exists, so make one. Creating it
  // also activates it, which leaves the /claude desktop at index 0.
  const chatTab = tabs(page).nth(0);
  const chatDesktopName = (await chatTab.locator('.tab-name').textContent())?.trim() ?? '';
  expect(chatDesktopName).not.toBe('');
  await clickNewDesktop(page);
  await expect(tabs(page)).toHaveCount(2, { timeout: 10_000 });

  // The Detached list is persisted per instance, so count relative to what is already there
  // (resetAppState shuts leftovers down, but this must not depend on that).
  const detachedItems = desktopSidebar(page).locator('.detached-list .detached-item');
  const detachedBefore = await detachedItems.count();

  // Close = detach. The card's close control is a mouse-only span (onmousedown), which is why
  // every spec that closes a tab hovers and force-clicks it.
  await chatTab.hover();
  await chatTab.locator('.tab-close').click({ force: true });
  await expect(tabs(page)).toHaveCount(1, { timeout: 5_000 });

  // It moved to the sidebar's Detached list rather than vanishing.
  await expect(detachedItems).toHaveCount(detachedBefore + 1, { timeout: 10_000 });
  const ours = detachedItems.filter({ hasText: chatDesktopName }).first();
  await expect(ours).toBeVisible();

  // Bring it back whole.
  await ours.getByRole('button', { name: /^Reattach / }).click();
  await expect(tabs(page)).toHaveCount(2, { timeout: 10_000 });
  await expect(detachedItems).toHaveCount(detachedBefore, { timeout: 10_000 });

  // The layout broadcast decides where the tab lands, so find it by name rather than index.
  const reattachedTab = tabs(page).filter({ hasText: chatDesktopName }).first();
  await reattachedTab.click();
  await expect(reattachedTab).toHaveClass(/active/, { timeout: 5_000 });

  // Not an empty or closed chat: the earlier exchange is still there.
  await expect(claudeChat(page)).toBeVisible({ timeout: 15_000 });
  await expect(chatMessages(page)).toContainText(message, { timeout: 15_000 });
  await expect(chatMessages(page)).toContainText('Echo:', { timeout: 15_000 });
});
