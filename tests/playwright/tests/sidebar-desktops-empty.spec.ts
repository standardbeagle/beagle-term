// e2e: linux
/**
 * The rail before it has desktops (spec v11 §4.4, phase 1b): "Loading desktops…" while the layout
 * request is out, "Could not load your desktops." with a Retry when every attempt failed, and the
 * rows once Retry gets an answer.
 *
 * The backend always has a desktop (LayoutService guarantees one), so the empty states can only be
 * reached by withholding the answer. The page's socket is routed (the dev server's `/ws` proxy,
 * as session-lifecycle.spec.ts does): `desktop:restore` is held, then refused with a
 * correlated `desktop:restore:error` for each of the three bootstrap attempts, then let through.
 * Nothing else on the socket is touched.
 */
import type { Page, WebSocketRoute } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { desktopSidebar, sessionsList, sessionsLens, tabs } from '../fixtures';

type Mode = 'hold' | 'fail' | 'pass';

interface Control {
  mode: Mode;
  requests: number;
}

const REFUSAL = 'Layout store is unavailable';

/** Routes the app socket so `desktop:restore` is held, refused, or passed by `control.mode`. */
async function routeRestore(page: Page, control: Control): Promise<void> {
  await page.routeWebSocket(/\/ws$/, (ws: WebSocketRoute) => {
    const server = ws.connectToServer();
    ws.onMessage((message) => {
      const frame = parse(message);
      if (frame?.type === 'desktop:restore' && control.mode !== 'pass') {
        control.requests++;
        if (control.mode === 'fail') {
          const ids = frame.payload ?? {};
          ws.send(JSON.stringify({
            type: 'desktop:restore:error',
            payload: { correlationId: ids.correlationId, requestId: ids.requestId, error: REFUSAL }
          }));
        }
        return;
      }
      server.send(message);
    });
    server.onMessage((message) => {
      // An uncorrelated layout broadcast would settle the bootstrap on its own; while the test is
      // withholding the layout, withhold that too.
      const frame = parse(message);
      if (control.mode !== 'pass' && (frame?.type === 'desktop:restored' || frame?.type === 'desktop:layout')) return;
      ws.send(message);
    });
  });
}

function parse(message: string | Buffer): { type?: string; payload?: Record<string, string> } | null {
  if (typeof message !== 'string') return null;
  try {
    return JSON.parse(message);
  } catch {
    return null;
  }
}

test('the rail says it is loading, then that it failed, and Retry brings the desktops', async ({ browser }) => {
  test.setTimeout(60_000);
  const context = await browser.newContext();
  try {
    const page = await context.newPage();
    const control: Control = { mode: 'hold', requests: 0 };
    await routeRestore(page, control);
    await page.goto('/');

    const rail = desktopSidebar(page);
    const empty = rail.locator('[data-testid="sidebar-desktops-empty"]');

    // Loading: the request is out and unanswered.
    await expect(empty).toBeVisible({ timeout: 15_000 });
    await expect(empty).toContainText('Loading desktops…');
    await expect(empty.locator('.sidebar-retry')).toHaveCount(0);
    // The loading state renders before the socket is up, so the request may still be on its way.
    await expect
      .poll(() => control.requests, { message: 'desktop:restore was never seen: the route did not match the app socket', timeout: 15_000 })
      .toBeGreaterThan(0);
    // The header is there while the list is empty: the Sessions lens, selected, and New.
    await expect(sessionsLens(page)).toHaveAttribute('aria-selected', 'true');
    await expect(rail.locator('.tab-new')).toBeVisible();

    // Failed: every attempt refused. Switching to "fail" refuses the attempts still to come; the
    // one already held stays unanswered and times out (RESTORE_TIMEOUT_MS) like a lost reply.
    control.mode = 'fail';
    await expect(empty).toContainText('Could not load your desktops.', { timeout: 30_000 });
    await expect.soft(empty).toContainText(REFUSAL);
    const retry = empty.getByRole('button', { name: 'Retry' });
    await expect(retry).toBeVisible();
    await expect(tabs(page)).toHaveCount(0);

    // Retry with the layout let through: the rows replace the empty state.
    control.mode = 'pass';
    await retry.click();
    await expect(empty).toHaveCount(0, { timeout: 20_000 });
    await expect(tabs(page).first()).toBeVisible({ timeout: 10_000 });
    await expect(sessionsList(page).locator('.tab .tab-name').first()).not.toBeEmpty();
  } finally {
    await context.close();
  }
});
