// e2e: windows: local shell or ConPTY terminal
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, xtermContainer, ptyHeader, focusXterm, readXtermContent } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

/**
 * `/x` renders a PTY INLINE, in the execution list, and leaves the prompt usable.
 *
 * This test used to be named "...and command input is hidden" and asserted exactly that, which
 * described the overlay model PTYs had before they became inline. Both halves were stale: it
 * waited on `.pty-layer` (a class that exists nowhere in the frontend, so the wait could only
 * time out) and then required the command input to disappear (it does not, by design — see
 * .claude/rules/uniform-pty-behavior.md, "PTY 始為 inline"). The test was failing on its own
 * obsolete assumptions, not on the app.
 */
test('/x pwsh launches an inline PTY and leaves the prompt usable', async ({ localPage: page }) => {
  await textarea(page).fill('/x pwsh -NoProfile');
  await textarea(page).press('Enter');

  // xterm mounts once the PTY is up. This used to wait on `.pty-layer` first — a class that no
  // longer exists anywhere in the frontend, because a PTY stopped being an overlay layer and
  // now renders inline. The wait could only ever time out, so this test had been failing on the
  // dead selector rather than on anything about PTYs. The dead `.pty-layer` selector it used has since been removed.
  await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });

  // The prompt stays available: an inline PTY sits inside the execution stream rather than
  // covering the terminal, so the user can keep typing commands beside a running terminal.
  await expect(textarea(page)).toBeVisible({ timeout: 5_000 });
});

test('/x pwsh then exit returns to main command input', async ({ localPage: page }) => {
  await textarea(page).fill('/x pwsh -NoProfile');
  await textarea(page).press('Enter');

  // Wait for xterm and header
  await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
  await expect(ptyHeader(page)).toBeVisible({ timeout: 20_000 });

  // Type 'exit' into the PTY
  await focusXterm(page);
  await page.keyboard.type('exit');
  await page.keyboard.press('Enter');

  // After exit the terminal stops being interactive; the assertions below are the real
  // contract. (This previously asserted `.pty-layer` was hidden, which passed vacuously — the
  // element never existed.)

  // Main command input visible and enabled again
  await expect(textarea(page)).toBeVisible({ timeout: 10_000 });
  await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });
});

test('/x pwsh exposes xterm buffer text for assertions', async ({ localPage: page }) => {
  await textarea(page).fill('/x pwsh -NoProfile');
  await textarea(page).press('Enter');

  await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
  // Wait for the SHELL, not just the widget. xterm mounts as soon as the pane exists, well
  // before pwsh has started reading stdin, and keystrokes sent into that gap are dropped — the
  // typed command never runs and the buffer never contains the marker. The sibling tests already
  // wait for the prompt; this one did not, and never reached far enough to reveal it because it
  // failed earlier on the dead `.pty-layer` selector.
  await expect(xtermContainer(page)).toContainText('PS', { timeout: 15_000 });
  await focusXterm(page);
  await page.keyboard.type('Write-Output "xterm-reader-ok"');
  await page.keyboard.press('Enter');

  await expect.poll(() => readXtermContent(page), { timeout: 15_000 }).toContain('xterm-reader-ok');

  await page.keyboard.type('exit');
  await page.keyboard.press('Enter');
  // The prompt is usable again once the PTY has exited. (Previously asserted `.pty-layer` was
  // hidden — vacuously true, since that element does not exist.)
  await expect(textarea(page)).toBeEnabled({ timeout: 20_000 });
});
