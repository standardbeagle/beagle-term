import { test, expect, type Page, type WebSocketRoute } from '@playwright/test';
import { textarea, waitForSession } from '../fixtures';

/**
 * The page loses its link to the BeagleTerm backend. The link is cut at the page's own socket, so the backend, its
 * daemon and every other spec's session are untouched. While it is down nothing may look healthy, a submitted line
 * stays with the user, and nothing runs by itself afterwards: BeagleTerm cannot know that it did not run before.
 */
async function cuttableLink(page: Page) {
  const live = new Map<WebSocketRoute, WebSocketRoute>();
  const sent: string[] = [];
  let down = false;
  await page.routeWebSocket(/\/ws$/, (ws) => {
    if (down) { void ws.close(); return; }
    const server = ws.connectToServer();
    live.set(ws, server);
    ws.onMessage((message) => { sent.push(String(message)); server.send(message); });
    server.onMessage((message) => ws.send(message));
    ws.onClose(() => { live.delete(ws); void server.close(); });
  });
  return {
    /** Commands that left the page and hold `text`. */
    execs: (text: string) => sent.filter((m) => m.includes('"type":"sm:exec"') && m.includes(text)).length,
    async cut() {
      down = true;
      // Both ends, as when the backend goes: closing the page's end alone leaves the backend talking to a dead page.
      for (const [ws, server] of [...live]) { live.delete(ws); await ws.close(); await server.close(); }
    },
    restore() { down = false; }
  };
}

const blocks = (page: Page) => page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block');

test('a lost backend is said, keeps the typed command, and never runs it by itself', async ({ browser }) => {
  test.setTimeout(120_000);
  const context = await browser.newContext();
  const page = await context.newPage();
  const link = await cuttableLink(page);
  try {
    await waitForSession(page, '/?auto-session');
    const input = textarea(page);
    const strip = page.getByTestId('connection-strip');
    const before = await blocks(page).count();

    await link.cut();
    // No healthy sign about a host this window cannot see.
    await expect(strip).toContainText('reconnecting', { timeout: 15_000 });
    await expect(strip).not.toContainText(/\bconnected\b/);

    const line = "Write-Output ('lost-' + 'backend')";
    await input.fill(line);
    await input.press('Enter');
    await expect(page.getByTestId('link-note')).toContainText('Not run');
    await expect(input).toHaveValue(line);
    await expect(blocks(page)).toHaveCount(before);
    // The other key keeps it as well: it empties the entry before it asks the host what the line opens.
    await input.press('Control+Enter');
    await expect(page.getByTestId('link-note')).toContainText('Not run');
    await expect(input).toHaveValue(line);
    await expect(blocks(page)).toHaveCount(before);
    // Only the user's words: no message names, no exception text.
    await expect(page.locator('body')).not.toContainText(/desktop:console|sm:exec|not sent:/);

    link.restore();
    await expect(page.getByTestId('link-run-again')).toBeVisible({ timeout: 40_000 });
    await expect(strip).not.toContainText('reconnecting');
    await expect(input).toHaveValue(line);
    expect(link.execs('lost-'), 'the line ran by itself after the reconnect').toBe(0);

    await page.getByTestId('link-run-again').click();
    await expect(blocks(page).filter({ hasText: 'lost-backend' })).toHaveCount(1, { timeout: 30_000 });
    expect(link.execs('lost-')).toBe(1);
    await expect(input).toHaveValue('');
    await expect(page.getByTestId('link-note')).toHaveCount(0);
  } finally {
    // A step that failed while the link was cut must not leave the clean-up waiting for it.
    link.restore();
    await expect(page.getByTestId('connection-strip')).not.toContainText('reconnecting', { timeout: 20_000 }).catch(() => undefined);
    await Promise.race([
      page.evaluate(async () => {
        const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
          desktopStore: { activeDesktopId: string; shutdownDesktop(id: string, options?: { force?: boolean }): Promise<unknown> };
        };
        await ds.desktopStore.shutdownDesktop(ds.desktopStore.activeDesktopId, { force: true });
      }).catch(() => undefined),
      page.waitForTimeout(15_000).catch(() => undefined)
    ]);
    await context.close();
  }
});
