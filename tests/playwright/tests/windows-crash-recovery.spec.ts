// e2e: windows: local shell or ConPTY terminal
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
 * Then a machine too busy to start a server quickly, which is how running programs were lost although the server took
 * them over: the window killed each slow server, and the fourth gave them up. The spec slows the next server down by a
 * stated time (SlowStartForTests; needs BEAGLE_E2E_SLOW_START=<absolute file path> in the backend's environment and
 * this spec's: the spec writes that file, the server reads it).
 *
 * Opt-in (BEAGLE_E2E_DAEMON_RESTART=1) like the other specs that kill the shared E2E daemon; run it ALONE:
 *
 *   BEAGLE_E2E_DAEMON_RESTART=1 tman e2e1 tests/windows-crash-recovery.spec.ts
 */

import { test, expect, type Browser, type Page } from '@playwright/test';
import { execFileSync, spawn, type ChildProcess } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { isAbsolute, join } from 'node:path';
import {
  closeAllSessions, e2ePtyHosts, isWindows, resetAppState, restartSessionDaemon, textarea,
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


/** What the next session server is slowed down by, and how long the terminal may then stand still. */
interface Crash { start?: number; session?: number; silentMs?: number; pressRestart?: boolean; hostSilentMs?: number }
/** Stops or resumes every thread of a process: it is there and answers nothing. */
function setSuspended(pid: number, suspended: boolean): void {
  execFileSync('powershell', ['-NoLogo', '-NoProfile', '-Command',
    `Add-Type -Namespace N -Name P -MemberDefinition '[DllImport("ntdll.dll")] public static extern int ${suspended ? 'NtSuspendProcess' : 'NtResumeProcess'}(IntPtr h);'; ` +
    `exit [N.P]::${suspended ? 'NtSuspendProcess' : 'NtResumeProcess'}((Get-Process -Id ${pid}).Handle)`], { timeout: 60_000, windowsHide: true });
}
const slowFile = process.env.BEAGLE_E2E_SLOW_START ?? '';

test.describe('the session server crashes', () => {
  test.skip(!isWindows, 'terminals live in the PTY host on Windows only');
  test.skip(
    process.env.BEAGLE_E2E_DAEMON_RESTART !== '1',
    'daemon-restart cases are opt-in (set BEAGLE_E2E_DAEMON_RESTART=1) — they kill the shared session daemon'
  );
  test.setTimeout(600_000);

  test.afterEach(() => { if (slowFile) rmSync(slowFile, { force: true }); });

  // BEAGLE_E2E_BUSY_CORES=n: a machine with no time to spare. The backend and what it starts (each later server)
  // share n cores with twice as many loops that never wait. Nothing outside this run is slowed, and it uses n cores at most.
  const busyCores = Number(process.env.BEAGLE_E2E_BUSY_CORES ?? 0);
  let burners: ChildProcess[] = [];
  test.beforeAll(async () => {
    if (!isWindows || !(busyCores > 0)) return;
    const mask = 2 ** busyCores - 1;
    // Its pid from /health: on Windows the port itself belongs to the kernel (HTTP.sys).
    const { pid } = await (await fetch(`http://127.0.0.1:${process.env.BACKEND_PORT ?? 5280}/health`)).json() as { pid: number };
    expect(pid).toBeGreaterThan(4);
    const pin = `$ErrorActionPreference = 'Stop'; $p = Get-Process -Id ${pid}; $p.ProcessorAffinity = [IntPtr]${mask}; "pinned $($p.ProcessName) ${pid}"`;
    const pinned = execFileSync('pwsh', ['-NoProfile', '-EncodedCommand', encode(pin)], { encoding: 'utf8' }).trim();
    console.log(`[busy] ${busyCores} cores: ${pinned}`);
    expect(pinned, 'the backend was not slowed down').toContain(`${pid}`);
    const burn = `$me = [Diagnostics.Process]::GetCurrentProcess(); $me.ProcessorAffinity = [IntPtr]${mask}
      while (Get-Process -Id ${process.pid} -ErrorAction SilentlyContinue) { for ($i = 0; $i -lt 5000000; $i++) { } }`;
    burners = Array.from({ length: busyCores * 2 }, () => spawn('pwsh', ['-NoProfile', '-EncodedCommand', encode(burn)], { stdio: 'ignore', windowsHide: true }));
  });
  test.afterAll(() => burners.forEach((b) => b.kill()));

  test('terminals keep running, stay on screen and take input, with nothing said to be lost', ({ browser }) =>
    crashAndCarryOn(browser, [{}, {}]));

  for (const [name, crash] of [
    ['its PowerShell session takes 12 s to build', { session: 12_000 }],
    ['its PowerShell session takes 70 s to build', { session: 70_000 }],
    ['it takes 90 s before it serves at all', { start: 90_000, silentMs: 150_000 }],
    ['it is stuck, and the user restarts it', { start: 900_000, silentMs: 120_000, pressRestart: true }],
    ['the process that runs the terminals does not answer it for 75 s', { silentMs: 150_000, hostSilentMs: 75_000 }],
  ] as [string, Crash][]) {
    test(`the same when the next server is slow: ${name}`, ({ browser }) => {
      test.skip(!isAbsolute(slowFile), 'needs BEAGLE_E2E_SLOW_START=<absolute file path> for the backend and the spec');
      return crashAndCarryOn(browser, [crash]);
    });
  }

  async function crashAndCarryOn(browser: Browser, crashes: Crash[]) {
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

      // A real build that is still going when the server dies, and has to finish.
      const slowest = Math.max(0, ...crashes.map((c) => (c.pressRestart ? 90_000 : c.start ?? 0) + (c.session ?? 0)));
      writeFileSync(join(dir, 'long.proj'),
        `<Project><Target Name="Build"><Exec Command="ping -n ${Math.round(45 + slowest / 1000)} 127.0.0.1" /></Target></Project>`);
      const compile = `${note('compile')}dotnet build --no-restore -tl:off -v:normal ${psQuote(join(dir, 'long.proj'))}; $LASTEXITCODE | Set-Content -LiteralPath ${psQuote(join(dir, 'compile.exit.pid'))}; Start-Sleep 600`;
      await processTabs(page).first().click();
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -EncodedCommand ${encode(compile)}`);
      await textarea(page).press('Enter');
      await expect(processTabs(page)).toHaveCount(3, { timeout: 30_000 });
      await expect.poll(() => allText(page), { timeout: 45_000, message: 'the build did not start' }).toContain('127.0.0.1');

      await processTabs(page).first().click();
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      const shell = `${note('shell')}$kept = 'cr-kept-${token}'; Write-Output 'cr-shell-ready-${token}'`;
      await textarea(page).fill(`/x pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${encode(shell)}`);
      await textarea(page).press('Enter');
      await expect.poll(() => allText(page), { timeout: 45_000 }).toContain(`cr-shell-ready-${token}`);
      await waitForLayoutPersisted(page, (ds) => ds.some((d) => (d.attachments ?? []).some((a) => a.kind === 'pty')));
      const pids = { build: pidOf('build'), shell: pidOf('shell'), compile: pidOf('compile') };
      expect(pids.build * pids.shell * pids.compile).toBeGreaterThan(0);
      // The server writes what its successor needs about once a second.
      await page.waitForTimeout(2_500);

      let crash = 0;
      for (const slow of crashes) {
        crash++;
        if (slow.start || slow.session) writeFileSync(slowFile, `start=${slow.start ?? 0}\nsession=${slow.session ?? 0}\n`);
        const before = maxTick(await allText(page), token);
        console.log(`[crash ${crash}] pids before: ${JSON.stringify(pids)}`);
        const at = Date.now();
        const hosts = slow.hostSilentMs ? e2ePtyHosts() : [];
        if (slow.hostSilentMs) {
          expect(hosts.length, 'no PTY host was found for this instance').toBeGreaterThan(0);
          for (const host of hosts) setSuspended(host, true);
          setTimeout(() => { for (const host of hosts) try { setSuspended(host, false); } catch { /* gone */ } }, slow.hostSilentMs);
        }
        const back = restartSessionDaemon(240_000);
        if (slow.start) {
          const bar = page.locator('[data-testid="local-server-bar"]');
          await expect(bar.getByTestId('local-server-starting'), 'how long it has taken is not shown').toBeVisible({ timeout: 30_000 });
          await expect(bar).toContainText('Programs in your terminals keep running');
          expect(await bar.getByTestId('local-server-restart').count(), 'offered at once').toBe(0);
          const restart = bar.getByTestId('local-server-restart');
          await expect(restart, 'no way out of a server that does not start').toBeVisible({ timeout: 80_000 });
          await expect(bar).toContainText('ends only the process that is starting');
          if (slow.pressRestart) {
            rmSync(slowFile, { force: true });
            await restart.click();
          }
        }
        const killed = await back;
        console.log(`[crash ${crash}] the next server answered after ${((Date.now() - at) / 1000).toFixed(1)} s`);
        expect(killed.length, 'no E2E session daemon was recorded: nothing to kill').toBeGreaterThan(0);

        // The programs: the same processes, not started again.
        expect(isAlive(pids.build), `crash ${crash}: the running program was ended`).toBe(true);
        expect(isAlive(pids.shell), `crash ${crash}: the shell was ended`).toBe(true);
        expect(isAlive(pids.compile), `crash ${crash}: the running build was ended`).toBe(true);
        expect({ build: pidOf('build'), shell: pidOf('shell'), compile: pidOf('compile') }, `crash ${crash}: a program was started again`).toEqual(pids);

        console.log(`[crash ${crash}] pids after:  ${JSON.stringify({ build: pidOf('build'), shell: pidOf('shell'), compile: pidOf('compile') })}, all running`);

        // The window: no reload and no click. The tile's output goes on arriving.
        await expect.poll(async () => maxTick(await allText(page), token), {
          timeout: slow.silentMs ?? 60_000, message: `crash ${crash}: the tile stopped updating in the window`,
        }).toBeGreaterThan(before + 12);

        // The shell is the one it was: its variable is still there, and it takes what is typed.
        await expect.poll(() => focusTerminalShowing(page, `cr-shell-ready-${token}`), {
          timeout: 20_000, message: `crash ${crash}: the shell's screen is not the one it had`,
        }).toBe(true);
        await page.keyboard.type(`Write-Output ('after-${crash}-' + $kept)`);
        await page.keyboard.press('Enter');
        await expect.poll(() => allText(page), {
          timeout: 30_000, message: `crash ${crash}: the shell did not answer, or not with its own variable`,
        }).toContain(`after-${crash}-cr-kept-${token}`);

        await expect(page.locator('[data-testid="pane-interruption"]'), 'a terminal that never stopped was marked lost').toHaveCount(0);
        await expect(page.locator('.execution-block').filter({ hasText: /session lost|cut off, not run again/i })).toHaveCount(0);
        if (slow.session) {
          // The PowerShell session comes back late, as the one it was, and still nothing is called lost.
          await processTabs(page).first().click();
          await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 150_000 });
          await textarea(page).fill(`Write-Output ('session-' + '${token}')`);
          await textarea(page).press('Enter');
          await expect(page.locator('.execution-block').filter({ hasText: `session-${token}` }).last()).toBeVisible({ timeout: 150_000 });
          await expect(page.locator('[data-testid="pane-interruption"]')).toHaveCount(0);
        }
        // The next crash must find the notes of the server that took them over.
        await page.waitForTimeout(2_500);
      }
      await expect.poll(() => { try { return readFileSync(join(dir, 'compile.exit.pid'), 'utf8').trim(); } catch { return 'still building'; } }, {
        timeout: 180_000, message: 'the build that was running through the crash did not finish',
      }).toBe('0');
      expect(Object.values(pids).every(isAlive), 'a program was ended after the crash').toBe(true);
      for (const pid of Object.values(pids)) { try { process.kill(pid); } catch { /* gone */ } }
    } finally {
      await context.close();
      try { rmSync(dir, { recursive: true, force: true }); } catch { /* a file still held */ }
    }
  }
});
