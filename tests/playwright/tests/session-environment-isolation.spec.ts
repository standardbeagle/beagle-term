// e2e: windows: branches on win32
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  runCommand,
  executionOutput,
  addDesktop,
  tabs,
  envBtn,
  envPanel,
} from '../fixtures';

/**
 * Each session has its own environment, shared by the shell, its native children and the ENV
 * panel (B10).
 *
 * `$env:` used to read and write the daemon's PROCESS environment, so an assignment in one
 * desktop's shell was visible in every other session on that daemon, while the ENV panel wrote a
 * per-session overlay the shell never read. Two desktops are two session managers on one local
 * daemon — the exact arrangement that leaked.
 *
 * Multi-desktop on purpose (.claude/rules/test-multi-desktop.md): the defect only exists across
 * sessions.
 */

test.describe.configure({ mode: 'serial' });

const VAR = `BEAGLE_E2E_ISO_${Date.now().toString(36).toUpperCase()}`;
const PANEL_VAR = `${VAR}_PANEL`;

/** Runs `command` and returns the text of the block it produced. */
async function output(page: Page, command: string): Promise<string> {
  await runCommand(page, command);
  const block = executionOutput(page).last();
  await expect(block).toBeVisible({ timeout: 15_000 });
  return (await block.innerText()).trim();
}

/** What the shell sees, and what a native child process started from it inherits. */
async function readFromShellAndChild(page: Page, name: string): Promise<{ shell: string; child: string }> {
  // `Write-Output (...)` and `& cmd.exe` are not valid bash, so neither is transpiled.
  const shell = await output(page, `Write-Output ('shell=[' + $env:${name} + ']')`);
  const child = await output(page, `& cmd.exe /d /c "echo child=[%${name}%]" | Out-String`);
  return { shell, child };
}

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test.describe('per-session environment', () => {
  test.skip(process.platform !== 'win32', 'the native-child probe uses cmd.exe');

  test('a $env: assignment in one desktop is invisible to another, and to its children', async ({ localPage: page }) => {
    try {
      // Desktop 1 sets a value.
      await runCommand(page, `$env:${VAR} = 'desk-one'`);
      const one = await readFromShellAndChild(page, VAR);
      expect(one.shell).toContain('shell=[desk-one]');
      expect(one.child, 'a native child did not inherit its session\'s value').toContain('child=[desk-one]');

      // Desktop 2 is a second session on the same daemon: it must not see it.
      await addDesktop(page);
      const two = await readFromShellAndChild(page, VAR);
      expect(two.shell, 'desktop 1\'s $env: assignment leaked into desktop 2').toContain('shell=[]');
      // cmd leaves an undefined %VAR% unexpanded.
      expect(two.child, 'desktop 1\'s value reached a child of desktop 2').toContain(`child=[%${VAR}%]`);

      // Desktop 2 sets its own; desktop 1 keeps its own.
      await runCommand(page, `$env:${VAR} = 'desk-two'`);
      expect((await readFromShellAndChild(page, VAR)).shell).toContain('shell=[desk-two]');

      await tabs(page).first().click();
      await expect(tabs(page).first()).toHaveClass(/active/, { timeout: 5_000 });
      const back = await readFromShellAndChild(page, VAR);
      expect(back.shell, 'desktop 2\'s assignment overwrote desktop 1\'s').toContain('shell=[desk-one]');
      expect(back.child).toContain('child=[desk-one]');
    } finally {
      await tabs(page).first().click().catch(() => {});
      await runCommand(page, `Remove-Item Env:${VAR} -ErrorAction SilentlyContinue`).catch(() => {});
    }
  });

  test('the ENV panel and the shell read one environment, per session', async ({ localPage: page }) => {
    try {
      // A shell assignment shows in this session's panel...
      await runCommand(page, `$env:${VAR} = 'from-shell'`);
      await envBtn(page).click();
      await expect(envPanel(page)).toBeVisible({ timeout: 5_000 });
      await envPanel(page).locator('.filter-input').fill(VAR);
      const row = envPanel(page).locator('.var-row', { has: page.locator('.var-name', { hasText: new RegExp(`^${VAR}$`) }) });
      await expect(row, 'the panel did not show a value the shell set').toHaveCount(1, { timeout: 10_000 });
      await expect(row.locator('.var-value')).toHaveText('from-shell');

      // ...and a panel write is what the shell then reads.
      await envPanel(page).locator('.header-actions .btn-icon').first().click();
      await envPanel(page).locator('.new-name-input').fill(PANEL_VAR);
      await envPanel(page).locator('.new-value-input').fill('from-panel');
      await envPanel(page).locator('.new-var-form .btn-save').click();
      await envBtn(page).click();
      await expect(envPanel(page)).not.toBeVisible();
      expect((await readFromShellAndChild(page, PANEL_VAR)).shell, 'the shell did not see a panel write')
        .toContain('shell=[from-panel]');

      // Another session's panel shows neither.
      await addDesktop(page);
      await envBtn(page).click();
      await expect(envPanel(page)).toBeVisible({ timeout: 5_000 });
      await envPanel(page).locator('.filter-input').fill(VAR);
      // Wait for the list to have loaded before asserting absence.
      await expect(envPanel(page).locator('.loading')).toHaveCount(0, { timeout: 10_000 });
      await expect(envPanel(page).locator('.var-row .var-name', { hasText: VAR }),
        'another session\'s panel listed this session\'s variables').toHaveCount(0);
      await envBtn(page).click();
    } finally {
      await tabs(page).first().click().catch(() => {});
      await runCommand(page, `Remove-Item Env:${VAR},Env:${PANEL_VAR} -ErrorAction SilentlyContinue`).catch(() => {});
    }
  });
});
