/**
 * Desktops owned by a remote host's daemon: one page creates a desktop ON the host, a second,
 * independent page (a different computer, as far as the host can tell) connects to the same host,
 * sees that desktop in the sidebar and attaches it. Nothing is copied; the daemon is the owner.
 *
 * Hosts: the dedicated WSL distro and the `beagle-test-ssh` Docker container. Both skip visibly
 * when their fixture is missing.
 */

import { test, expect } from '@playwright/test';
import type { Page } from '@playwright/test';
import {
  closeAllSessions,
  tabs,
  waitForSession,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  checkSshFixture,
  checkWorkspaceServer,
} from '../fixtures';
import { installBackendSocketSeam } from '../fixtures/layout-signals';

const isWindows = process.platform === 'win32';
const SSH_URI = 'workspace://testuser@beagle-test-ssh';

const hostSection = (page: Page, hostFragment: string) =>
  page.locator(`[data-testid="host-desktops"][data-host*="${hostFragment}"]`);

async function createOnHost(page: Page, hostFragment: string): Promise<void> {
  const section = hostSection(page, hostFragment);
  await expect(section).toBeVisible({ timeout: 60_000 });
  await expect(section.locator('[data-testid="host-status"]')).toHaveCount(0, { timeout: 60_000 });
  await section.getByRole('button', { name: /New desktop on/ }).click();
}

test.describe('Desktops owned by a host daemon', () => {
  let distro: string | null = null;
  let wslReady = false;
  let sshReady = false;

  test.beforeAll(async () => {
    if (isWindows && (await checkWslFixture()) && (await checkWslSessionServer())) {
      distro = await getDefaultWslDistro();
      wslReady = distro != null;
    }
    sshReady = (await checkSshFixture()) && (await checkWorkspaceServer());
  });

  test.beforeEach(async () => {
    await closeAllSessions();
  });

  async function createThenAttachFromSecondPage(
    browser: import('@playwright/test').Browser,
    uri: string,
    fragment: string
  ): Promise<void> {
    const ctxA = await browser.newContext();
    const ctxB = await browser.newContext();
    try {
      const a = await ctxA.newPage();
      await installBackendSocketSeam(a);
      await waitForSession(a, `/?auto-session=${encodeURIComponent(uri)}`);

      const before = await hostSection(a, fragment).locator('.detached-item').count().catch(() => 0);
      await createOnHost(a, fragment);
      // The daemon, not this page, is the record: it shows the desktop once the create lands.
      await expect(hostSection(a, fragment).locator('.detached-item')).toHaveCount(before + 1, { timeout: 30_000 });

      // A second page that has never seen this desktop connects to the same host.
      const b = await ctxB.newPage();
      await installBackendSocketSeam(b);
      await waitForSession(b, `/?auto-session=${encodeURIComponent(uri)}`);
      const listed = hostSection(b, fragment).locator('.detached-item');
      await expect(listed).toHaveCount(before + 1, { timeout: 60_000 });

      const tabsBefore = await tabs(b).count();
      await listed.first().getByRole('button').click();
      await expect(tabs(b)).toHaveCount(tabsBefore + 1, { timeout: 30_000 });
    } finally {
      await ctxA.close();
      await ctxB.close();
    }
  }

  test('SSH: a second page lists and attaches a desktop created on the host', async ({ browser }) => {
    test.skip(!sshReady, 'SSH fixture/workspace-server not available');
    test.setTimeout(300_000);
    await createThenAttachFromSecondPage(browser, SSH_URI, 'beagle-test-ssh');
  });

  test('WSL: a second page lists and attaches a desktop created on the host', async ({ browser }) => {
    test.skip(!wslReady, 'WSL fixture/session-server not available');
    test.setTimeout(300_000);
    await createThenAttachFromSecondPage(browser, `wsl://${distro}`, distro!);
  });
});
