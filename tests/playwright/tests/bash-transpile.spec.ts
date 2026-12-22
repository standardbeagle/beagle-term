// e2e: windows: local shell or ConPTY terminal
/**
 * E2E tests for bash transpilation in BeagleTerm.
 *
 * Dense by design: one reset and one session per test, many scenarios inside it. Every check
 * that does not gate the next step is `expect.soft`, so a single run reports every broken
 * scenario instead of stopping at the first. Waits that later steps depend on (the toggle
 * reaching a mode, a desktop's textarea enabling) stay hard.
 *
 * Covers:
 *   1. Mode toggle: default, switching, round trip
 *   2. Commands in bash mode (PS fallthrough, transpiled pipelines, rich objects)
 *   3. Commands in PS mode (no transpilation)
 *   4. Per-desktop isolation of the mode
 */

import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  runCommand,
  addDesktop,
  tabs,
  toggleShell,
} from '../fixtures';
import type { Page } from '@playwright/test';

// Not serial: each test resets its own state, and a serial file skips everything after the first
// failure, which hides exactly the breakages soft assertions exist to report together.

test.beforeEach(async ({ localPage }) => {
  // The worker page is shared with other spec files; a dialog one of them left open (the
  // connection editor, say) intercepts every click here. Escape closes it, and is a no-op
  // otherwise.
  await localPage.keyboard.press('Escape');
  await resetAppState(localPage);
  // The page is worker-scoped and the bash/PS mode persists on it, so every case starts from
  // the default (bash) rather than from wherever the previous case left the toggle.
  const toggle = modeToggle(localPage);
  if (await toggle.isVisible().catch(() => false)) {
    if ((await toggle.textContent())?.includes('pwsh')) await toggleShell(localPage);
    await expect(toggle).toContainText('ps-bash');
  }
});

const active = '.desktop-content:not(.hidden) ';
const SOFT = { timeout: 10_000 };

function modeToggle(page: Page) {
  return page.locator(`${active}[data-testid="console-target"]`);
}

/** The n-th execution block of the active desktop (resetAppState cleared them, so n is stable). */
function block(page: Page, n: number) {
  return page.locator(`${active}.execution-block`).nth(n);
}

/** Run a command and return the block it produced. */
async function run(page: Page, command: string, n: number) {
  await runCommand(page, command);
  const b = block(page, n);
  await expect(b).toBeVisible({ timeout: 15_000 });
  return b;
}

test('mode toggle: defaults to bash, switches, and round-trips', async ({ localPage: page }) => {
  const toggle = modeToggle(page);

  await expect.soft(toggle, 'visible').toBeVisible({ timeout: 5_000 });
  await expect.soft(toggle, 'default class').toContainText('ps-bash');
  await expect.soft(toggle, 'default text').toContainText('ps-bash');

  await toggleShell(page);
  await expect.soft(toggle, 'after 1 click: class').toContainText('pwsh');
  await expect.soft(toggle, 'after 1 click: text').toContainText('pwsh');

  await toggleShell(page);
  await expect.soft(toggle, 'after 2 clicks: class').toContainText('ps-bash');
  await expect.soft(toggle, 'after 2 clicks: text').toContainText('ps-bash');
});

test('bash mode: PS passes through, bash pipelines transpile, objects stay rich', async ({ localPage: page }) => {
  // Pure PS is not valid bash, so the transpiler returns null and the original command runs.
  const ps = await run(page, 'Write-Output "ps-works-in-bash-mode"', 0);
  await expect.soft(ps, 'PS passthrough').toContainText('ps-works-in-bash-mode', SOFT);

  // A script block is not valid bash either.
  const sb = await run(page, '1..3 | ForEach-Object { $_ * 2 }', 1);
  await expect.soft(sb, 'script block pipeline').toContainText('6', SOFT);

  const objects = await run(page, 'Get-Process | Select-Object -First 3 Name, Id', 2);
  await expect
    .soft(objects.locator(':is(.object-table-wrapper, .fallback-row)').first(), 'Get-Process stays rich')
    .toBeVisible(SOFT);

  // Genuine bash pipelines: grep -> Invoke-BashGrep, ls | head -> Invoke-BashLs | Invoke-BashHead.
  const grep = await run(page, "echo 'hello world' | grep hello", 3);
  await expect.soft(grep, 'echo | grep').toContainText('hello', SOFT);

  const ls = await run(page, 'ls -la | head -n 5', 4);
  await expect.soft(ls, 'ls | head produced a block').toBeVisible(SOFT);
  await expect.soft(ls.locator('.error-message'), 'ls | head did not error').toHaveCount(0, SOFT);

  await expect.soft(page.locator(`${active}.execution-block`), 'one block per command').toHaveCount(5, SOFT);
});

test('bash mode: export and VAR=x set the session variable, for the next command and the programs it launches', async ({ localPage: page }) => {
  // These went to a terminal as a program named `export` ("'export' was not found on the host's
  // PATH") and set nothing.
  const exp = await run(page, 'export BT_E2E_FOO=bar', 0);
  await expect.soft(exp.locator('.error-message'), 'export did not error').toHaveCount(0, SOFT);
  await expect.soft(exp, 'export is not a program').not.toContainText("was not found on the host's PATH", SOFT);

  const echo = await run(page, 'echo "foo=$BT_E2E_FOO"', 1);
  await expect.soft(echo, 'echo $FOO').toContainText('foo=bar', SOFT);

  // A real program started from the session sees it: /usr/bin/env, or cmd's `set` on Windows.
  const launched = process.platform === 'win32'
    ? 'cmd /c set BT_E2E_FOO | findstr BT_E2E_FOO'
    : '/usr/bin/env | grep BT_E2E_FOO';
  const env = await run(page, launched, 2);
  await expect.soft(env, 'a launched program has it').toContainText('BT_E2E_FOO=bar', SOFT);

  const assign = await run(page, 'BT_E2E_PLAIN="a b"', 3);
  await expect.soft(assign.locator('.error-message'), 'VAR=x did not error').toHaveCount(0, SOFT);
  const echoAssign = await run(page, 'echo "plain=$BT_E2E_PLAIN"', 4);
  await expect.soft(echoAssign, 'echo $VAR').toContainText('plain=a b', SOFT);
});

test('PS mode: PS runs, bash is not transpiled', async ({ localPage: page }) => {
  const toggle = modeToggle(page);
  await toggleShell(page);
  await expect(toggle).toContainText('pwsh');

  const out = await run(page, 'Write-Output "ps-mode-output"', 0);
  await expect.soft(out, 'PS in PS mode').toContainText('ps-mode-output', SOFT);

  // `echo` is Write-Output here, so a plain echo works...
  const echo = await run(page, "echo 'test-ps-raw-echo'", 1);
  await expect.soft(echo, 'echo is the PS alias').toContainText('test-ps-raw-echo', SOFT);

  await expect.soft(toggle, 'mode survived the commands').toContainText('pwsh');
});

test('the mode is per desktop', async ({ localPage: page }) => {
  const toggle = modeToggle(page);

  // Desktop 0 -> PS.
  await toggleShell(page);
  await expect(toggle).toContainText('pwsh');

  // Desktop 1 starts in bash regardless of desktop 0.
  await addDesktop(page);
  await expect(textarea(page)).toBeEnabled({ timeout: 30_000 });
  await expect.soft(toggle, 'new desktop class').toContainText('ps-bash');
  await expect.soft(toggle, 'new desktop text').toContainText('ps-bash');

  // Toggling desktop 1 must not move desktop 0, and the reverse.
  await toggleShell(page);
  await expect(toggle).toContainText('pwsh');
  await tabs(page).nth(0).click();
  await expect.soft(toggle, 'desktop 0 still PS').toContainText('pwsh');
  await expect.soft(toggle, 'desktop 0 class').toContainText('pwsh');

  await toggleShell(page);
  await expect(toggle).toContainText('ps-bash');
  await tabs(page).nth(1).click();
  await expect.soft(toggle, 'desktop 1 still PS').toContainText('pwsh');
  await expect.soft(toggle, 'desktop 1 class').toContainText('pwsh');
});
