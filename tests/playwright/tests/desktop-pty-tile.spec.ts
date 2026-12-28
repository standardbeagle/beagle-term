// e2e: linux
/**
 * A desktop-level PTY tile, end to end: created from the UI, alive across a reload, and ended by
 * shutting its desktop down.
 *
 * A tile is a desktop PROCESS whose whole content is one terminal (`/tile <command> [args...]`),
 * not a block inside a PowerShell tab. Each seam has unit tests (args persistence, the shared
 * create/restore renderer, the exact-process shutdown); this is the round trip a user makes, and
 * the only layer that proves the recorded state, the restore verdict and the DOM agree
 * (`.claude/rules/e2e-test-requirements.md`).
 *
 * The tile runs `pwsh -NoLogo -NoProfile -NoExit -EncodedCommand <script>`. The script writes the
 * shell's own $PID to a temp file and prints a ready marker, so:
 *   - the args are observable (the marker only appears if -EncodedCommand reached pwsh);
 *   - "still the same process after the reload" is provable ($PID typed after the reload must
 *     equal the recorded one — a respawn would print a different pid);
 *   - "shutdown stopped it" is checked against the OS, not the UI.
 *
 * Fresh BrowserContext per test, as persistence-reload.spec.ts: a worker-scoped page cannot be
 * reloaded independently.
 */

import { test, expect, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync, existsSync } from 'node:fs';
import { join } from 'node:path';
import {
  answerShutdown,
  closeAllSessions,
  textarea,
  tabs,
  xtermContainer,
  focusXterm,
  readXtermContent,
  addDesktop,
  desktopSidebar,
} from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted } from '../fixtures/layout-signals';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const psQuote = (value: string) => `'${value.replace(/'/g, "''")}'`;


/** True while the OS still has the process. `kill(pid, 0)` probes without signalling. */
function isAlive(pid: number): boolean {
  try {
    process.kill(pid, 0);
    return true;
  } catch (err) {
    // EPERM: it exists but belongs to someone we may not signal — still alive.
    return (err as NodeJS.ErrnoException).code === 'EPERM';
  }
}

async function typeInTile(page: Page, line: string): Promise<void> {
  await focusXterm(page);
  await page.keyboard.type(line);
  await page.keyboard.press('Enter');
}

test.describe('desktop-level PTY tile', () => {
  test.setTimeout(180_000);

  test('/tile creates a live tile that survives reload and is stopped by desktop shutdown', async ({ browser }) => {
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), 'beagle-tile-'));
    const pidPath = join(dir, 'tile.pid');
    const script = `[IO.File]::WriteAllText(${psQuote(pidPath)}, [string]$PID); Write-Output 'tile-ready-${token}'`;
    const encoded = Buffer.from(script, 'utf16le').toString('base64');

    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    let pid: number | undefined;

    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      // ---- create -------------------------------------------------------------------------
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${encoded}`);
      await textarea(page).press('Enter');

      // The tile is its own process tab on this desktop, and it is in front.
      await expect(processTabs(page), 'the tile did not become a desktop process').toHaveCount(2, { timeout: 30_000 });
      await expect(processTabs(page).last()).toHaveClass(/foreground/, { timeout: 10_000 });
      await expect(xtermContainer(page), 'the tile has no terminal').toBeVisible({ timeout: 30_000 });

      // The args reached pwsh: only -EncodedCommand prints the marker.
      await expect.poll(() => readXtermContent(page), { timeout: 30_000 }).toContain(`tile-ready-${token}`);
      await expect.poll(() => existsSync(pidPath), { timeout: 10_000 }).toBe(true);
      pid = Number(readFileSync(pidPath, 'utf8').trim());
      expect(pid, 'the tile wrote no pid').toBeGreaterThan(0);
      expect(isAlive(pid)).toBe(true);

      // Live: typing in the tile runs in it.
      await typeInTile(page, `Write-Output "typed-$PID-${token}"`);
      await expect.poll(() => readXtermContent(page), { timeout: 15_000 }).toContain(`typed-${pid}-${token}`);

      // The backend holds the tile with its daemon linkage — recorded when the spawn is answered,
      // and what restore verifies the tile against. (It used to be an 800ms sleep.)
      await waitForLayoutPersisted(page, (desktops) => desktops.some((d) => d.processes.some(
        (p) => p.type === 'pty' && !!p.daemonProcessId && (p.args ?? []).includes(encoded))));

      // ---- reload -------------------------------------------------------------------------
      await page.goto('/');
      await expect(tabs(page)).toHaveCount(1, { timeout: 30_000 });
      // The rail starts folded after a reload (it unfolds by itself only on the crossing from one
      // process to two), and a folded desktop shows no process rows to count: unfold it.
      const desktopRow = page.locator('[role="treeitem"][aria-selected="true"]').first();
      await expect.poll(async () => (await processTabs(page).count()) === 2
        || (await desktopRow.getAttribute('aria-expanded').catch(() => null)) === 'false',
        { timeout: 30_000, message: 'the tile was not restored' }).toBe(true);
      if ((await desktopRow.getAttribute('aria-expanded')) === 'false') {
        await desktopRow.focus();
        await page.keyboard.press('ArrowRight');
        await expect(desktopRow).toHaveAttribute('aria-expanded', 'true', { timeout: 5_000 });
      }
      await expect(processTabs(page), 'the tile was not restored').toHaveCount(2, { timeout: 30_000 });
      const tileTab = processTabs(page).filter({ hasText: 'PowerShell' }).last();
      await tileTab.click();
      await expect(tileTab).toHaveClass(/foreground/, { timeout: 10_000 });
      await expect(xtermContainer(page), 'the restored tile has no terminal').toBeVisible({ timeout: 30_000 });

      // The SAME shell, reattached — not a respawn: $PID is the recorded pid.
      await typeInTile(page, `Write-Output "after-reload-$PID-${token}"`);
      await expect.poll(() => readXtermContent(page), {
        timeout: 30_000,
        message: 'the restored tile is not live, or is a different process than the one created',
      }).toContain(`after-reload-${pid}-${token}`);
      expect(isAlive(pid)).toBe(true);

      // ---- isolation ----------------------------------------------------------------------
      // A second desktop shows none of the tile's output, and the tile keeps running.
      const tileDesktopName = (await tabs(page).nth(0).locator('.tab-name').textContent())?.trim() ?? '';
      expect(tileDesktopName).not.toBe('');
      // addDesktop, not clickNewDesktop: the latter only creates the desktop, it neither
      // activates nor connects it, so no command box ever appears on it.
      await addDesktop(page);
      await expect(tabs(page)).toHaveCount(2, { timeout: 10_000 });
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      await expect(page.locator(active)).not.toContainText(`tile-ready-${token}`);
      await expect(page.locator(active)).not.toContainText(`after-reload-${pid}-${token}`);
      expect(isAlive(pid)).toBe(true);

      // ---- shutdown -----------------------------------------------------------------------
      // Detach first (the tab close), which must keep the tile running; then Shut down, which
      // must end it. The same two-step act review-regressions.spec.ts drives.
      const tileDesktopTab = tabs(page).filter({ hasText: tileDesktopName }).first();
      await tileDesktopTab.hover();
      await tileDesktopTab.locator('.tab-close').click({ force: true });
      await expect(tabs(page)).toHaveCount(1, { timeout: 10_000 });

      const detachedHeader = desktopSidebar(page).locator('.detached-header');
      await expect(detachedHeader).toBeVisible({ timeout: 10_000 });
      if (await detachedHeader.getAttribute('aria-expanded') === 'false') await detachedHeader.click();
      const detached = desktopSidebar(page).locator('.detached-item').filter({ hasText: tileDesktopName });
      await expect(detached).toHaveCount(1, { timeout: 10_000 });
      expect(isAlive(pid), 'detaching the desktop ended the tile — detach is not shutdown').toBe(true);

      await detached.getByRole('button', { name: /^Shut down / }).click();
      await answerShutdown(page);
      await expect(detached, 'shutdown did not complete (a failed stop retains the desktop)')
        .toHaveCount(0, { timeout: 30_000 });

      // Verified against the OS, not the UI: the tile's shell is gone.
      const stoppedPid = pid;
      await expect.poll(() => isAlive(stoppedPid), {
        timeout: 20_000,
        message: 'desktop:shutdown left the tile process running',
      }).toBe(false);
    } finally {
      if (pid !== undefined && isAlive(pid)) {
        try { process.kill(pid); } catch { /* already gone */ }
      }
      await context.close();
      rmSync(dir, { recursive: true, force: true });
    }
  });

  // The tile's own header closes it: the × and the ⋯ menu's Close (process-close.ts) close the VIEW of a program
  // still running and leave it running on the dock, asking nothing (panel-close.ts). Its dock card's Shut down is
  // what ends it, after one question.
  test('the header × docks a running tile without asking; its dock card shuts it down', async ({ browser }) => {
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), 'beagle-tile-close-'));
    const pidPath = join(dir, 'tile.pid');
    const script = `[IO.File]::WriteAllText(${psQuote(pidPath)}, [string]$PID); Write-Output 'tile-ready-${token}'`;
    const encoded = Buffer.from(script, 'utf16le').toString('base64');

    const context = await browser.newContext();
    const page = await context.newPage();
    let pid: number | undefined;

    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${encoded}`);
      await textarea(page).press('Enter');
      await expect(processTabs(page), 'the tile did not become a desktop process').toHaveCount(2, { timeout: 30_000 });
      await expect.poll(() => readXtermContent(page), { timeout: 30_000 }).toContain(`tile-ready-${token}`);
      await expect.poll(() => existsSync(pidPath), { timeout: 10_000 }).toBe(true);
      pid = Number(readFileSync(pidPath, 'utf8').trim());
      expect(isAlive(pid)).toBe(true);

      // ⋯ ends with the rail menu's own Close.
      const header = page.locator(`${active} .execution-block`).filter({ has: page.locator('[data-testid="pane-close"]') }).first();
      await header.locator('[data-testid="pane-more"]').click();
      const menuClose = page.locator('[data-testid="pane-menu"] [data-testid="pane-menu-close"]');
      await expect(menuClose).toHaveText('Close (keeps running on the dock)');
      await page.keyboard.press('Escape');
      await expect(menuClose).toHaveCount(0);

      // ×: the view goes to the dock, nothing is asked, nothing is ended.
      const x = header.locator('[data-testid="pane-close"]');
      // One handler for the whole test: a `once` that never fires (the × must ask nothing) would
      // still be waiting, and take the shutdown's question before the next one could.
      let asked = '';
      let acceptNext = false;
      page.on('dialog', (d) => { asked = d.message(); void (acceptNext ? d.accept() : d.dismiss()); });
      await x.click();
      const card = page.getByTestId('dock-card').filter({ has: page.getByTestId('dock-shutdown') }).first();
      await expect(card, 'the closed tile is not on the dock').toBeVisible({ timeout: 5_000 });
      expect(asked, 'the × asked a question').toBe('');
      await expect(processTabs(page)).toHaveCount(2);
      expect(isAlive(pid), 'closing the view ended the program').toBe(true);

      // Shut down, from the dock card, after one question: the tile goes, and so does its program.
      acceptNext = true;
      await card.getByTestId('dock-shutdown').click();
      await expect.poll(() => asked, { timeout: 5_000 }).toMatch(/^Close ".+"\? This ends what it is running\.$/);
      await expect.poll(() => processTabs(page).count(), { timeout: 15_000 }).toBeLessThan(2);
      const closedPid = pid;
      await expect.poll(() => isAlive(closedPid), { timeout: 20_000, message: 'Close left the tile running' }).toBe(false);
    } finally {
      if (pid !== undefined && isAlive(pid)) {
        try { process.kill(pid); } catch { /* already gone */ }
      }
      await context.close();
      rmSync(dir, { recursive: true, force: true });
    }
  });
});
