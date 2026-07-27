import { test, expect } from '@playwright/test';
import {
  waitForSession,
  runCommand,
  textarea,
  closeAllSessions,
  ptyLayer,
  xtermContainer,
  focusXterm,
  readXtermContent,
} from '../fixtures';

/**
 * Local sessions are keyed by a stable per-process id, so a desktop reattaches to
 * the SAME daemon runspace after a page reload (the local SessionServer outlives
 * the page). This preserves cwd/history/variables per desktop instead of spinning
 * up a fresh runspace — the payoff of per-desktop session isolation.
 *
 * Uses its own context so the page reload doesn't disturb the worker-scoped page.
 */
test('local desktop reattaches its cwd across a page reload', async ({ browser }) => {
  await closeAllSessions();
  const ctx = await browser.newContext();
  const page = await ctx.newPage();
  try {
    await waitForSession(page, '/?auto-session');

    const cwd = page.locator('.desktop-content:not(.hidden) .command-input .prompt-cwd');

    // Move to a distinctive directory.
    await runCommand(page, 'Set-Location $env:TEMP');
    await expect(cwd).toContainText(/(temp|tmp)/i, { timeout: 10_000 });

    // Store a value that can only survive if the restored desktop reattaches to
    // the same PowerShell runspace, then capture the value rendered by the UI.
    await runCommand(page, "$beagleReattachProbe = 'alive-' + (Get-Random)");
    await runCommand(page, '$beagleReattachProbe');
    const probeOutput = page.getByText(/^alive-\d+$/).last();
    await expect(probeOutput).toBeVisible({ timeout: 10_000 });
    const probeValue = (await probeOutput.innerText()).trim();

    // Reload via the base URL (no ?auto-session) so the app RESTORES the persisted
    // desktop/process rather than creating a fresh one. Restore reuses the stable
    // process id as the session key, so it reattaches to the surviving runspace.
    await page.goto('/');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
      timeout: 30_000,
    });

    // Reattached: both runspace state and cwd are preserved, not reset to a new
    // PowerShell session and $HOME.
    await runCommand(page, '$beagleReattachProbe');
    await expect(page.getByText(probeValue, { exact: true }).last()).toContainText(probeValue, {
      timeout: 10_000,
    });
    await runCommand(page, 'Get-Location');
    await expect(cwd).toContainText(/(temp|tmp)/i, { timeout: 15_000 });
  } finally {
    await ctx.close();
  }
});

/**
 * Detached PTY output must replay into the terminal scrollback after a page reload.
 *
 * This is the E2E half of the "harden session detach/reattach output buffering" epic (the C#
 * ManagedSessionDeliveryTests / ComposedReattachReplayTests cover the server side): a page reload
 * fully detaches the client from the server-side PTY session; the server buffers PTY output while
 * detached and, on reattach, must replay it so the scrollback the user left behind reappears —
 * not a fresh, empty buffer.
 *
 * The prior spec asserted cwd only across reload; this asserts actual OUTPUT/scrollback content.
 * Assertions use expect.poll (no fixed sleeps).
 */
test('PTY detached output replays into scrollback after a page reload', async ({ browser }) => {
  await closeAllSessions();
  const ctx = await browser.newContext();
  const page = await ctx.newPage();
  try {
    await waitForSession(page, '/?auto-session');

    // Open a server-side PTY (it outlives the page). Some dev environments can't spawn an
    // inline PTY (same visible-skip convention as desktop-lifecycle.spec.ts "PTY not available");
    // WSL/CI runs execute the full scenario.
    await textarea(page).fill('/x pwsh');
    await textarea(page).press('Enter');
    const ptyVisible = await ptyLayer(page)
      .waitFor({ state: 'visible', timeout: 20_000 })
      .then(() => true)
      .catch(() => false);
    test.skip(!ptyVisible, 'PTY not available in this environment');
    await expect(xtermContainer(page)).toContainText('PS', { timeout: 15_000 });

    // Write a unique marker into the PTY scrollback BEFORE detaching.
    const marker = 'beagle-reattach-scrollback-7d1a9';
    await focusXterm(page);
    await page.keyboard.type(`Write-Output "${marker}"`);
    await page.keyboard.press('Enter');
    await expect.poll(() => readXtermContent(page), { timeout: 15_000 }).toContain(marker);

    // Reload via the base URL so the app RESTORES the persisted desktop/process and reattaches to
    // the surviving PTY session (full client detach + reattach). The server-buffered output must
    // replay into the reattached terminal.
    await page.goto('/');
    await expect(ptyLayer(page)).toBeVisible({ timeout: 30_000 });

    // No fixed sleep: poll the reattached xterm until the replayed marker appears.
    await expect.poll(() => readXtermContent(page), { timeout: 20_000 }).toContain(marker);
  } finally {
    await ctx.close();
  }
});
