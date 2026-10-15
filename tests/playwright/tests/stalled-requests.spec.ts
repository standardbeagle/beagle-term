import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState } from '../fixtures';

// A panel waiting on a reply that never comes must end in a stated error with a way to try again
// — never "Loading..." for as long as it stays open. The backend not answering is produced the
// most direct way: the page's outbound request is dropped before it reaches the socket (the same
// seam cancel.spec uses), so nothing on the backend can answer it.

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

/** Drops the page's outbound frames of the given message types until called again with []. */
async function dropOutbound(page: Page, types: string[]): Promise<void> {
  await page.evaluate((dropped) => {
    const w = window as unknown as { __beagleBackendSocket?: WebSocket; __beagleOrigSend?: WebSocket['send'] };
    const socket = w.__beagleBackendSocket;
    if (!socket) throw new Error('backend socket seam missing');
    w.__beagleOrigSend ??= socket.send.bind(socket);
    const orig = w.__beagleOrigSend;
    if (dropped.length === 0) {
      socket.send = orig;
      delete w.__beagleOrigSend;
      return;
    }
    socket.send = (data: string | ArrayBufferLike | Blob | ArrayBufferView) => {
      if (typeof data === 'string' && dropped.some((t) => data.includes(`"type":"${t}"`))) return;
      orig(data);
    };
  }, types);
}

test('the plugins panel ends an unanswered load in an error, and Retry recovers it', async ({ localPage: page }) => {
  test.setTimeout(90_000);
  await dropOutbound(page, ['plugins:list', 'plugins:refresh']);
  try {
    await page.locator('.status-bar').getByRole('button', { name: 'PLG' }).click();
    const panel = page.locator('.plugins-panel');
    await expect(panel).toBeVisible({ timeout: 5_000 });
    await expect(panel).toContainText('Loading plugins');

    // The panel's own silence budget (20s): no reply can come, so it must end on its own.
    const failed = panel.getByTestId('plugins-load-error');
    await expect(failed, 'the panel stayed on "Loading plugins..." with no answer coming')
      .toBeVisible({ timeout: 30_000 });
    await expect(panel).not.toContainText('Loading plugins');
  } finally {
    await dropOutbound(page, []);
  }

  // Requests flow again: Retry brings the list.
  const panel = page.locator('.plugins-panel');
  await panel.getByTestId('plugins-load-error').getByRole('button', { name: 'Retry' }).click();
  await expect(panel.getByTestId('plugins-load-error')).toHaveCount(0, { timeout: 15_000 });
  await expect(panel).not.toContainText('Loading plugins', { timeout: 15_000 });
});
