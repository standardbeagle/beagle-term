// e2e: windows: local shell or ConPTY terminal
/**
 * The PTY host, the process that runs every terminal on Windows, is killed for real.
 *
 * Its terminals are gone, and nothing can bring the programs back. What is tested is that the window says so: each
 * one stays where it was, as a loss with Restart. It used to be told that every program had exited, so the tiles
 * vanished from the desktop and their records were forgotten, with nothing said anywhere.
 *
 * Opt-in (BEAGLE_E2E_DAEMON_RESTART=1) like the other specs that end shared processes; run it ALONE:
 *
 *   BEAGLE_E2E_DAEMON_RESTART=1 tman e2e1 tests/windows-terminal-host-lost.spec.ts
 */

import { test, expect, type Page } from '@playwright/test';
import { closeAllSessions, e2ePtyHosts, e2eSessionDaemons, isWindows, resetAppState, textarea, unfoldActiveDesktop, xtermContainer } from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';

const active = '.desktop-content:not(.hidden) ';
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const markers = (page: Page) => page.locator(`${active}[data-testid="pane-interruption"]`);

test.describe('the process that runs terminals is lost', () => {
  test.skip(!isWindows, 'terminals live in the PTY host on Windows only');
  test.skip(
    process.env.BEAGLE_E2E_DAEMON_RESTART !== '1',
    'opt-in (set BEAGLE_E2E_DAEMON_RESTART=1): it ends every terminal of the shared E2E instance'
  );
  test.setTimeout(300_000);

  test('a tile stays where it was as a loss, across a reload too, and Restart brings a terminal back', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });
      await resetAppState(page);
      await textarea(page).fill('/tile pwsh -NoLogo -NoProfile');
      await textarea(page).press('Enter');
      await expect(processTabs(page)).toHaveCount(2, { timeout: 30_000 });
      await expect(xtermContainer(page).last()).toContainText('PS', { timeout: 30_000 });
      await waitForLayoutPersisted(page, (ds) => ds.some((d) => d.processes.some((p) => p.type === 'pty' && !!p.daemonProcessId)));

      const daemon = e2eSessionDaemons()[0]?.pid;
      const hosts = e2ePtyHosts();
      expect(hosts.length, 'no PTY host was found for this instance').toBeGreaterThan(0);
      for (const pid of hosts) process.kill(pid, 'SIGKILL');

      await expect(markers(page).first(), 'nothing said that the terminal was lost').toBeVisible({ timeout: 30_000 });
      await expect(markers(page).first()).toContainText('the background process that runs terminals stopped');
      await expect(processTabs(page), 'the tile vanished from its desktop').toHaveCount(2);
      expect(e2eSessionDaemons()[0]?.pid, 'the session server went too: this is another test').toBe(daemon);

      await page.goto('/');
      await waitForRestoreSettled(page);
      await unfoldActiveDesktop(page);
      await expect(processTabs(page), 'a reload forgot the lost terminal').toHaveCount(2, { timeout: 30_000 });
      await expect(markers(page).first()).toBeVisible({ timeout: 30_000 });

      await page.getByTestId('restart-interruption').first().click();
      await expect(markers(page)).toHaveCount(0, { timeout: 20_000 });
      await expect(xtermContainer(page).last(), 'Restart started no terminal').toContainText('PS', { timeout: 30_000 });
    } finally {
      await context.close();
    }
  });
});
