// e2e: windows: local shell or ConPTY terminal
import { test, expect } from '../fixtures/shared';
import type { Locator, Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeDockedProcesses, resetAppState, textarea, statusMenu } from '../fixtures/index';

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
  // A desktop with several processes comes back folded in the rail (the unfolded set is not kept
  // across a reload), and a folded desktop has no rows to close: unfold it first (ArrowRight on its
  // row), as dock.spec's addSecondProcess does. Left folded, a tile an earlier test made stayed in
  // front and the next reset found "A terminal is in front".
  const folded = page.locator('[role="treeitem"][aria-selected="true"][aria-expanded="false"]');
  if (await folded.count()) {
    await folded.first().focus();
    await page.keyboard.press('ArrowRight');
    await expect(page.locator('[role="treeitem"][aria-selected="true"][aria-expanded="true"]')).toHaveCount(1, { timeout: 5_000 }).catch(() => {});
  }
  const processTabs = page.locator('.children[data-active] [data-testid="process-row"]');
  const accept = (d: { accept: () => Promise<void> }) => { void d.accept().catch(() => {}); };
  page.on('dialog', accept);
  try {
    for (let i = await processTabs.count(); i > 1; i--) {
      // Middle-click is a row's Close: a running process docks first (the view closes, the work
      // keeps running), and a docked one ends after one question. The taskbar hides itself once one
      // process is left, so "fewer", not "i - 1".
      await expect(async () => {
        await processTabs.last().click({ button: 'middle' });
        await expect.poll(() => processTabs.count(), { timeout: 2_000 }).toBeLessThan(i);
      }).toPass({ timeout: 20_000 });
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
    await block.locator('[data-testid="pane-dock"]').click();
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
    await statusMenu(page, 'env');
    await expect(envPanel).toBeVisible({ timeout: 10_000 });

    await pressEscapeAndExpectDelivery(p, 1, 'terminal with the ENV panel open');
    await expect(envPanel, 'Escape typed into the terminal closed the side panel').toBeVisible();

    // Not in a terminal: Escape is the panel's again.
    await textarea(page).focus();
    await page.keyboard.press('Escape');
    await expect(envPanel, 'Escape no longer closes the side panel outside a terminal').toHaveCount(0, { timeout: 5_000 });
  } finally {
    if (await envPanel.count()) await statusMenu(page, 'env').catch(() => {});
    await quit(p);
  }
});

/**
 * A focused terminal holds the whole keyboard. xterm cancels every key it sends to the program,
 * but a modified key it has no sequence for (Ctrl+=, Ctrl+-, Ctrl+Shift+R/I/J once xterm declines them)
 * used to fall through to the page and then to WebView2's accelerators — zoom, reload, DevTools.
 * The one key that still leaves is Ctrl+Shift+Tab, and it goes to the command input of the same
 * desktop, which the hint under the terminal says while the terminal has the keyboard.
 */
test('a focused terminal keeps every key from the page, and Ctrl+Shift+Tab hands the keyboard back to the command input', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  const token = randomUUID().slice(0, 8);
  const p = await openInlineKeyEcho(page, token);
  try {
    // Record, for every keydown, whether it reached the window's bubble phase and whether anything
    // cancelled its default (read after dispatch, so the cancellation is visible).
    await page.evaluate((marker) => {
      const w = window as unknown as { __kb: { key: string; bubbled: boolean; prevented: boolean }[]; __marker: string };
      w.__kb = [];
      w.__marker = marker;
      const reached = new WeakSet<Event>();
      window.addEventListener('keydown', (e) => { reached.add(e); });
      window.addEventListener('keydown', (e) => {
        // A lone modifier's own keydown passes through by design: it types nothing and does nothing.
        if (['Control', 'Shift', 'Alt', 'Meta'].includes(e.key)) return;
        setTimeout(() => w.__kb.push({ key: `${e.ctrlKey ? 'C+' : ''}${e.shiftKey ? 'S+' : ''}${e.key}`, bubbled: reached.has(e), prevented: e.defaultPrevented }), 0);
      }, true);
    }, token);
    const probe = () => page.evaluate(() => (window as unknown as { __kb: unknown[] }).__kb);

    await focusPane(p);
    await expect(page.locator(`${ACTIVE} [data-testid="focus-hint"] kbd`), 'the hint does not name the way out of the terminal')
      .toHaveText('Ctrl+Shift+Tab', { timeout: 5_000 });

    // On half a screen, too: the hint stays in the entry, so the machine beside it can still be picked.
    const wide = page.viewportSize()!;
    try {
      for (const width of [960, 683]) {
        await page.setViewportSize({ width, height: 1040 });
        await expect(page.locator(`${ACTIVE} [data-testid="focus-hint"] kbd`)).toBeVisible();
        await page.locator(`${ACTIVE} [data-testid="console-target"]`).click({ trial: true, timeout: 5_000 });
        // Where the entry is short, the keys stand in its text's place, never over it.
        const shown = await page.locator(`${ACTIVE} .input-wrapper`).evaluate((el) => ({
          short: el.clientWidth < 28 * parseFloat(getComputedStyle(el).fontSize),
          text: [...el.querySelectorAll('.entry-placeholder')].map((text) => getComputedStyle(text).visibility),
          keysCut: el.querySelector('[data-testid="focus-hint"]')!.scrollWidth - el.querySelector('[data-testid="focus-hint"]')!.clientWidth,
        }));
        expect(shown.keysCut, `the way out is cut in a window ${width} px wide`).toBeLessThanOrEqual(0);
        if (shown.short) expect(shown.text, `the entry's text lies under the hint in a window ${width} px wide`).toEqual(['hidden']);
      }
      // Nor over a line left in it: where the entry is short, the hint makes way.
      const left = 'echo a line that was left here';
      await textarea(page).fill(left);
      await focusPane(p);
      let besideIt = 0; // How often the entry was neither short nor wide: where the keys stand alone.
      for (const width of [1366, 1100, 960, 880, 820, 760, 683]) {
        await page.setViewportSize({ width, height: 1040 });
        const { room, gap } = await page.locator(`${ACTIVE} .input-wrapper`).evaluate((el, line) => {
          const room = el.clientWidth / parseFloat(getComputedStyle(el).fontSize);
          const hint = el.querySelector('[data-testid="focus-hint"] kbd')!.getBoundingClientRect();
          if (hint.width === 0) return { room, gap: null };
          const entry = el.querySelector('textarea')!;
          const style = getComputedStyle(entry);
          const pen = document.createElement('canvas').getContext('2d')!;
          pen.font = `${style.fontSize} ${style.fontFamily}`;
          return { room, gap: hint.left - entry.getBoundingClientRect().left - parseFloat(style.paddingLeft) - pen.measureText(line).width };
        }, left);
        if (room <= 28) continue;
        if (room <= 44) besideIt++;
        expect(gap, `the way out is not shown in a window ${width} px wide`).not.toBeNull();
        expect(gap, `the hint lies over the line left in the entry in a window ${width} px wide`).toBeGreaterThanOrEqual(0);
      }
      expect(besideIt, 'no window gave the entry the width in which the keys stand alone').toBeGreaterThan(0);
      const short = await page.locator(`${ACTIVE} .input-wrapper`)
        .evaluate((el) => el.clientWidth < 28 * parseFloat(getComputedStyle(el).fontSize));
      expect(short, 'the entry is not short in a window 683 px wide').toBe(true);
      await expect(page.locator(`${ACTIVE} [data-testid="focus-hint"]`)).toBeHidden();
    } finally {
      await page.setViewportSize(wide);
    }
    await expect(page.locator(`${ACTIVE} [data-testid="focus-hint"]`)).toBeVisible();
    await textarea(page).fill('');
    await focusPane(p);
    // Clearing the entry pressed a key there: only the terminal's own keys count from here.
    await page.evaluate(() => { (window as unknown as { __kb: unknown[] }).__kb.length = 0; });

    for (const chord of ['Control+Equal', 'Control+Minus', 'Control+Shift+R', 'Control+Shift+I', 'Control+Shift+J']) {
      await page.keyboard.press(chord);
    }
    await expect.poll(async () => (await probe()).length, { timeout: 5_000 }).toBeGreaterThanOrEqual(5);
    const seen = (await probe()) as { key: string; bubbled: boolean; prevented: boolean }[];
    for (const k of seen) {
      expect(k.bubbled, `${k.key} escaped the terminal to the page`).toBe(false);
      expect(k.prevented, `${k.key} was left to the browser's own shortcuts`).toBe(true);
    }
    expect(await page.evaluate(() => (window as unknown as { __marker?: string }).__marker), 'the page reloaded').toBe(token);
    await expect(p.locator('.xterm-helper-textarea'), 'a swallowed chord took focus from the terminal').toBeFocused();

    // Ordinary typing still reaches the program.
    await page.keyboard.press('a');
    await expect(p).toContainText('got-97-A', { timeout: 10_000 });

    // The way out: the command input of this desktop, not another desktop.
    const activeDesktop = () => page.locator('#store-debug').getAttribute('data-active-id');
    const desktopBefore = await activeDesktop();
    await page.keyboard.press('Control+Shift+Tab');
    await expect(textarea(page), 'Ctrl+Shift+Tab did not release the keyboard to the command input').toBeFocused({ timeout: 5_000 });
    expect(await activeDesktop(), 'Ctrl+Shift+Tab switched desktops instead of releasing the terminal').toBe(desktopBefore);
    await expect(p, 'the eject chord was sent to the program').not.toContainText('got-9-Tab');
  } finally {
    await quit(p);
  }
});

/**
 * A terminal block's header says where it runs and where it is: the host, the directory the
 * program was started in, then whatever directory and title the program reports in-band
 * (OSC 9;9 / OSC 7 for the directory, OSC 0/2 for the title).
 */
test('a terminal block header shows its directory (no host on this computer), and follows what the program reports', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  const token = randomUUID().slice(0, 8);
  // One that exists on the daemon's own system: a report of any other is not taken.
  const reportedDir = process.platform === 'win32' ? 'C:\\Windows\\System32' : '/usr/bin';
  const script =
    `Write-Output ('esc-ready-' + '${token}');` +
    "[Console]::Out.Write([char]27 + ']9;9;\"" + reportedDir + "\"' + [char]7);" +
    `[Console]::Out.Write([char]27 + ']2;beagle-title-${token}' + [char]7);` +
    "while ($true) { $k = [Console]::ReadKey($true); if ($k.KeyChar -eq 'q') { break } }";
  await textarea(page).fill(`/x pwsh -NoLogo -NoProfile -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
  await textarea(page).press('Enter');
  const p = pane(page, token);
  await expect(p).toHaveCount(1, { timeout: 45_000 });
  try {
    const header = blockOf(page, token).locator('.command-header');
    // The program's own title is in the title's tooltip (one header row, core-state UI Decision 2).
    await expect(header.locator('[data-testid="tile-title"]'), 'the program\'s title never reached the header')
      .toHaveAttribute('title', new RegExp(`beagle-title-${token}`), { timeout: 10_000 });
    // Every tile names its machine; on the desktop's own machine as plain text, never the chip.
    await expect(header.locator('[data-testid="pty-host"]')).not.toHaveClass(/chip/);
    // The title's place piece (the project, else its folder, by default) carries the directory and its card.
    await expect(header.locator('[data-testid="tile-title"] [data-path]'), 'the directory the program reported never reached the header')
      .toHaveAttribute('data-path', reportedDir, { timeout: 10_000 });
  } finally {
    await quit(p);
  }
});
