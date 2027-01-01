import { test as base, expect } from '@playwright/test';
import { closeAllSessions, reestablishSessionIfClosed, waitForSession } from './index';
import { installBackendSocketSeam } from './layout-signals';
import type { Page, BrowserContext } from '@playwright/test';
import { testTempDir, type TestTempDir } from './temp';

/**
 * Worker-scoped fixtures shared across all spec files in the same worker.
 *
 * `workerPage` (tests take it as `localPage`) creates a single local PS session per worker — avoids the
 * runspace create/destroy churn that exhausts native handles when 14+ spec
 * files each call gotoApp() independently. Its time limit is its own: the first load of the page took 23 s on a busy
 * machine, and the 30 s of the test that came first ran out.
 */
type WorkerFixtures = {
  workerPage: Page;
};

/** Test-scoped: `tempDir` is the test's own private directory, removed when the test ends (fixtures/temp.ts). */
type TestFixtures = {
  tempDir: TestTempDir;
  /**
   * The worker's one page. A spec before this one may have ended every session (`closeAllSessions`), this page's too:
   * its next command then goes to a session nobody has, and a terminal it starts stays empty. So each test and hook
   * that asks for the page gets it with a session.
   */
  localPage: Page;
};

export const test = base.extend<TestFixtures, WorkerFixtures>({
  tempDir: async ({}, use) => {
    const dir = testTempDir('spec');
    try {
      await use(dir);
    } finally {
      dir.dispose();
    }
  },
  localPage: async ({ workerPage }, use) => {
    await reestablishSessionIfClosed(workerPage);
    await use(workerPage);
  },
  workerPage: [async ({ browser }, use) => {
    await closeAllSessions();
    const context: BrowserContext = await browser.newContext();
    const page: Page = await context.newPage();
    // Expose the app's backend WebSocket as `window.__beagleBackendSocket`, the seam the
    // capability fixtures (database-capability.ts, git-capability.ts) install per page. A spec
    // on the shared worker page cannot add an init script after the fact, so it is installed
    // here once; it captures the socket whose first Beagle message is `config:trace`, never Vite's.
    await installBackendSocketSeam(page);
    await waitForSession(page, '/?auto-session');
    await use(page);
    await context.close();
  }, { scope: 'worker', timeout: 120_000 }],
});

export { expect };
