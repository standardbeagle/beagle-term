// e2e: windows: local shell or ConPTY terminal
import { test, expect } from '@playwright/test';
import {
  waitForSession,
  runCommand,
  textarea,
  closeAllSessions,
  xtermContainer,
  focusXterm,
  readXtermContent,
  localBashUnavailable,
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
 * A PTY must still be LIVE after a page reload — scrollback replayed, and the pipe reconnected.
 *
 * <p>
 * This test existed and never ran. It waited on `.pty-layer`, a class that appears nowhere in the
 * frontend (an inline PTY renders `.inline-pty`), fed the resulting timeout to
 * `test.skip(..., 'PTY not available in this environment')`, and reported SKIPPED on every run.
 * Dead selector plus skip-on-failure is the same pattern that hid the /claude regression for
 * months — and it is why a restored terminal could come back permanently dead with a green suite:
 * the one spec covering it never executed a single assertion.
 * </p>
 * <p>
 * What it now covers, which is what actually broke: the restore path called `process:foreground`,
 * and only `process:attach` rebinds the server-side `_attachedClient`. The panel came back with
 * the right label and received nothing, forever. So this asserts BOTH halves — the replayed
 * scrollback (the buffer survived) and a fresh command answering afterwards (the pipe is live).
 * The second is the one that fails if attach regresses to foreground; replay alone can pass on a
 * one-shot drain.
 * </p>
 */
test('PTY detached output replays into scrollback after a page reload', async ({ browser }) => {
  await closeAllSessions();
  const ctx = await browser.newContext();
  const page = await ctx.newPage();
  try {
    await waitForSession(page, '/?auto-session');

    // Open a server-side PTY (it outlives the page). No skip-on-failure: if the terminal does
    // not appear that is a FAILURE, not an environment quirk. A local pwsh PTY is available
    // wherever this app runs at all.
    await textarea(page).fill('/x pwsh -NoProfile');
    await textarea(page).press('Enter');
    await expect(
      xtermContainer(page),
      'the inline PTY never rendered — /x did not start a terminal'
    ).toBeVisible({ timeout: 20_000 });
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
    await expect(
      xtermContainer(page),
      'the terminal did not come back after the reload'
    ).toBeVisible({ timeout: 30_000 });

    // Half one: the server-buffered scrollback replayed. No fixed sleep.
    await expect
      .poll(() => readXtermContent(page), { timeout: 20_000 })
      .toContain(marker);

    // Half two, and the one that catches a foreground/attach regression: the PTY is still
    // WIRED, not just repainted. A drain-only reattach passes the check above and fails here.
    const liveMarker = 'beagle-reattach-live-3f8c2';
    await focusXterm(page);
    await page.keyboard.type(`Write-Output "${liveMarker}"`);
    await page.keyboard.press('Enter');
    await expect
      .poll(() => readXtermContent(page), { timeout: 20_000 })
      .toContain(liveMarker);
  } finally {
    await ctx.close();
  }
});

/**
 * The exit-status bars of a LIVE terminal survive a reload. The reattach paints the daemon's
 * current screen (TerminalSerializer), and a status lives on the prompt line there and is re-emitted
 * as OSC 133;A + 133;D ahead of the line — without that the bars of every finished command vanished
 * on reload while the text came back.
 */
test('a live PTY keeps its OSC 133 exit-status bars after a page reload', async ({ browser }) => {
  const noBash = await localBashUnavailable();
  test.skip(!!noBash, noBash ?? '');
  await closeAllSessions();
  const ctx = await browser.newContext();
  const page = await ctx.newPage();
  try {
    await waitForSession(page, '/?auto-session');
    await textarea(page).fill('/x bash');
    await textarea(page).press('Enter');
    await expect(xtermContainer(page)).toContainText('$', { timeout: 45_000 });
    await focusXterm(page);
    await page.keyboard.type(
      `printf '\\033]133;A\\007ok-line\\n\\033]133;D;0\\007\\033]133;A\\007bad-line\\n\\033]133;D;3\\007'; echo DONE-RELOAD`
    );
    await page.keyboard.press('Enter');
    await expect(xtermContainer(page)).toContainText('DONE-RELOAD', { timeout: 20_000 });
    const ok = page.locator('.desktop-content:not(.hidden) .cmd-status.cmd-ok');
    const fail = page.locator('.desktop-content:not(.hidden) .cmd-status.cmd-fail');
    await expect(ok).toHaveCount(1);
    await expect(fail).toHaveCount(1);

    await page.goto('/');
    await expect(xtermContainer(page), 'the terminal did not come back after the reload').toBeVisible({ timeout: 30_000 });
    await expect.poll(() => readXtermContent(page), { timeout: 20_000 }).toContain('DONE-RELOAD');

    await expect(ok).toHaveCount(1, { timeout: 10_000 });
    await expect(fail).toHaveCount(1);
    await expect(fail).toHaveAttribute('title', 'Exit status 3');
  } finally {
    await ctx.close();
  }
});
