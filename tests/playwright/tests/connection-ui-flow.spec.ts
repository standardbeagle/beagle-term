/**
 * Tests the actual user-facing connection flow: open empty desktop →
 * type connection URI → wait for session to become ready.
 *
 * All other connection tests use /?auto-session=uri which bypasses the
 * ConnectionAutocomplete UI. These tests exercise what the user actually does.
 */

import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '@playwright/test';
import {
  waitForSession,
  resetAppState,
  textarea,
  autocompleteInput,
  clickNewDesktop,
  runCommand,
  assertTextOutput,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  checkSshFixture,
  checkWorkspaceServer,
  closeAllSessions,
  isWindows,
} from '../fixtures';

test.describe.configure({ mode: 'serial' });

// ── Local connection via UI ────────────────────────────────────────────────────
//
// Simulates: user opens app → empty desktop shows connection picker →
// user types local → waits for session to be ready.

test.describe('Local connection via connection picker UI', () => {
  test('empty desktop → type local → session becomes ready', async ({ browser }) => {
    test.setTimeout(60_000);

    await closeAllSessions();
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      await page.goto('/');
      await expect(autocompleteInput(page)).toBeVisible({ timeout: 10_000 });

      await autocompleteInput(page).fill('local');
      await autocompleteInput(page).press('Enter');

      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
        timeout: 45_000,
      });
      await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });

      await runCommand(page, "'local-ui-flow-ok'");
      await expect(page.locator('.error-message')).toHaveCount(0);
      await assertTextOutput(page, 'local-ui-flow-ok');
    } finally {
      await context.close();
    }
  });

  test('new desktop tab → type local → desktops stay isolated', async ({ browser }) => {
    test.setTimeout(60_000);

    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      await waitForSession(page, '/?auto-session');
      await runCommand(page, "'local-desktop-one'");
      await assertTextOutput(page, 'local-desktop-one');

      await clickNewDesktop(page);
      await expect(autocompleteInput(page)).toBeVisible({ timeout: 10_000 });
      await autocompleteInput(page).fill('local');
      await autocompleteInput(page).press('Enter');

      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
        timeout: 45_000,
      });
      await runCommand(page, "'local-desktop-two'");
      await assertTextOutput(page, 'local-desktop-two');

      const activeDesktopText = await page.locator('.desktop-content:not(.hidden)').innerText();
      expect(activeDesktopText).toContain('local-desktop-two');
      expect(activeDesktopText).not.toContain('local-desktop-one');

      await page.locator('.tab-bar .tab').first().click();
      const firstDesktopText = await page.locator('.desktop-content:not(.hidden)').innerText();
      expect(firstDesktopText).toContain('local-desktop-one');
      expect(firstDesktopText).not.toContain('local-desktop-two');
    } finally {
      await context.close();
    }
  });
});

// ── WSL connection via UI ─────────────────────────────────────────────────────
//
// Simulates: user opens app → empty desktop shows connection picker →
// user types wsl://<distro> → waits for session to be ready.

test.describe('WSL connection via connection picker UI', () => {
  let distro: string | null = null;
  let wslAvailable = false;
  let sessionServerDeployed = false;

  test.beforeAll(async () => {
    if (!isWindows) return;
    wslAvailable = await checkWslFixture();
    if (wslAvailable) distro = await getDefaultWslDistro();
    sessionServerDeployed = await checkWslSessionServer();
  });

  function skipIfUnavailable() {
    if (!isWindows) {
      test.skip(true, 'WSL tests only run on Windows');
      return true;
    }
    if (!wslAvailable || !distro) {
      test.skip(true, 'WSL not available or no distros with pwsh installed');
      return true;
    }
    if (!sessionServerDeployed) {
      test.skip(true, 'WSL session server not deployed (run scripts/deploy-dev-session-server.sh)');
      return true;
    }
    return false;
  }

  test('empty desktop → type wsl URI → session becomes ready', async ({ browser }) => {
    test.setTimeout(120_000);
    if (skipIfUnavailable()) return;

    await closeAllSessions();
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      // Navigate with no auto-session — should show empty desktop with connection picker
      await page.goto('/');

      // The connection picker autocomplete input should be visible
      await expect(autocompleteInput(page)).toBeVisible({ timeout: 10_000 });

      // Type the WSL URI directly into the connection picker
      await autocompleteInput(page).fill(`wsl://${distro}`);
      await autocompleteInput(page).press('Enter');

      // The placeholder should show connection progress steps (not "Enter command" yet)
      // then eventually reach "Enter command" when the session is ready.
      // This is the critical path: it catches the "session bridge not available" failure.
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
        timeout: 90_000,
      });
      await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });

      // Run a command to prove the session is actually functional
      await runCommand(page, 'Get-Location');
      await expect(page.locator('.error-message')).toHaveCount(0);
      await assertTextOutput(page, /\//);
    } finally {
      await context.close();
    }
  });

  test('new desktop tab → type wsl URI → session becomes ready', async ({ browser }) => {
    test.setTimeout(120_000);
    if (skipIfUnavailable()) return;

    // Start with a local session on the first desktop
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      await waitForSession(page, '/?auto-session');

      // Add a new desktop tab — it starts empty with the connection picker
      await clickNewDesktop(page);
      await expect(autocompleteInput(page)).toBeVisible({ timeout: 10_000 });

      // Type WSL URI in the connection picker
      await autocompleteInput(page).fill(`wsl://${distro}`);
      await autocompleteInput(page).press('Enter');

      // Wait for connection to succeed on this new desktop
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
        timeout: 90_000,
      });
      await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });

      // Run a command to verify the session works
      await runCommand(page, "'wsl-ui-flow-ok'");
      await expect(page.locator('.error-message')).toHaveCount(0);
      await assertTextOutput(page, 'wsl-ui-flow-ok');
    } finally {
      await context.close();
    }
  });

  test('connection progress steps appear in placeholder during WSL bootstrap', async ({ browser }) => {
    test.setTimeout(120_000);
    if (skipIfUnavailable()) return;

    await closeAllSessions();
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      await page.goto('/');
      await expect(autocompleteInput(page)).toBeVisible({ timeout: 10_000 });

      // Record EVERY placeholder the terminal input takes, in the page. This used to poll every
      // 200ms from the test, which a warm connect (the bridge to this host already up from an
      // earlier spec in the same batch) finished between two samples of — it saw nothing at all
      // and failed for a UI that had shown its progress perfectly well.
      await page.evaluate(() => {
        const seen: string[] = [];
        (window as unknown as { __placeholders: string[] }).__placeholders = seen;
        const record = () => {
          for (const t of document.querySelectorAll<HTMLTextAreaElement>('.command-input textarea')) {
            const ph = t.getAttribute('placeholder');
            if (ph && !seen.includes(ph)) seen.push(ph);
          }
        };
        new MutationObserver(record).observe(document.body, {
          subtree: true, childList: true, attributes: true, attributeFilter: ['placeholder'],
        });
        record();
      });

      await autocompleteInput(page).fill(`wsl://${distro}`);
      await autocompleteInput(page).press('Enter');

      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
        timeout: 90_000,
      });
      const progressSteps = await page.evaluate(
        () => (window as unknown as { __placeholders: string[] }).__placeholders);

      // We should have seen at least one step message (e.g. "Probing WSL environment...",
      // "Deploying session server...", "Opening session bridge...") before "Enter command".
      // This catches regressions where the connection UI goes straight from nothing to ready
      // without showing any progress to the user.
      const stepsSeen = progressSteps.filter(
        (p) => p && !p.includes('Enter command') && p.trim() !== ''
      );
      expect(
        stepsSeen.length,
        `Expected to see connection progress steps in placeholder, got: ${JSON.stringify(progressSteps)}`
      ).toBeGreaterThan(0);
    } finally {
      await context.close();
    }
  });
});

// ── SSH connection via UI ─────────────────────────────────────────────────────

test.describe('SSH connection via connection picker UI', () => {
  let sshAvailable = false;
  let workspaceServerDeployed = false;

  test.beforeAll(async () => {
    sshAvailable = await checkSshFixture();
    if (sshAvailable) workspaceServerDeployed = await checkWorkspaceServer();
  });

  function skipIfUnavailable() {
    if (!sshAvailable) {
      test.skip(true, 'SSH fixture not running (cd tests/playwright/fixtures/ssh && ./setup.sh)');
      return true;
    }
    if (!workspaceServerDeployed) {
      test.skip(true, 'Workspace server not deployed in SSH fixture');
      return true;
    }
    return false;
  }

  test('empty desktop → type workspace URI → session becomes ready', async ({ browser }) => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await closeAllSessions();
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      await page.goto('/');
      await expect(autocompleteInput(page)).toBeVisible({ timeout: 10_000 });

      await autocompleteInput(page).fill('workspace://testuser@beagle-test-ssh');
      await autocompleteInput(page).press('Enter');

      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
        timeout: 45_000,
      });
      await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });

      await runCommand(page, 'Get-Location');
      await expect(page.locator('.error-message')).toHaveCount(0);
      await assertTextOutput(page, /\//);
    } finally {
      await context.close();
    }
  });

  test('new desktop tab → type workspace URI → session becomes ready', async ({ browser }) => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      await waitForSession(page, '/?auto-session');

      await clickNewDesktop(page);
      await expect(autocompleteInput(page)).toBeVisible({ timeout: 10_000 });

      await autocompleteInput(page).fill('workspace://testuser@beagle-test-ssh');
      await autocompleteInput(page).press('Enter');

      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
        timeout: 45_000,
      });
      await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });

      await runCommand(page, "'ssh-ui-flow-ok'");
      await assertTextOutput(page, 'ssh-ui-flow-ok');
    } finally {
      await context.close();
    }
  });

  test('connection failure shows error in placeholder, not generic crash', async ({ browser }) => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await closeAllSessions();
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      await page.goto('/');
      await expect(autocompleteInput(page)).toBeVisible({ timeout: 10_000 });

      // Use an unreachable host — should fail with a specific error, not hang or crash
      await autocompleteInput(page).fill('workspace://testuser@192.0.2.1');
      await autocompleteInput(page).press('Enter');

      // Either the placeholder shows an error message, or a toast appears, or
      // the textarea shows an error attribute. Any of these is acceptable.
      // What's NOT acceptable: staying on "Connecting..." forever.
      const errorAppeared = await Promise.race([
        // Error in placeholder
        page.locator(`[placeholder*="failed"], [placeholder*="error"], [placeholder*="Connection"]`)
          .waitFor({ state: 'visible', timeout: 45_000 })
          .then(() => true),
        // Error toast
        page.locator('.toast-error, .notification-error, [class*="error"]')
          .first()
          .waitFor({ state: 'visible', timeout: 45_000 })
          .then(() => true),
        // Alert dialog
        new Promise<boolean>((resolve) => {
          page.on('dialog', (d) => { d.dismiss(); resolve(true); });
        }),
      ]).catch(() => false);

      expect(errorAppeared, 'Expected connection failure to surface a visible error').toBe(true);
    } finally {
      await context.close();
    }
  });
});
