import { test, expect } from '../fixtures/shared';
import type { Locator, Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeDockedProcesses, resetAppState, textarea } from '../fixtures/index';

/**
 * Escape reaches the program in every kind of live terminal pane.
 *
 * It did not, in any of them. Every live xterm in the app is an InlinePtyTerminal (an inline block,
 * the same block full screen, a docked terminal once it is brought back, a desktop `/tile`), and
 * its xterm key handler took Escape as "leave the terminal": it blurred the terminal, focused the
 * command input and told xterm not to send the key. Claude Code could not be interrupted and vim
 * could not leave insert mode. A side panel (ENV / MOD / PLG) beside a focused terminal also
 * closed on that Escape, through its own window listener.
 *
 * The program is a pwsh key echo: `[Console]::ReadKey` prints each key's code and name, so
 * `got-27-Escape` is the ESC byte arriving at the process, not the key being pressed in the page.
 * It runs from -EncodedCommand, so nothing it prints is ever in an echoed command line.
 */
test.describe.configure({ mode: 'serial' });

const ACTIVE = '.desktop-content:not(.hidden)';

function keyEcho(token: string): string {
  const script =
    `Write-Output ('esc-ready-' + '${token}');` +
    'while ($true) { $k = [Console]::ReadKey($true);' +
    " Write-Output ('got-{0}-{1}' -f [int]$k.KeyChar, $k.Key);" +
    " if ($k.KeyChar -eq 'q') { break } }";
  return Buffer.from(script, 'utf16le').toString('base64');
}

/** The live terminal pane this test opened: the one whose screen carries its ready marker. */
function pane(page: Page, token: string): Locator {
  return page
    .locator(`${ACTIVE} .exec-slot:not(.parked) .inline-pty:not(.exited)`)
    .filter({ hasText: `esc-ready-${token}` });
}

/** The execution block holding that pane (its header carries Fullscreen and Dock). */
function blockOf(page: Page, token: string): Locator {
  // `has` is resolved inside each candidate block, so it takes a pane selector relative to the
  // block — not `pane()`, whose `.desktop-content` prefix is an ancestor of every block.
  return page
    .locator(`${ACTIVE} .exec-slot:not(.parked) .execution-block`)
    .filter({ has: page.locator('.inline-pty:not(.exited)', { hasText: `esc-ready-${token}` }) });
}

/** Give the pane's terminal the keyboard the way a user does: click its rows. */
async function focusPane(p: Locator): Promise<void> {
  await p.locator('.xterm').click({ position: { x: 20, y: 6 } });
  await expect(p.locator('.xterm-helper-textarea')).toBeFocused({ timeout: 5_000 });
}

async function escapesReceived(p: Locator): Promise<number> {
  const text = await p.locator('.xterm').innerText().catch(() => '');
  return text.split('got-27-Escape').length - 1;
}

/** Press Escape in the pane and prove the process received ESC and the terminal kept focus. */
async function pressEscapeAndExpectDelivery(p: Locator, expectedTotal: number, where: string): Promise<void> {
  await focusPane(p);
  await p.page().keyboard.press('Escape');
  await expect
    .poll(() => escapesReceived(p), { timeout: 15_000, message: `ESC never reached the program (${where})` })
    .toBe(expectedTotal);
  await expect(p.locator('.xterm-helper-textarea'), `Escape took focus away from the terminal (${where})`)
    .toBeFocused();
  // The next key still goes to the same program: Escape did not hand the keyboard to the composer.
  await p.page().keyboard.press('x');
  await expect(p, `the key after Escape did not reach the program (${where})`)
    .toContainText('got-120-X', { timeout: 10_000 });
}

/** Ends the key echo so nothing is left running for the next test. */
async function quit(p: Locator): Promise<void> {
  if (!(await p.count())) return;
  await focusPane(p).catch(() => {});
  await p.page().keyboard.press('q').catch(() => {});
}

async function openInlineKeyEcho(page: Page, token: string): Promise<Locator> {
  await textarea(page).fill(`/x pwsh -NoLogo -NoProfile -EncodedCommand ${keyEcho(token)}`);
  await textarea(page).press('Enter');
  const p = pane(page, token);
  // A cold PTY pays PowerShellHost construction first (AGENTS.md); the marker is printed by the
  // program itself, so its arrival means ReadKey is about to run.
  await expect(p).toHaveCount(1, { timeout: 45_000 });
  return p;
}

/**
 * Docking a block makes it a desktop process of its own, and a `/tile` is one from the start; both
 * stay as process tabs (and in front) after their program ends, where resetAppState expects the
 * PowerShell process. Close every process but the first and bring that one forward.
 */
async function closeExtraProcesses(page: Page): Promise<void> {
  const processTabs = page.locator('.process-taskbar .process-tab');
  const accept = (d: { accept: () => Promise<void> }) => { void d.accept().catch(() => {}); };
  page.on('dialog', accept);
  try {
    for (let i = await processTabs.count(); i > 1; i--) {
      await processTabs.last().click({ button: 'middle' });
      // The taskbar hides itself once one process is left, so "fewer", not "i - 1".
      await expect.poll(() => processTabs.count(), { timeout: 10_000 }).toBeLessThan(i);
    }
    if (await processTabs.count()) await processTabs.first().click();
  } finally {
    page.off('dialog', accept);
  }
}

test.beforeEach(async ({ localPage }) => {
  // Also before: a run killed mid-test leaves its process in the persisted layout. The dock too:
  // it survives resetAppState, and a card an earlier spec left would make the count below 2.
  await closeDockedProcesses(localPage);
  await closeExtraProcesses(localPage);
  await resetAppState(localPage);
});

test.afterEach(async ({ localPage }) => {
  await closeExtraProcesses(localPage);
});

test('inline terminal: Escape reaches the program inline, full screen, and after a dock and restore', async ({ localPage: page }) => {
  test.setTimeout(150_000);
  const token = randomUUID().slice(0, 8);
  const p = await openInlineKeyEcho(page, token);
  try {
    await pressEscapeAndExpectDelivery(p, 1, 'inline block');

    // Full screen is the same component under another layout.
    const block = blockOf(page, token);
    await expect(block).toHaveCount(1);
    await block.locator('[data-action="fullscreen"]').click();
    await expect(block.locator('[data-action="fullscreen"]')).toHaveText(/Standard/, { timeout: 5_000 });
    await pressEscapeAndExpectDelivery(p, 2, 'full screen');
    await block.locator('[data-action="fullscreen"]').click();
    await expect(block.locator('[data-action="fullscreen"]')).toHaveText(/Fullscreen/, { timeout: 5_000 });

    // Docked to the rail and brought back: the block becomes a desktop process of its own, and the
    // terminal remounts and re-attaches to the same program, which still has its key loop running.
    await block.locator('[data-testid="execution-dock"]').click();
    const card = page.locator('aside.dock-sidebar .dock-card');
    await expect(card).toHaveCount(1, { timeout: 10_000 });
    await card.first().locator('.dock-restore').click();
    await expect(page.locator('aside.dock-sidebar .dock-card')).toHaveCount(0, { timeout: 10_000 });
    await expect(p, 'the restored terminal did not come back attached').toHaveCount(1, { timeout: 30_000 });
    await pressEscapeAndExpectDelivery(p, 3, 'restored from the dock');
  } finally {
    await quit(p);
  }
});

test('desktop tile: Escape reaches the tile\'s program', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  const token = randomUUID().slice(0, 8);
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -EncodedCommand ${keyEcho(token)}`);
  await textarea(page).press('Enter');
  const p = pane(page, token);
  await expect(p, 'the tile never showed its program').toHaveCount(1, { timeout: 45_000 });
  try {
    await pressEscapeAndExpectDelivery(p, 1, 'desktop tile');
  } finally {
    await quit(p);
  }
});

test('a side panel beside a focused terminal leaves Escape to the program, and still closes on Escape otherwise', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  const token = randomUUID().slice(0, 8);
  const p = await openInlineKeyEcho(page, token);
  const envPanel = page.locator('.env-panel');
  try {
    await page.locator('.status-bar .env-btn').click();
    await expect(envPanel).toBeVisible({ timeout: 10_000 });

    await pressEscapeAndExpectDelivery(p, 1, 'terminal with the ENV panel open');
    await expect(envPanel, 'Escape typed into the terminal closed the side panel').toBeVisible();

    // Not in a terminal: Escape is the panel's again.
    await textarea(page).focus();
    await page.keyboard.press('Escape');
    await expect(envPanel, 'Escape no longer closes the side panel outside a terminal').toHaveCount(0, { timeout: 5_000 });
  } finally {
    if (await envPanel.count()) await page.locator('.status-bar .env-btn').click().catch(() => {});
    await quit(p);
  }
});
