// e2e: windows: a daemon restart of the local Windows session server
/**
 * Add-ons (docs/features/addons.md): a program this host's addons.kdl declares starts with the session server, and after
 * the daemon restarts it is there again EXACTLY ONCE — the copy still running is taken back, or one is started; never a
 * copy each. The add-on here is the shape of the real one (a status-bar feed): a loop that sets one status item.
 * Status items live in the daemon's memory, so the item coming back after the restart proves an add-on process runs
 * under the new daemon, and one item proves one process.
 *
 * Opt-in like every daemon-restart case (BEAGLE_E2E_DAEMON_RESTART=1): it kills the shared E2E daemon.
 *
 *   BEAGLE_E2E_DAEMON_RESTART=1 tman e2e1 tests/addon-startup.spec.ts
 */

import { test, expect, type Page } from '@playwright/test';
import { closeAllSessions, resetAppState, restartSessionDaemon, textarea } from '../fixtures';

const NAME = 'e2e-status-feed';

interface AddonView { name: string; state: string; processId?: string | null; lastError?: string | null }

async function addonRequest<T>(page: Page, type: string, payload: object): Promise<{ ok: boolean; value: T; error?: { message: string } }> {
  return page.evaluate(async ({ type, payload }) => {
    const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as {
      tryRequest(t: string, p: object): Promise<{ ok: boolean; value: unknown; error?: { message: string } }>;
    };
    return rpc.tryRequest(type, payload);
  }, { type, payload }) as Promise<{ ok: boolean; value: T; error?: { message: string } }>;
}

async function addons(page: Page): Promise<AddonView[]> {
  const r = await addonRequest<{ addons: AddonView[] }>(page, 'addon:list', {});
  return r.ok ? r.value.addons : [];
}

const feedItems = (page: Page, marker: string) => page.locator('.status-item', { hasText: marker });

async function openApp(page: Page): Promise<void> {
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });
}

test.describe('add-ons across a session daemon restart', () => {
  test.skip(
    process.env.BEAGLE_E2E_DAEMON_RESTART !== '1',
    'daemon-restart cases are opt-in (set BEAGLE_E2E_DAEMON_RESTART=1) — they kill the shared session daemon'
  );
  test.setTimeout(300_000);

  test('an add-on that sets a status item is there after a daemon restart, exactly once', async ({ page }) => {
    await closeAllSessions();
    await openApp(page);
    await resetAppState(page);
    const marker = `addon-alive-${Date.now()}`;
    // pwsh is on every E2E host (the daemon's own shells are pwsh); the loop re-sets its item every two seconds, as
    // ai-usage --status does, so a new daemon's empty status table fills again from whichever copy runs.
    const script = `while ($true) { bctl status set ${NAME} '${marker}'; Start-Sleep -Seconds 2 }`;
    await addonRequest(page, 'addon:remove', { name: NAME }); // a previous run's, if it was cut short
    try {
      const added = await addonRequest<{ addon: AddonView }>(page, 'addon:add', {
        name: NAME, command: 'pwsh', args: ['-NoLogo', '-NoProfile', '-Command', script], service: false,
      });
      expect(added.ok, added.error?.message).toBe(true);
      expect(added.value.addon.state).toBe('running');

      await expect(feedItems(page, marker)).toHaveCount(1, { timeout: 30_000 });
      await page.screenshot({ path: test.info().outputPath('1-before-restart.png') });

      await restartSessionDaemon();
      await openApp(page);

      // Back, and one: wait for it, then hold long enough for a second copy's loop to have set its own item twice.
      await expect(feedItems(page, marker)).toHaveCount(1, { timeout: 60_000 });
      await expect.poll(async () => (await addons(page)).find((a) => a.name === NAME)?.state, { timeout: 30_000 }).toBe('running');
      await page.waitForTimeout(6_000);
      await expect(feedItems(page, marker)).toHaveCount(1);
      const listed = (await addons(page)).filter((a) => a.name === NAME);
      expect(listed).toHaveLength(1);
      expect(listed[0].lastError ?? null).toBeNull();
      // The page says the same: one row, running, its item on the status bar, and nothing said about a crash.
      await page.evaluate(async () => {
        const m = (await import('/src/lib/stores/settings-dialog.svelte.ts' as string)) as { settingsDialog: { open(r: object): void } };
        m.settingsDialog.open({ category: 'addons' });
      });
      const row = page.locator(`[data-testid="addon-row"][data-name="${NAME}"]`);
      await expect(row).toHaveCount(1, { timeout: 15_000 });
      await expect(row).toHaveAttribute('data-state', 'running');
      await expect(row).toContainText('Shows in: Status bar', { timeout: 15_000 });
      await page.screenshot({ path: test.info().outputPath('2-after-restart.png') });
      await page.keyboard.press('Escape');
    } finally {
      await addonRequest(page, 'addon:remove', { name: NAME });
    }
    // Removed: its process is ended, and its item goes with it.
    await expect(feedItems(page, marker)).toHaveCount(0, { timeout: 30_000 });
  });
});
