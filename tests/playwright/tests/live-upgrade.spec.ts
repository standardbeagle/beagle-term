// e2e: windows: local shell or ConPTY terminal
/**
 * A live upgrade of the session daemon is not a restart, and the window must not say it is.
 *
 * `--upgrade-daemon` hands every terminal to a new daemon process (docs/design/live-upgrade.md): the
 * programs keep running, the managers that owned them are rebuilt under the same ids. The window used to
 * read the new daemon's InstanceId as "the daemon that owned these is gone": the first session manager
 * to reconnect retired every other one on the host (`sm:retired`), so each pane was marked "lost ·
 * daemon restarted" with a Restart button, its stream was never reattached (the block went silent —
 * the upgrade's own result line never appeared in the block that ran it), and a "Session daemon
 * restarted" toast went up. The daemon now reports its lineage (`predecessorInstanceIds`) and the GUI
 * backend reads a successor as the same terminals.
 *
 * The scenario is the one that showed it: a ticking `/tile` (its own session manager) and, in the
 * PowerShell tab (another manager), an inline block that RUNS the upgrade. After it:
 *   - the block that ran the upgrade shows its result line (`BEAGLE_UPGRADE=OK`): output after the
 *     handover reaches the block;
 *   - the tile's ticks keep advancing in the window: its stream was reattached on the successor;
 *   - no pane shows an interruption marker, and no "Session daemon restarted" toast is raised.
 *
 * Opt-in (BEAGLE_E2E_LIVE_UPGRADE=1) and run ALONE: the upgrade replaces the shared E2E daemon, and a
 * sibling spec's PowerShell runspace does not move with it (live-upgrade.md §4).
 *
 *   BEAGLE_E2E_LIVE_UPGRADE=1 tman e2e1 tests/live-upgrade.spec.ts
 */

import { test, expect, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { existsSync } from 'node:fs';
import { resolve } from 'node:path';
import { closeAllSessions, textarea } from '../fixtures';
import { E2E_INSTANCE } from '../fixtures/remote-layout';

const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const psQuote = (value: string) => `'${value.replace(/'/g, "''")}'`;
const encode = (script: string) => Buffer.from(script, 'utf16le').toString('base64');

/** The dev build's session server: what the E2E backend's local daemon runs (LocalSessionBridge.FindServerBinary). */
function sessionServerDll(): string {
  const candidates: string[] = [];
  // A CI-style run (playwright starts its own stack) builds into BEAGLE_PLAYWRIGHT_BUILD_ROOT (fixtures/start-backend.mjs).
  const buildRoot = process.env.BEAGLE_PLAYWRIGHT_BUILD_ROOT;
  if (buildRoot) candidates.push(resolve(buildRoot, 'BeagleTerm.SessionServer/bin/Debug/net10.0/BeagleTerm.SessionServer.dll'));
  for (const config of ['Debug', 'Release']) {
    candidates.push(resolve(__dirname, `../../../src/BeagleTerm.SessionServer/bin/${config}/net10.0/BeagleTerm.SessionServer.dll`));
  }
  const found = candidates.find((dll) => existsSync(dll));
  if (found) return found;
  throw new Error(`BeagleTerm.SessionServer.dll is not built (looked in ${candidates.join(', ')})`);
}

/**
 * Every live terminal buffer on the page, by its text. Read from xterm's buffer, so a terminal that is mounted
 * but not in front (a parked block, a process tab behind another) is read too.
 */
async function terminalTexts(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    type Term = { buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } };
    const out: string[] = [];
    for (const el of Array.from(document.querySelectorAll('.xterm'))) {
      const term = (el as HTMLElement & { __beagleXterm?: Term }).__beagleXterm;
      if (!term) continue;
      const rows: string[] = [];
      for (let i = 0; i < term.buffer.active.length; i++) rows.push(term.buffer.active.getLine(i)?.translateToString(true) ?? '');
      out.push(rows.join('\n'));
    }
    return out;
  });
}

/**
 * Every terminal's text, joined. Not "the terminal holding a marker": a reattach repaints a terminal from the
 * daemon's screen, and a line that scrolled off it (or a resync's reset) is no longer there to find it by.
 */
async function allText(page: Page): Promise<string> {
  return (await terminalTexts(page)).join('\n----\n');
}

/** What the window showed, for a failure message. */
async function shown(page: Page): Promise<string> {
  const blocks = await page.locator('.xterm').count();
  return `${blocks} terminal(s):\n${(await allText(page)).split('\n').filter((l) => l.trim()).slice(-60).join('\n')}`;
}

function maxTick(text: string, token: string): number {
  let max = -1;
  for (const m of text.matchAll(new RegExp(`lu-tick-${token}-(\\d+)`, 'g'))) max = Math.max(max, Number(m[1]));
  return max;
}

test.describe('live daemon upgrade', () => {
  test.skip(
    process.env.BEAGLE_E2E_LIVE_UPGRADE !== '1',
    'live-upgrade is opt-in (set BEAGLE_E2E_LIVE_UPGRADE=1) — it replaces the shared session daemon; run it alone'
  );
  test.setTimeout(300_000);

  test('terminals keep running and updating, with no restart marker and no restart toast', async ({ browser }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const context = await browser.newContext();
    const page = await context.newPage();
    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });

      // ---- a ticking tile: its own process, its own session manager ---------------------------
      const ticker = `Write-Output 'lu-tile-ready-${token}'; $i = 0; ` +
        `while ($true) { Write-Output ('lu-tick-${token}-' + $i); $i++; Start-Sleep -Milliseconds 250 }`;
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${encode(ticker)}`);
      await textarea(page).press('Enter');
      await expect(processTabs(page), 'the tile did not become a desktop process').toHaveCount(2, { timeout: 30_000 });
      await expect.poll(async () => maxTick(await allText(page), token),
        { timeout: 45_000, message: 'the tile never started ticking' }).toBeGreaterThanOrEqual(3);

      // ---- the PowerShell tab runs the upgrade in an inline block ---------------------------
      const psTab = processTabs(page).first();
      await psTab.click();
      await expect(psTab).toHaveClass(/foreground/, { timeout: 10_000 });
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      // The instance is named explicitly: the E2E backend's daemon is `e2e` (or a lane's), and an upgrade
      // client that read another instance would address another daemon.
      const upgrade = `Write-Output 'lu-upgrade-start-${token}'; $env:BEAGLETERM_INSTANCE = ${psQuote(E2E_INSTANCE)}; ` +
        `dotnet ${psQuote(sessionServerDll())} --upgrade-daemon --local; Write-Output ('lu-upgrade-exit-${token}-' + $LASTEXITCODE); ` +
        // The shell block keeps printing on the successor: each line is read from the PTY by the NEW daemon.
        `foreach ($n in 1..8) { Start-Sleep -Milliseconds 250; Write-Output ('lu-after-${token}-' + $n) }`;
      await textarea(page).fill(`/x pwsh -NoLogo -NoProfile -EncodedCommand ${encode(upgrade)}`);
      await textarea(page).press('Enter');
      await expect.poll(() => allText(page), { timeout: 45_000 })
        .toContain(`lu-upgrade-start-${token}`);

      // The upgrade's result is printed AFTER the handover, so it is read from the PTY by the NEW daemon:
      // it reaches this block only if the block's stream was reattached on the successor.
      try {
        await expect.poll(() => allText(page), {
          timeout: 120_000,
          message: 'the block that ran the upgrade never showed its result line (its stream was not reattached)',
        }).toMatch(/BEAGLE_UPGRADE(=OK|_FAILED=|_NONE=)/);
      } catch (e) {
        await page.screenshot({ path: testInfo.outputPath('window-after-upgrade.png') }).catch(() => {});
        throw new Error(`${(e as Error).message}\n--- the window showed ${await shown(page)}`);
      }
      expect(await allText(page), `the upgrade did not complete: ${await shown(page)}`).toContain('BEAGLE_UPGRADE=OK');
      await expect.poll(() => allText(page), { timeout: 30_000 })
        .toContain(`lu-upgrade-exit-${token}-0`);
      await expect.poll(() => allText(page), {
        timeout: 30_000,
        message: 'the shell block stopped printing after the upgrade',
      }).toContain(`lu-after-${token}-8`);

      // ---- the tile's stream is live on the successor ----------------------------------------
      const before = maxTick(await allText(page), token);
      await expect.poll(async () => maxTick(await allText(page), token), {
        timeout: 60_000,
        message: 'the tile stopped updating in the window after the upgrade',
      }).toBeGreaterThan(before + 8);

      // ---- and nothing says it was a restart --------------------------------------------------
      await expect(page.locator('[data-testid="pane-interruption"]'), 'a pane was marked lost after a live upgrade')
        .toHaveCount(0);
      await expect(page.getByText('Session daemon restarted'), 'the restart toast was raised for a live upgrade')
        .toHaveCount(0);
      await expect(page.getByText(/lost · daemon restarted/), 'a terminal was listed lost after a live upgrade')
        .toHaveCount(0);
    } finally {
      await context.close();
    }
  });
});
