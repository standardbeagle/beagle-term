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
    await waitForSession(page, '/?auto-session');
    await use(page);
    await context.close();
  }, { scope: 'worker' }],
});

export { expect };
