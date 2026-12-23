// e2e: windows: local shell or ConPTY terminal
/**
 * Desktop lifecycle transition tests.
 *
 * Tests scenarios that break during desktop switch transitions:
 * - Commands running during switch (ps.complete message delivery)
 * - Overlay state preservation (Claude chat, file editor)
 * - Rapid switching stability
 * - PTY session survival
 * - Concurrent commands across desktops
 *
 * These tests specifically target bugs that desktop-isolation.spec.ts
 * doesn't catch — it verifies output doesn't leak, but doesn't test
 * that lifecycle transitions preserve state and complete correctly.
 */

import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  executionOutput,
  tabs,
  newTabButton,
  runCommand,
  claudeChat,
  chatMessages,
  chatCloseBtn,
  xtermContainer,
  clickNewDesktop,
} from '../fixtures';
import type { Page } from '@playwright/test';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

// ── Helpers ────────────────────────────────────────────────────────────────

async function createSecondDesktop(page: Page): Promise<void> {
  await clickNewDesktop(page);
  await expect(tabs(page)).toHaveCount(2, { timeout: 10_000 });
  await tabs(page).nth(1).click();
  await expect(tabs(page).nth(1)).toHaveClass(/active/);

  const autocomplete = page.locator('.autocomplete-input');
  if (await autocomplete.isVisible({ timeout: 3_000 }).catch(() => false)) {
    await autocomplete.fill('local');
    await autocomplete.press('Enter');
  }

  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
    timeout: 30_000,
  });
}

function switchTo(page: Page, index: number) {
  return tabs(page).nth(index).click();
}

/**
 * Waits for the command on the desktop the user switched AWAY from to finish there: its output
 * and its idle prompt, in the hidden desktop (inactive desktops stay mounted, App.svelte). That is
 * the completion arriving while nobody is looking at it, which the fixed sleeps here used to give
 * time for and never checked.
 */
async function waitForCompletionAway(page: Page, marker: string): Promise<void> {
  const away = page.locator('.desktop-content.hidden');
  await expect(away, `"${marker}" never completed on the desktop switched away from`)
    .toContainText(marker, { timeout: 15_000 });
  await expect(away.locator('textarea')).toHaveAttribute('placeholder', /Enter command/, { timeout: 5_000 });
}

// ── 1. Command completes correctly after switching away and back ────────

test.describe('Command execution during desktop switch', () => {
  test('slow command completes after switching away and back', async ({ localPage: page }) => {
    // Start a 2-second command on Desktop 1
    await textarea(page).fill('Start-Sleep -Milliseconds 2000; Write-Output "survived-switch"');
    await textarea(page).press('Enter');

    // Verify it's running
    await expect(textarea(page)).toHaveAttribute('placeholder', /Running/, {
      timeout: 5_000,
    });

    // Switch to Desktop 2
    await createSecondDesktop(page);

    // The command finishes while Desktop 1 is hidden (was a 3s sleep).
    await waitForCompletionAway(page, 'survived-switch');

    // Switch back to Desktop 1
    await switchTo(page, 0);

    // Command should have completed — output visible, textarea idle
    await expect(executionOutput(page).last()).toContainText('survived-switch', {
      timeout: 10_000,
    });
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
      timeout: 5_000,
    });
  });

  test('multiple rapid commands all complete (no ps.complete drops)', async ({ localPage: page }) => {
    // Run 5 commands rapidly — if SendAsync races, some ps.complete
    // messages will be dropped and the UI will hang
    for (let i = 1; i <= 5; i++) {
      await runCommand(page, `Write-Output "rapid-${i}"`);
    }

    // All 5 execution blocks should be present
    const blocks = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block');
    await expect(blocks).toHaveCount(5, { timeout: 15_000 });

    // All outputs should be visible.
    //
    // Asserted against the desktop, not against executionOutput(): after five commands that
    // locator matches five output blocks, and toContainText on a multi-match locator is a
    // strict-mode violation — so this failed with a locator error rather than for the reason
    // the test exists, which is a dropped ps.complete.
    const desktop = page.locator('.desktop-content:not(.hidden)');
    for (let i = 1; i <= 5; i++) {
      await expect(desktop).toContainText(`rapid-${i}`);
    }

    // Textarea should be idle (not stuck on "Running...")
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/);
  });

  test('concurrent commands on two desktops both complete', async ({ localPage: page }) => {
    // Start slow command on Desktop 1
    await textarea(page).fill('Start-Sleep -Milliseconds 1500; Write-Output "desktop1-done"');
    await textarea(page).press('Enter');

    // Switch to Desktop 2 and run command
    await createSecondDesktop(page);
    await runCommand(page, 'Write-Output "desktop2-done"');

    // Desktop 2 command should complete normally
    await expect(executionOutput(page).last()).toContainText('desktop2-done');

    // Desktop 1's command finishes while it is hidden (was a 2s sleep).
    await waitForCompletionAway(page, 'desktop1-done');

    // Switch back — Desktop 1 should also be complete
    await switchTo(page, 0);
    await expect(executionOutput(page).last()).toContainText('desktop1-done', {
      timeout: 10_000,
    });
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/);
  });
});

// ── 2. Rapid switching stability ───────────────────────────────────────

test.describe('Rapid desktop switching', () => {
  test('5 rapid switches do not crash or leak state', async ({ localPage: page }) => {
    // Run a command to have some state
    await runCommand(page, 'Write-Output "stability-marker"');

    // Create Desktop 2
    await createSecondDesktop(page);

    // Rapidly switch back and forth 5 times. The short pauses are the switching cadence under
    // test, not a wait for anything.
    for (let i = 0; i < 5; i++) {
      await switchTo(page, 0);
      await page.waitForTimeout(100);
      await switchTo(page, 1);
      await page.waitForTimeout(100);
    }

    // End on Desktop 1
    await switchTo(page, 0);

    // Original output should still be there
    await expect(executionOutput(page)).toContainText('stability-marker', {
      timeout: 5_000,
    });

    // Textarea should be functional
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/);
    await runCommand(page, 'Write-Output "still-working"');
    await expect(executionOutput(page).last()).toContainText('still-working');
  });

  test('rapid switching with running command does not hang', async ({ localPage: page }) => {
    // Start slow command
    await textarea(page).fill('Start-Sleep -Milliseconds 3000; Write-Output "after-rapid"');
    await textarea(page).press('Enter');

    // Create Desktop 2
    await createSecondDesktop(page);

    // Rapidly switch 3 times while command runs (the pauses are the cadence, not a wait)
    for (let i = 0; i < 3; i++) {
      await switchTo(page, 0);
      await page.waitForTimeout(200);
      await switchTo(page, 1);
      await page.waitForTimeout(200);
    }

    // The command finishes while Desktop 1 is hidden (was a 3s sleep).
    await waitForCompletionAway(page, 'after-rapid');

    // Switch to Desktop 1 — should show completed output
    await switchTo(page, 0);
    await expect(executionOutput(page).last()).toContainText('after-rapid', {
      timeout: 10_000,
    });
  });
});

// ── 3. Overlay state preservation ──────────────────────────────────────

test.describe('Overlay state across desktop switch', () => {
  test('Claude chat messages survive desktop switch', async ({ localPage: page }) => {
    // Open Claude
    await textarea(page).fill('/claude test-message-for-switch');
    await textarea(page).press('Enter');

    // Skip only on a missing FIXTURE (backend started without -ClaudeMock). Once the mock is
    // present, the chat not appearing is a failure — "skip if it did not show up" is the pattern
    // that hid the /claude restore path being broken for months.
    test.skip(!process.env.BEAGLE_CLAUDE_PATH, 'BEAGLE_CLAUDE_PATH is not set — start the backend with the mock-claude fixture');
    await expect(claudeChat(page)).toBeVisible({ timeout: 15_000 });

    // Wait for response
    await expect(chatMessages(page)).toContainText('Echo:', { timeout: 20_000 });

    // Switch to Desktop 2
    await createSecondDesktop(page);

    // Switch back to Desktop 1
    await switchTo(page, 0);

    // Claude chat should still be visible with messages
    await expect(claudeChat(page)).toBeVisible({ timeout: 5_000 });
    await expect(chatMessages(page)).toContainText('test-message-for-switch', {
      timeout: 5_000,
    });
  });

  test('no effect_update_depth_exceeded on switch with Claude open', async ({ localPage: page }) => {
    // Open Claude
    await textarea(page).fill('/claude stability-test');
    await textarea(page).press('Enter');

    // Skip only on a missing FIXTURE (backend started without -ClaudeMock). Once the mock is
    // present, the chat not appearing is a failure — "skip if it did not show up" is the pattern
    // that hid the /claude restore path being broken for months.
    test.skip(!process.env.BEAGLE_CLAUDE_PATH, 'BEAGLE_CLAUDE_PATH is not set — start the backend with the mock-claude fixture');
    await expect(claudeChat(page)).toBeVisible({ timeout: 15_000 });

    // Collect console errors
    const errors: string[] = [];
    page.on('console', (msg) => {
      if (msg.type() === 'error') errors.push(msg.text());
    });

    // Switch away and back
    await createSecondDesktop(page);
    await switchTo(page, 0);
    // KEPT: a window in which an effect loop would have to show itself; it asserts an absence.
    await page.waitForTimeout(1000);

    // No Svelte effect loop errors
    const effectErrors = errors.filter((e) =>
      e.includes('effect_update_depth_exceeded')
    );
    expect(effectErrors).toHaveLength(0);
  });
});

// ── 4. PTY session survival ────────────────────────────────────────────

test.describe('PTY sessions across desktop switch', () => {
  test('PTY terminal remains visible after switch away and back', async ({ localPage: page }) => {
    // Open PTY
    await textarea(page).fill('/x pwsh -NoProfile');
    await textarea(page).press('Enter');

    // Gate on a selector that can actually resolve. This waited on `.pty-layer`, which exists
    // nowhere in the frontend, so the wait could only ever time out — and that timeout was fed
    // straight to test.skip. The result: this reported SKIPPED on every run, for 15s, while the
    // behaviour it claims to check went unverified. Exactly the trap the fixtures file already
    // documents for local-session-reattach.spec.ts.
    const ptyVisible = await xtermContainer(page)
      .waitFor({ state: 'visible', timeout: 15_000 })
      .then(() => true)
      .catch(() => false);
    test.skip(!ptyVisible, 'PTY not available');

    // Switch to Desktop 2
    await createSecondDesktop(page);

    // Switch back to Desktop 1
    await switchTo(page, 0);

    // PTY should still be visible
    await expect(xtermContainer(page)).toBeVisible({ timeout: 5_000 });
  });
});

// ── 5. Completion dropdown cleared on switch ───────────────────────────

test.describe('Input state on desktop switch', () => {
  test('textarea content preserved after switch', async ({ localPage: page }) => {
    // Type but don't execute
    await textarea(page).fill('Get-ChildItem');

    // Switch to Desktop 2
    await createSecondDesktop(page);

    // Switch back
    await switchTo(page, 0);

    // Input should be preserved (stored in desktopStore.inputBuffer)
    await expect(textarea(page)).toHaveValue('Get-ChildItem', { timeout: 5_000 });
  });
});

// ── 6. No console errors during normal operation ───────────────────────

test.describe('Console error monitoring', () => {
  test('basic workflow produces no JS errors', async ({ localPage: page }) => {
    const errors: string[] = [];
    page.on('console', (msg) => {
      if (msg.type() === 'error' && !msg.text().includes('WebSocket')) {
        errors.push(msg.text());
      }
    });

    // Normal workflow: run command, create desktop, switch
    await runCommand(page, 'Write-Output "error-check"');
    await createSecondDesktop(page);
    await runCommand(page, 'Write-Output "desktop2-check"');
    await switchTo(page, 0);
    await switchTo(page, 1);
    await switchTo(page, 0);

    // Filter out known noise
    const realErrors = errors.filter(
      (e) =>
        !e.includes('effect_update_depth_exceeded') && // fixed in this session
        !e.includes('WebSocket') && // connection noise
        !e.includes('ResizeObserver') // browser noise
    );

    expect(realErrors).toHaveLength(0);
  });
});
