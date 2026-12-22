// e2e: windows: local shell or ConPTY terminal
import { test, expect } from '../fixtures/shared';
import type { Locator, Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeDockedProcesses, resetAppState, textarea } from '../fixtures/index';

/**
 * Shift+Enter reaches the program as something other than Enter.
 *
 * xterm.js sends `\r` for Shift+Enter — byte for byte what Enter sends — so Claude Code in a
 * terminal pane submitted the prompt instead of starting a new line. The pane now sends Alt+Enter
 * (`ESC CR`), the binding Claude Code's own `/terminal-setup` installs in VS Code and Zed.
 *
 * The program is a pwsh key echo (as in pty-escape-key.spec.ts): `[Console]::ReadKey` prints each
 * key's char code and modifier bits, so `got-13-1` is CR arriving WITH Alt (ConsoleModifiers.Alt
 * = 1) and `got-13-0` is a plain Enter — what reached the process, not what was pressed.
 */
test.describe.configure({ mode: 'serial' });

const ACTIVE = '.desktop-content:not(.hidden)';

function keyEcho(token: string): string {
  const script =
    `Write-Output ('se-ready-' + '${token}');` +
    'while ($true) { $k = [Console]::ReadKey($true);' +
    " Write-Output ('got-{0}-{1}' -f [int]$k.KeyChar, [int]$k.Modifiers);" +
    " if ($k.KeyChar -eq 'q') { break } }";
  return Buffer.from(script, 'utf16le').toString('base64');
}

function pane(page: Page, token: string): Locator {
  return page
    .locator(`${ACTIVE} .exec-slot:not(.parked) .inline-pty:not(.exited)`)
    .filter({ hasText: `se-ready-${token}` });
}

async function focusPane(p: Locator): Promise<void> {
  await p.locator('.xterm').click({ position: { x: 20, y: 6 } });
  await expect(p.locator('.xterm-helper-textarea')).toBeFocused({ timeout: 5_000 });
}

async function screen(p: Locator): Promise<string> {
  return p.locator('.xterm').innerText().catch(() => '');
}

test.beforeEach(async ({ localPage }) => {
  await closeDockedProcesses(localPage);
  await resetAppState(localPage);
});

test('Shift+Enter reaches the program as Alt+Enter, and Enter stays Enter', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  const token = randomUUID().slice(0, 8);
  await textarea(page).fill(`/x pwsh -NoLogo -NoProfile -EncodedCommand ${keyEcho(token)}`);
  await textarea(page).press('Enter');
  const p = pane(page, token);
  await expect(p).toHaveCount(1, { timeout: 45_000 });

  try {
    await focusPane(p);
    await page.keyboard.press('Shift+Enter');
    await expect.poll(() => screen(p), { timeout: 15_000, message: 'Shift+Enter did not arrive as Alt+Enter' })
      .toContain('got-13-1');

    await page.keyboard.press('Enter');
    await expect.poll(() => screen(p), { timeout: 15_000 }).toContain('got-13-0');

    // Exactly one key event per press: the Shift+Enter keypress was not ALSO sent as a bare CR.
    const text = await screen(p);
    expect(text.split('got-13-0').length - 1).toBe(1);
    expect(text.split('got-13-1').length - 1).toBe(1);
  } finally {
    await focusPane(p).catch(() => {});
    await page.keyboard.press('q').catch(() => {});
  }
});
