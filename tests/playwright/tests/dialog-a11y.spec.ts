// e2e: windows: Linux headless rendering fails axe color-contrast (Linux tier run 2026-12-13)
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { AxeBuilder } from '@axe-core/playwright';
import { resetAppState, checkSshFixture, dropPasswordHostConnection, statusMenu, waitForSession } from '../fixtures';

/**
 * The modal dialogs are plain <div role="dialog"> with a shared focusTrap action — these prove
 * in a REAL browser what the happy-dom component test (dialog-a11y.test.ts) cannot: axe with
 * real layout, and native Tab/Shift+Tab navigation never leaving the dialog. Covers the three
 * review-gated dialogs: the connection picker popup, the auth prompt, and the replace-server
 * confirmation.
 */
test.describe.configure({ mode: 'serial' });

async function axeClean(page: Page, selector: string): Promise<void> {
  const results = await new AxeBuilder({ page }).include(selector).analyze();
  expect(results.violations.map((v) => v.id)).toEqual([]);
}

async function activeElementInside(page: Page, selector: string): Promise<boolean> {
  return page.evaluate(
    (sel) => {
      const dialog = document.querySelector(sel);
      return dialog !== null && dialog.contains(document.activeElement);
    },
    selector
  );
}

/**
 * Tab from the last focusable wraps to the first; Shift+Tab from the first wraps to the last;
 * and a full lap of Tabs never lands outside the dialog.
 */
async function expectTabCyclesWithin(page: Page, selector: string): Promise<void> {
  const dialog = page.locator(selector);
  const focusables = dialog.locator('button:not([disabled]), input:not([disabled])');
  const count = await focusables.count();
  expect(count).toBeGreaterThan(0);

  const first = focusables.first();
  const last = focusables.nth(count - 1);

  await last.focus();
  await page.keyboard.press('Tab');
  await expect(first).toBeFocused();

  await page.keyboard.press('Shift+Tab');
  await expect(last).toBeFocused();

  for (let i = 0; i < count + 2; i++) await page.keyboard.press('Tab');
  expect(await activeElementInside(page, selector)).toBe(true);

  // Focus landing on the tabindex=-1 container itself (a click on non-focusable text does
  // this) must wrap INTO the dialog in BOTH directions, not out to the page behind it.
  await page.locator(selector).focus();
  await page.keyboard.press('Tab');
  await expect(first).toBeFocused();
  await page.locator(selector).focus();
  await page.keyboard.press('Shift+Tab');
  await expect(last).toBeFocused();
}

test.describe('dialog accessibility', () => {
  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
  });

  test('connection picker popup: named, axe-clean, Tab stays inside', async ({ localPage: page }) => {
    // The status bar's New session… opens the popup (it is suppressed on an empty desktop, and
    // localPage carries a live session). Shift+Alt+N no longer does: with one CLI per desktop it
    // opens a terminal pane beside the CLI, and the picker only on a desktop with no CLI.
    await statusMenu(page, 'new');
    const dialog = page.getByRole('dialog', { name: 'Connection picker' });
    await expect(dialog).toBeVisible();

    await axeClean(page, '.popup-container');
    await expectTabCyclesWithin(page, '.popup-container');
    await page.keyboard.press('Escape');
    await expect(dialog).toBeHidden();
  });

  test('auth prompt: named, axe-clean, Tab stays inside', async ({ browser, localPage }) => {
    const fixtureUp = (await checkSshFixture()) && (await checkSshPort(2223));
    test.skip(!fixtureUp, 'SSH password fixture not running (tman fixtures)');
    test.setTimeout(90_000);

    // A connection an earlier spec left open would be used again, and nothing would be asked.
    await dropPasswordHostConnection(localPage);
    const context = await browser.newContext();
    const page = await context.newPage();
    try {
      await waitForSession(page, '/?auto-session');
      // Opened as the user's own act, which a host just disconnected needs, and for no desktop: one left on this host
      // would be restored by every page that loads after it, asking for the password again.
      await page.evaluate(async () => {
        const sm = (await import('/src/lib/stores/session-manager.svelte.ts' as string)) as {
          sessionManagerStore: {
            createSessionManager(kind: string, uri: string, cwd: undefined, key: unknown, opts: { byUser: boolean }): Promise<unknown>;
          };
          EPHEMERAL_SESSION: symbol;
        };
        // Cancelled below, so it ends as a failure.
        sm.sessionManagerStore
          .createSessionManager('ssh', 'workspace://testuser@beagle-test-ssh-password', undefined, sm.EPHEMERAL_SESSION, { byUser: true })
          .catch(() => {});
      });
      // The dialog appears before the connect completes: we never answer it.
      const dialog = page.getByRole('dialog', { name: 'Authentication required' });
      await expect(dialog).toBeVisible({ timeout: 30_000 });

      await axeClean(page, '.overlay:has(.auth-card)');
      await expectTabCyclesWithin(page, '.overlay:has(.auth-card)');

      await dialog.locator('.cancel-btn').click();
      await expect(dialog).toBeHidden();
    } finally {
      await context.close();
    }
  });

  test('replace-server confirmation: named, axe-clean, Tab stays inside', async ({ localPage: page }) => {
    // The dialog's only trigger is the backend's auth:confirm-required. Staging a real version
    // mismatch needs a fixture running an old daemon; the store the message feeds is a module
    // singleton, so drive it through the dev server's own module graph — the same instance the
    // app reads.
    await page.evaluate(async () => {
      const mod = (await import('/src/lib/stores/server-replace-prompt.svelte.ts' as string)) as {
        serverReplacePromptStore: { request(prompt: Record<string, unknown>): void };
      };
      mod.serverReplacePromptStore.request({
        requestId: 'e2e-replace-1',
        connectionKey: 'ssh://fixture',
        localVersion: '2.0',
        remoteVersion: '1.0',
        prompt: 'Replace the session server?',
        question: 'VersionMismatch',
        timeoutMs: 60_000,
      });
    });
    const dialog = page.getByRole('dialog', { name: 'Replace session server' });
    await expect(dialog).toBeVisible();

    await axeClean(page, '.overlay:has(.confirm-card)');
    await expectTabCyclesWithin(page, '.overlay:has(.confirm-card)');

    await page.keyboard.press('Escape');
    await expect(dialog).toBeHidden();
  });
});

/** Copy of ssh-pty.spec.ts's probe: Docker runs inside WSL on Windows. */
async function checkSshPort(port: number): Promise<boolean> {
  try {
    const { execSync } = await import('child_process');
    if (process.platform === 'win32') {
      execSync(
        `wsl bash -c "timeout 2 bash -c 'echo > /dev/tcp/localhost/${port}' 2>/dev/null"`,
        { stdio: 'ignore' }
      );
    } else {
      execSync(`timeout 2 bash -c 'echo > /dev/tcp/localhost/${port}'`, { stdio: 'ignore' });
    }
    return true;
  } catch {
    return false;
  }
}
