import { test as base, expect } from '@playwright/test';
import { closeAllSessions, waitForSession } from './index';
import type { Page, BrowserContext } from '@playwright/test';

/**
 * Worker-scoped fixtures shared across all spec files in the same worker.
 *
 * `localPage` creates a single local PS session per worker — avoids the
 * runspace create/destroy churn that exhausts native handles when 14+ spec
 * files each call gotoApp() independently.
 */
type WorkerFixtures = {
  localPage: Page;
};

export const test = base.extend<{}, WorkerFixtures>({
  localPage: [async ({ browser }, use) => {
    await closeAllSessions();
    const context: BrowserContext = await browser.newContext();
    const page: Page = await context.newPage();
    // Expose the app's backend WebSocket as `window.__beagleBackendSocket`, the seam the
    // capability fixtures (database-capability.ts, git-capability.ts) install per page. A spec
    // on the shared worker page cannot add an init script after the fact, so it is installed
    // here once; it captures the socket whose first Beagle message is `config:trace`, never Vite's.
    await page.addInitScript(() => {
      const NativeWebSocket = window.WebSocket;
      class CapturingWebSocket extends NativeWebSocket {
        constructor(url: string | URL, protocols?: string | string[]) {
          super(url, protocols);
          this.addEventListener('message', (event) => {
            try {
              const message = JSON.parse(String(event.data)) as { type?: string };
              if (message.type === 'config:trace') {
                (window as unknown as { __beagleBackendSocket?: WebSocket }).__beagleBackendSocket = this;
              }
            } catch {
              // Vite HMR traffic is not a Beagle message and must not claim the socket.
            }
          });
        }
      }
      window.WebSocket = CapturingWebSocket;
    });
    await waitForSession(page, '/?auto-session');
    await use(page);
    await context.close();
  }, { scope: 'worker' }],
});

export { expect };
