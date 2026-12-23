// e2e: windows: local shell or ConPTY terminal
/**
 * The session server hangs, for real: its process is suspended, so it is there, its socket is open, and it answers nothing.
 *
 * The window showed nothing at all then, for as long as it lasted. It now says so after about half a minute, with a
 * button; it does not restart the server by itself. The terminals live in the PTY host, so a restart keeps their
 * programs running, which the text promises and this checks.
 *
 * Opt-in (BEAGLE_E2E_DAEMON_RESTART=1) like the other specs that end the shared E2E daemon; run it ALONE:
 *
 *   BEAGLE_E2E_DAEMON_RESTART=1 tman e2e1 tests/windows-hung-server.spec.ts
 */

import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { closeAllSessions, e2eSessionDaemons, isWindows, resetAppState, textarea, unfoldActiveDesktop } from '../fixtures';

const bar = (page: Page) => page.getByTestId('local-server-bar');
const isAlive = (pid: number) => { try { process.kill(pid, 0); return true; } catch { return false; } };
const daemon = () => e2eSessionDaemons()[0]?.pid ?? 0;

function setSuspended(pid: number, suspended: boolean): void {
  const call = suspended ? 'NtSuspendProcess' : 'NtResumeProcess';
  execFileSync('powershell', ['-NoLogo', '-NoProfile', '-Command',
    `Add-Type -Namespace N -Name P -MemberDefinition '[DllImport("ntdll.dll")] public static extern int ${call}(IntPtr h);'; ` +
    `exit [N.P]::${call}((Get-Process -Id ${pid}).Handle)`], { timeout: 30_000, windowsHide: true });
}

test.describe('a session server that hangs', () => {
  test.skip(!isWindows, 'suspends a Windows process');
  test.skip(
    process.env.BEAGLE_E2E_DAEMON_RESTART !== '1',
    'daemon-restart cases are opt-in (set BEAGLE_E2E_DAEMON_RESTART=1): they end the shared session daemon'
  );
  test.setTimeout(300_000);

  test('is said after about 30 s and taken back when it recovers; Restart it keeps the terminal running', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
    const hung = { pid: 0 };
    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });
      await resetAppState(page);
      // A terminal whose program is found by its own command line.
      const token = `hung-${Date.now()}`;
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -Command "'${token}'"`);
      await textarea(page).press('Enter');
      await expect(page.locator('.children[data-active] [data-testid="process-row"]')).toHaveCount(2, { timeout: 30_000 });
      const program = () => Number(execFileSync('powershell', ['-NoLogo', '-NoProfile', '-Command',
        `(Get-CimInstance Win32_Process -Filter "Name='pwsh.exe'" | Where-Object { $_.ProcessId -ne $PID -and $_.CommandLine -like '*-NoExit*${token}*' } | Select-Object -First 1).ProcessId`],
        { encoding: 'utf8', timeout: 30_000, windowsHide: true }).trim()) || 0;
      await expect.poll(program, { timeout: 30_000 }).toBeGreaterThan(0);
      const terminal = program();
      await page.waitForTimeout(2_500); // the server writes what its successor needs about once a second

      // It hangs, is said, and recovers: the line goes by itself and nothing was restarted.
      hung.pid = daemon();
      let at = Date.now();
      setSuspended(hung.pid, true);
      await expect(bar(page), 'a hung server was never said').toContainText("isn't answering", { timeout: 90_000 });
      const saidAfter = (Date.now() - at) / 1000;
      console.log(`[hung-server] said after ${saidAfter.toFixed(0)} s`);
      expect(saidAfter).toBeGreaterThan(12);
      await expect(bar(page)).toContainText('Programs in your terminals are still running');
      expect(daemon(), 'the server was restarted without being asked').toBe(hung.pid);
      setSuspended(hung.pid, false);
      await expect(bar(page), 'it answers again and the window still says it does not').toHaveCount(0, { timeout: 45_000 });
      expect(daemon()).toBe(hung.pid);

      // It hangs again, and the user presses the button.
      setSuspended(hung.pid, true);
      await expect(page.getByTestId('local-server-restart')).toBeVisible({ timeout: 90_000 });
      at = Date.now();
      await page.getByTestId('local-server-restart').click();
      await expect.poll(() => (daemon() !== hung.pid && isAlive(daemon()) ? daemon() : 0),
        { timeout: 45_000, message: 'no other server was started' }).toBeGreaterThan(0);
      expect(isAlive(hung.pid), 'the hung server is still there').toBe(false);
      await expect(bar(page)).toHaveCount(0, { timeout: 30_000 });
      console.log(`[hung-server] back ${((Date.now() - at) / 1000).toFixed(0)} s after the press`);
      hung.pid = 0;

      expect(isAlive(terminal), 'the restart ended the program in the terminal, which the window said it would not').toBe(true);
      await unfoldActiveDesktop(page);
      await expect(page.locator('.children[data-active] [data-testid="process-row"]')).toHaveCount(2);
      await expect(page.locator('[data-testid="pane-interruption"]'), 'the terminal was marked lost').toHaveCount(0);
      process.kill(terminal);
    } finally {
      if (hung.pid && isAlive(hung.pid)) { try { setSuspended(hung.pid, false); } catch { /* gone */ } }
      await context.close();
    }
  });
});
