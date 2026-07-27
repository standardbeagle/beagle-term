/**
 * Regression guard for the frontend fix in task
 * "Prevent killProcess from disposing a session manager shared by other processes".
 *
 * Remote (WSL/SSH) session managers are SHARED per connectionUri: opening a second
 * session to the same `wsl://<distro>` reattaches and returns the SAME
 * sessionManagerId. The buggy `killProcess` unconditionally sent `sm:disconnect`
 * for that shared id, disposing the daemon runspace out from under the surviving
 * process. The fix only sends `sm:disconnect` when the killed process is the LAST
 * one using that sessionManagerId.
 *
 * This test stands up two WSL desktops on the same distro (shared SM), kills one
 * desktop's foreground process via the Shift+Alt+K keybinding (the UI path that
 * routes through the guarded frontend `killProcess`), then proves the other
 * desktop's WSL runspace still executes. On the unfixed code, the survivor's
 * `echo survivor-ok` would fail/hang because its runspace was disposed.
 *
 * Skip policy (project rule): WSL genuinely absent → visible skip. WSL present but
 * the connection fails → let the test FAIL (no try/catch swallowing).
 */

import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  executionOutput,
  runCommand,
  tabs,
  newTabButton,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
} from '../fixtures';
import type { Page } from '@playwright/test';

const isWindows = process.platform === 'win32';

test.describe.configure({ mode: 'serial' });

/**
 * Add a new desktop (tab) bound to a WSL session for `distro`. Waits for the
 * session to become ready. No try/catch — a connection failure surfaces as a
 * timeout (test failure), per the project skip rule.
 */
async function addWslDesktop(page: Page, distro: string): Promise<number> {
  const tabsBefore = await tabs(page).count();
  await newTabButton(page).click();
  await expect(tabs(page)).toHaveCount(tabsBefore + 1, { timeout: 10_000 });
  await tabs(page).nth(tabsBefore).click();
  await expect(tabs(page).nth(tabsBefore)).toHaveClass(/active/);

  const autocomplete = page.locator('.autocomplete-input');
  await expect(autocomplete).toBeVisible({ timeout: 5_000 });
  await autocomplete.fill(`wsl://${distro}`);
  await autocomplete.press('Enter');

  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
    timeout: 60_000,
  });
  return tabsBefore; // index of the new tab
}

/** Dispatch the global Shift+Alt+K keybinding (process:kill → killForegroundProcess). */
async function killForegroundViaKeybinding(page: Page): Promise<void> {
  await page.evaluate(() => {
    window.dispatchEvent(
      new KeyboardEvent('keydown', { key: 'K', shiftKey: true, altKey: true, bubbles: true }),
    );
  });
}

test.describe('shared WSL session manager survives killing a sibling desktop', () => {
  let wslAvailable = false;
  let distro: string | null = null;

  test.beforeAll(async () => {
    if (!isWindows) return;
    wslAvailable = await checkWslFixture();
    if (wslAvailable) distro = await getDefaultWslDistro();
    if (!(await checkWslSessionServer())) wslAvailable = false;
  });

  test.beforeEach(async ({ localPage }) => {
    if (!isWindows || !wslAvailable || !distro) {
      test.skip(true, 'WSL fixture not available');
    }
    await resetAppState(localPage);
  });

  test('killing desktop A process leaves desktop B WSL runspace working', async ({
    localPage: page,
  }) => {
    // ── Desktop A: WSL session on the default distro ─────────────────────────
    const tabA = await addWslDesktop(page, distro!);
    await runCommand(page, 'echo alpha-ok');
    await expect(executionOutput(page).last()).toContainText('alpha-ok', { timeout: 20_000 });

    // ── Desktop B: WSL session on the SAME distro → shared sessionManagerId ───
    const tabB = await addWslDesktop(page, distro!);
    await runCommand(page, 'echo beta-ok');
    await expect(executionOutput(page).last()).toContainText('beta-ok', { timeout: 20_000 });

    // ── Kill desktop A's foreground process via the guarded killProcess path ──
    await tabs(page).nth(tabA).click();
    await expect(tabs(page).nth(tabA)).toHaveClass(/active/);
    await killForegroundViaKeybinding(page);
    // A's process is gone; the desktop tabs themselves remain (we killed the
    // process, not the desktop), so indices are stable.
    await expect(tabs(page)).toHaveCount(tabB + 1, { timeout: 10_000 });

    // ── Regression assertion: desktop B's WSL runspace still executes ─────────
    await tabs(page).nth(tabB).click();
    await expect(tabs(page).nth(tabB)).toHaveClass(/active/);
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
      timeout: 10_000,
    });
    await runCommand(page, 'echo survivor-ok');
    await expect(executionOutput(page).last()).toContainText('survivor-ok', { timeout: 20_000 });

    // Step 6 (daemon SM-count baseline) is intentionally omitted: there is no GUI
    // diagnostic surface for the daemon's live SessionManagerInstance count
    // (`sm:list-active` reports GUI-adopted SMs, not authoritative daemon state),
    // so asserting it here would require inventing an endpoint. The survivor exec
    // above is the load-bearing regression check.
  });
});
