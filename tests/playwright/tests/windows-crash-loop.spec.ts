// e2e: windows: local shell or ConPTY terminal
/**
 * A session server that goes down again as soon as it is up, for real: every server the window starts is killed.
 *
 * The window used to start another about every four seconds for as long as it was open, and say nothing. It now stops
 * after LocalSessionBridgeManager.MaxRestarts losses in three minutes, says so in its action bar, starts none for a
 * request either, and starts one again when asked.
 *
 * Opt-in (BEAGLE_E2E_DAEMON_RESTART=1) like the other specs that kill the shared E2E daemon; run it ALONE:
 *
 *   BEAGLE_E2E_DAEMON_RESTART=1 tman e2e1 tests/windows-crash-loop.spec.ts
 */

import { test, expect, type Page } from '@playwright/test';
import { closeAllSessions, e2eSessionDaemons, isWindows, resetAppState, textarea } from '../fixtures';

const MAX_RESTARTS = 5;
const bar = (page: Page) => page.getByTestId('local-server-bar');
const isAlive = (pid: number) => { try { process.kill(pid, 0); return true; } catch { return false; } };
/** The server this instance has now, alive, or 0. */
const server = () => e2eSessionDaemons().map((d) => d.pid).find(isAlive) ?? 0;

test.describe('a session server that keeps crashing', () => {
  test.skip(!isWindows, 'measured and reported on Windows; the rule itself is unit tested');
  test.skip(
    process.env.BEAGLE_E2E_DAEMON_RESTART !== '1',
    'daemon-restart cases are opt-in (set BEAGLE_E2E_DAEMON_RESTART=1): they kill the shared session daemon'
  );
  test.setTimeout(300_000);

  test('is left stopped after five losses, the window says so, and "Start it again" works', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
    const started: number[] = [];
    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });
      await resetAppState(page);
      await expect(bar(page)).toHaveCount(0);

      // Every server is killed as soon as the window has it, until the window stops starting them.
      const until = Date.now() + 120_000;
      while (Date.now() < until && !(await bar(page).filter({ hasText: /stopped \d+ times/ }).count())) {
        const pid = server();
        if (pid && !started.includes(pid)) {
          started.push(pid);
          await page.waitForTimeout(2_000); // the window attaches to it; a loss is the loss of a server it had
          try { process.kill(pid, 'SIGKILL'); } catch { /* gone already */ }
        }
        await page.waitForTimeout(250);
      }
      console.log(`[crash-loop] servers killed before the window stopped starting them: ${started.length}`);

      await expect(bar(page), 'the window never stopped, or never said so').toContainText(/stopped 5 times in 3 minutes/, { timeout: 10_000 });
      await expect(bar(page)).toHaveAttribute('role', 'alert');
      expect(started.length, `servers it started: ${started.join(', ')}`).toBeLessThanOrEqual(MAX_RESTARTS + 1);

      // It stays stopped: not by itself, and not because something in the page asks for one.
      await textarea(page).fill('Get-Date', { timeout: 3_000 }).catch(() => {});
      await textarea(page).press('Enter', { timeout: 3_000 }).catch(() => {});
      await page.waitForTimeout(15_000);
      expect(server(), 'a server was started while the window said none would be').toBe(0);

      await page.getByTestId('local-server-start').click();
      await expect.poll(server, { timeout: 30_000, message: '"Start it again" started no server' }).toBeGreaterThan(0);
      await expect(bar(page)).toHaveCount(0, { timeout: 30_000 });

      // And the window works with it.
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
      const marker = `after-loop-${Date.now()}`;
      await textarea(page).fill(`Write-Output "${marker}"`);
      await textarea(page).press('Enter');
      await expect(page.locator('.desktop-content:not(.hidden) .execution-block').filter({ hasText: marker }).last()).toContainText(marker, { timeout: 20_000 });
    } finally {
      await context.close();
    }
  });
});
