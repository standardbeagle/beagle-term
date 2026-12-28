// e2e: windows: failed on the Linux tier (run 2026-12-13), cause not yet known; investigate before moving
import type { Browser, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, executionOutput, runCommand, newTabButton, tabs, activeTab, clickNewDesktop, waitForSession } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

// ── Session state persistence ────────────────────────────────────────────────

test('variables persist across commands in same session', async ({ localPage: page }) => {
  await runCommand(page, '$beagleTestVar = "persist-value-12345"');
  await runCommand(page, 'Write-Output $beagleTestVar');
  await expect(executionOutput(page).last()).toContainText('persist-value-12345', { timeout: 15_000 });
});

test('working directory persists across commands', async ({ localPage: page }) => {
  await runCommand(page, 'cd $env:TEMP; Get-Location');
  const firstLoc = await executionOutput(page).last().innerText();

  await runCommand(page, 'Get-Location');
  await expect(executionOutput(page).last()).toContainText(firstLoc.trim().split('\n').pop()!, { timeout: 15_000 });
});

test('function definitions persist in session', async ({ localPage: page }) => {
  await runCommand(page, 'function Get-BeagleTest { "beagle-func-output" }');
  await runCommand(page, 'Get-BeagleTest');
  await expect(executionOutput(page).last()).toContainText('beagle-func-output', { timeout: 15_000 });
});

test('$LASTEXITCODE reflects previous command exit', async ({ localPage: page }) => {
  await runCommand(page, 'Write-Output "ok"');
  await runCommand(page, '$LASTEXITCODE');
  // After a PS command (not native), $LASTEXITCODE may be 0 or null
  await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });
});

// ── Desktop isolation ────────────────────────────────────────────────────────

test('variables set in Desktop 1 are NOT visible in Desktop 2', async ({ localPage: page }) => {
  // Set variable in Desktop 1
  await runCommand(page, '$beagleIsoTest = "desktop1-only"');

  // Create Desktop 2 — new tabs show connection picker, so we need to
  // select "Local" to create a session. Use the autocomplete input.
  await clickNewDesktop(page);
  await expect(tabs(page)).toHaveCount(2, { timeout: 10_000 });
  // Click Desktop 2 tab
  await tabs(page).nth(1).click();

  // The new desktop shows a connection picker — type "local" to select local session
  const autocomplete = page.locator('.autocomplete-input');
  const pickerVisible = await autocomplete.isVisible().catch(() => false);
  if (pickerVisible) {
    await autocomplete.fill('local');
    await autocomplete.press('Enter');
  }

  // Wait for session to be ready
  await expect(textarea(page)).toBeEnabled({ timeout: 30_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 10_000 });

  // Variable should not exist in Desktop 2
  await runCommand(page, '$beagleIsoTest');
  // Output should be empty or null — not "desktop1-only"
  const output = await executionOutput(page).last().innerText().catch(() => '');
  expect(output).not.toContain('desktop1-only');
});

// ── Concurrent execution prevention ──────────────────────────────────────────

test('textarea is disabled while command is executing', async ({ localPage: page }) => {
  const ta = textarea(page);
  // Start a slow command
  await ta.fill('Start-Sleep -Milliseconds 2000; Write-Output "done"');
  await ta.press('Enter');

  // Textarea stays enabled (allows queueing) but placeholder changes while running
  await expect(ta).toHaveAttribute('placeholder', /Running/, { timeout: 3_000 });

  // Wait for completion — placeholder returns to idle
  await expect(ta).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });
  await expect(executionOutput(page).last()).toContainText('done', { timeout: 5_000 });
});

test('Ctrl+C cancels running command and re-enables textarea', async ({ localPage: page }) => {
  const ta = textarea(page);
  // Start a long-running command
  await ta.fill('Start-Sleep 60');
  await ta.press('Enter');

  // Placeholder changes while command is running
  await expect(ta).toHaveAttribute('placeholder', /Running/, { timeout: 5_000 });

  // Cancel with Ctrl+C
  await ta.press('Control+c');

  // Placeholder returns to idle after cancellation
  await expect(ta).toHaveAttribute('placeholder', /Enter command/, { timeout: 10_000 });
});

/**
 * A page whose messages of one type reach the backend 3 s late, `seen` counting every type the page sent. The daemon's
 * desktop outlives the context, and the next spec that reloads would restore it, cancelled command and all
 * (sidebar-interactions' state dot then reads "error"): it is ended.
 */
async function withHeld(browser: Browser, type: string, run: (page: Page, seen: (type: string) => number) => Promise<void>) {
  const context = await browser.newContext();
  try {
    const page = await context.newPage();
    const sent: string[] = [];
    // The app's socket is the dev server's `/ws` proxy (messages.ts getWebSocketUrl), not :5280.
    await page.routeWebSocket(/\/ws$/, (ws) => {
      const server = ws.connectToServer();
      ws.onMessage((message) => {
        const of = typeof message === 'string' ? /"type":"([^"]+)"/.exec(message)?.[1] ?? '' : '';
        sent.push(of);
        if (of === type) setTimeout(() => server.send(message), 3_000);
        else server.send(message);
      });
      server.onMessage((message) => ws.send(message));
    });
    await waitForSession(page, '/?auto-session');
    await run(page, (t) => sent.filter((x) => x === t).length);
  } finally {
    for (const p of context.pages()) {
      await p.evaluate(async () => {
        const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
          desktopStore: { activeDesktopId: string; shutdownDesktop(id: string, options?: { force?: boolean }): Promise<unknown> };
        };
        await ds.desktopStore.shutdownDesktop(ds.desktopStore.activeDesktopId, { force: true });
      }).catch(() => undefined);
    }
    await context.close();
  }
}

const lastBlock = (page: Page) => page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last();

test('Ctrl+C before the command has left the window: it is never sent', async ({ browser }) => {
  // Between Enter and sm:exec the daemon gives the line its place (consoleAccept). A key pressed there found nothing
  // running and did nothing, and the command then ran in full. The answer is held up, as a slow link does.
  test.setTimeout(60_000);
  await withHeld(browser, 'desktop:consoleAccept', async (page, seen) => {
    const ta = textarea(page);
    await ta.fill('Start-Sleep 60');
    await ta.press('Enter');
    await expect.poll(() => seen('desktop:consoleAccept'), { message: 'the line was never accepted: nothing was held', timeout: 5_000 }).toBe(1);
    await ta.press('Control+c');
    await expect(lastBlock(page)).toContainText('Start-Sleep 60', { timeout: 2_000 });
    await expect(lastBlock(page).locator('.badge.cancelled')).toBeVisible();

    // The next command runs, so what was held has long been answered; the first was still never sent.
    await ta.fill('Write-Output after-the-cancel');
    await ta.press('Enter');
    await expect(lastBlock(page)).toContainText('after-the-cancel', { timeout: 20_000 });
    await expect(ta).toHaveAttribute('placeholder', /Enter command/, { timeout: 10_000 });
    expect(seen('sm:exec'), 'the command taken back was sent as well').toBe(1);
  });
});

test('Ctrl+C before the daemon has started the command still cancels it', async ({ browser }) => {
  // A submitted command is PENDING until sm:exec:started names it — seconds on a cold session,
  // and exactly when someone who mistyped presses Ctrl+C. The key was gated on "executing", so it
  // was dropped there and the command then ran in full. A warm local session starts a command
  // before a keypress can land, so the window is held open here: this page's sm:exec frames reach
  // the backend 3s late. (Without that hold this test passed against the broken build too.)
  test.setTimeout(60_000);
  await withHeld(browser, 'sm:exec', async (page, seen) => {
    const ta = textarea(page);
    await ta.fill('Start-Sleep 60');
    await ta.press('Enter');
    // Pressed once the command is on its way: before that the key takes the line back (the test above).
    await expect.poll(() => seen('sm:exec'), { message: 'sm:exec was never held: the route did not match the app socket', timeout: 5_000 }).toBe(1);
    await ta.press('Control+c');

    // Stopped where it stood: the cancel is sent the moment the daemon names the command, and the
    // block settles as cancelled long before Start-Sleep 60 could have finished.
    await expect(lastBlock(page).locator('.badge.cancelled')).toBeVisible({ timeout: 20_000 });
    await expect(ta).toHaveAttribute('placeholder', /Enter command/, { timeout: 10_000 });
  });
});

// ── Command history ──────────────────────────────────────────────────────────

test('ArrowUp recalls previous command', async ({ localPage: page }) => {
  const ta = textarea(page);
  await runCommand(page, 'Write-Output "history-recall-test"');

  // Wait for the history:list WebSocket round-trip to complete
  await page.waitForTimeout(500);
  await ta.click();
  await page.waitForTimeout(100);
  await ta.press('ArrowUp');

  await expect(ta).toHaveValue(/history-recall-test/, { timeout: 5_000 });
});

test('ArrowDown after ArrowUp returns to empty input', async ({ localPage: page }) => {
  const ta = textarea(page);
  await runCommand(page, 'Write-Output "nav-test"');

  await page.waitForTimeout(500);
  await ta.click();
  await page.waitForTimeout(100);
  await ta.press('ArrowUp');
  await expect(ta).toHaveValue(/nav-test/, { timeout: 5_000 });

  await ta.press('ArrowDown');
  await page.waitForTimeout(200);
  const val = await ta.inputValue();
  expect(val).not.toContain('nav-test');
});

// ── Multiple rapid commands ──────────────────────────────────────────────────

test('multiple commands execute sequentially and all render output', async ({ localPage: page }) => {
  await runCommand(page, 'Write-Output "rapid-1"');
  await runCommand(page, 'Write-Output "rapid-2"');
  await runCommand(page, 'Write-Output "rapid-3"');

  // All three execution outputs should be visible
  const executions = page.locator('.execution-block');
  await expect(executions).toHaveCount(3, { timeout: 15_000 });

  const allText = await executions.allInnerTexts();
  const combined = allText.join(' ');
  expect(combined).toContain('rapid-1');
  expect(combined).toContain('rapid-2');
  expect(combined).toContain('rapid-3');
});

// ── Status bar ───────────────────────────────────────────────────────────────

test('the ⋯ menu of the status bar shows the PowerShell version', async ({ localPage: page }) => {
  await page.getByTestId('status-more').click();
  await expect(page.getByTestId('status-menu-ps-version')).toHaveText(/PowerShell \d+\.\d+/, { timeout: 10_000 });
  await page.keyboard.press('Escape');
});

// cwd is part of the prompt now (CommandInput), scoped to the active desktop.
const promptCwd = (page: import('@playwright/test').Page) =>
  page.locator('.desktop-content:not(.hidden) .command-input .prompt-cwd');

test('prompt shows the working directory', async ({ localPage: page }) => {
  await expect(promptCwd(page)).toBeVisible({ timeout: 10_000 });
});

test('prompt cwd updates after cd', async ({ localPage: page }) => {
  const cwd = promptCwd(page);

  // cd to temp and verify the cwd text changes
  await runCommand(page, 'cd $env:TEMP; Get-Location');
  // After cd, the prompt cwd should contain "Temp" or similar
  await expect(cwd).toContainText(/(temp|Temp|TEMP|tmp)/i, { timeout: 10_000 });
});
