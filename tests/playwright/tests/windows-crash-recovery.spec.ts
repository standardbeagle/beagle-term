/**
 * The session server is killed for real, and the terminals carry on (docs/design/live-upgrade.md §10.7).
 *
 * On Windows a terminal lives in the PTY host, not in the session server, so it outlives a server that crashes. The
 * next server used to END it at start, because nothing told it what the terminal was. It now takes it over, and the
 * window must show that as what it is: the same terminals, still running, with nothing to dismiss.
 *
 * The scenario is a working day's: something running (a tile that ticks), and a shell sitting at its prompt with a
 * variable in it. The server is killed twice, the second time one that had itself taken the terminals over.
 *
 * Opt-in (BEAGLE_E2E_DAEMON_RESTART=1) like the other specs that kill the shared E2E daemon; run it ALONE:
 *
 *   BEAGLE_E2E_DAEMON_RESTART=1 tman e2e1 tests/windows-crash-recovery.spec.ts
 */

import { test, expect, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import {
  closeAllSessions, isWindows, resetAppState, restartSessionDaemon, textarea,
} from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted } from '../fixtures/layout-signals';
import { e2eTmpdir } from '../fixtures/temp';

const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const encode = (script: string) => Buffer.from(script, 'utf16le').toString('base64');
const psQuote = (value: string) => `'${value.replace(/'/g, "''")}'`;

/** Every live terminal buffer on the page, parked ones included. */
async function allText(page: Page): Promise<string> {
  return page.evaluate(() => {
    type Term = { buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } };
    const out: string[] = [];
    for (const el of Array.from(document.querySelectorAll('.xterm'))) {
      const term = (el as HTMLElement & { __beagleXterm?: Term }).__beagleXterm;
      if (!term) continue;
      for (let i = 0; i < term.buffer.active.length; i++) out.push(term.buffer.active.getLine(i)?.translateToString(true) ?? '');
    }
    return out.join('\n');
  });
}

/** Puts the keyboard in the terminal whose buffer holds `marker` (the tile is a pane beside it, so "the" terminal is not one). */
async function focusTerminalShowing(page: Page, marker: string): Promise<boolean> {
  return page.evaluate((wanted) => {
    type Term = { focus(): void; buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } };
    for (const el of Array.from(document.querySelectorAll('.xterm'))) {
      const term = (el as HTMLElement & { __beagleXterm?: Term }).__beagleXterm;
      if (!term) continue;
      for (let i = 0; i < term.buffer.active.length; i++) {
        if (!term.buffer.active.getLine(i)?.translateToString(true).includes(wanted)) continue;
        (el.querySelector('.xterm-helper-textarea') as HTMLElement | null)?.focus();
        return true;
      }
    }
    return false;
  }, marker);
}

const maxTick = (text: string, token: string) =>
  Math.max(-1, ...[...text.matchAll(new RegExp(`cr-tick-${token}-(\\d+)`, 'g'))].map((m) => Number(m[1])));
const isAlive = (pid: number) => { try { process.kill(pid, 0); return true; } catch { return false; } };

test.describe('the session server crashes', () => {
  test.skip(!isWindows, 'terminals live in the PTY host on Windows only');
  test.skip(
    process.env.BEAGLE_E2E_DAEMON_RESTART !== '1',
    'daemon-restart cases are opt-in (set BEAGLE_E2E_DAEMON_RESTART=1) — they kill the shared session daemon'
  );
  test.setTimeout(420_000);

  test('terminals keep running, stay on screen and take input, with nothing said to be lost', async ({ browser }) => {
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), 'beagle-crash-'));
    const pidOf = (name: string) => { try { return Number(readFileSync(join(dir, `${name}.pid`), 'utf8').trim()); } catch { return 0; } };
    const note = (name: string) => `$PID | Set-Content -LiteralPath ${psQuote(join(dir, `${name}.pid`))}; `;
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });
      await resetAppState(page);

      const ticker = `${note('build')}$i = 0; while ($true) { Write-Output ('cr-tick-${token}-' + $i); $i++; Start-Sleep -Milliseconds 250 }`;
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -EncodedCommand ${encode(ticker)}`);
      await textarea(page).press('Enter');
      await expect(processTabs(page), 'the tile did not become a desktop process').toHaveCount(2, { timeout: 30_000 });
      await expect.poll(async () => maxTick(await allText(page), token), { timeout: 45_000 }).toBeGreaterThanOrEqual(3);

      await processTabs(page).first().click();
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      const shell = `${note('shell')}$kept = 'cr-kept-${token}'; Write-Output 'cr-shell-ready-${token}'`;
      await textarea(page).fill(`/x pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${encode(shell)}`);
      await textarea(page).press('Enter');
      await expect.poll(() => allText(page), { timeout: 45_000 }).toContain(`cr-shell-ready-${token}`);
      await waitForLayoutPersisted(page, (ds) => ds.some((d) => (d.attachments ?? []).some((a) => a.kind === 'pty')));
      const pids = { build: pidOf('build'), shell: pidOf('shell') };
      expect(pids.build * pids.shell).toBeGreaterThan(0);
      // The server writes what its successor needs about once a second.
      await page.waitForTimeout(2_500);

      for (const crash of [1, 2]) {
        const before = maxTick(await allText(page), token);
        const killed = await restartSessionDaemon();
        expect(killed.length, 'no E2E session daemon was recorded: nothing to kill').toBeGreaterThan(0);

        // The programs: the same processes, not started again.
        expect(isAlive(pids.build), `crash ${crash}: the running program was ended`).toBe(true);
        expect(isAlive(pids.shell), `crash ${crash}: the shell was ended`).toBe(true);
        expect({ build: pidOf('build'), shell: pidOf('shell') }, `crash ${crash}: a program was started again`).toEqual(pids);

        // The window: no reload and no click. The tile's output goes on arriving.
        await expect.poll(async () => maxTick(await allText(page), token), {
          timeout: 60_000, message: `crash ${crash}: the tile stopped updating in the window`,
        }).toBeGreaterThan(before + 12);

        // The shell is the one it was: its variable is still there, and it takes what is typed.
        expect(await focusTerminalShowing(page, `cr-shell-ready-${token}`), `crash ${crash}: the shell's screen is not the one it had`).toBe(true);
        await page.keyboard.type(`Write-Output ('after-${crash}-' + $kept)`);
        await page.keyboard.press('Enter');
        await expect.poll(() => allText(page), {
          timeout: 30_000, message: `crash ${crash}: the shell did not answer, or not with its own variable`,
        }).toContain(`after-${crash}-cr-kept-${token}`);

        await expect(page.locator('[data-testid="pane-interruption"]'), 'a terminal that never stopped was marked lost').toHaveCount(0);
        await expect(page.locator('.execution-block').filter({ hasText: /session lost/i })).toHaveCount(0);
        // The next crash must find the notes of the server that took them over.
        await page.waitForTimeout(2_500);
      }
      for (const pid of Object.values(pids)) { try { process.kill(pid); } catch { /* gone */ } }
    } finally {
      await context.close();
      try { rmSync(dir, { recursive: true, force: true }); } catch { /* a file still held */ }
    }
  });
});
