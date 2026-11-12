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
  runCommand,
  tabs,
  waitForSession,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  checkSshFixture,
  checkWorkspaceServer,
} from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted } from '../fixtures/layout-signals';

const isWindows = process.platform === 'win32';
const SSH_URI = 'workspace://testuser@beagle-test-ssh';

const connLabel = (page: Page) => page.locator('.status-bar .connection-label');
const hostSection =(page: Page, hostFragment: string) =>
  page.locator(`[data-testid="host-desktops"][data-host*="${hostFragment}"]`);

/** Ends the desktop a test made on the host: the daemon owns it, so closing the page does not. */
async function shutdownActiveDesktop(page: Page): Promise<void> {
  await page.evaluate(async () => {
    const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktopId: string; shutdownDesktop(id: string, force?: boolean): Promise<boolean> };
    };
    await ds.desktopStore.shutdownDesktop(ds.desktopStore.activeDesktopId, true);
  }).catch(() => undefined);
}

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
    let a: Page | undefined;
    try {
      a = await ctxA.newPage();
      await installBackendSocketSeam(a);
      await waitForSession(a, `/?auto-session=${encodeURIComponent(uri)}`);

      const before = await hostSection(a, fragment).locator('.host-item').count().catch(() => 0);
      const tabsInA = await tabs(a).count();
      await createOnHost(a, fragment);
      // It opens here as a tab, so this page's host list does not offer it again.
      await expect(tabs(a)).toHaveCount(tabsInA + 1, { timeout: 30_000 });
      await expect(hostSection(a, fragment).locator('.host-item')).toHaveCount(before);

      // A second page that has never seen this desktop connects to the same host. The daemon, not
      // page A, is the record: B lists it once the create lands.
      const b = await ctxB.newPage();
      await installBackendSocketSeam(b);
      await waitForSession(b, `/?auto-session=${encodeURIComponent(uri)}`);
      const listed = hostSection(b, fragment).locator('.host-item');
      await expect(listed).toHaveCount(before + 1, { timeout: 60_000 });

      const tabsBefore = await tabs(b).count();
      await listed.first().getByRole('button').click();
      await expect(tabs(b)).toHaveCount(tabsBefore + 1, { timeout: 30_000 });
    } finally {
      if (a) await shutdownActiveDesktop(a);
      await ctxA.close();
      await ctxB.close();
    }
  }

  /**
   * A host-owned desktop holds a live shell. A fresh page (another computer, as far as the host can
   * tell) attaches and finds the SAME shell: its cwd survived and nothing was rerun.
   */
  async function liveProcessSurvivesAttach(
    browser: import('@playwright/test').Browser,
    uri: string,
    kind: 'ssh' | 'wsl',
    fragment: string
  ): Promise<void> {
    const ctxA = await browser.newContext();
    const ctxB = await browser.newContext();
    let a: Page | undefined;
    try {
      a = await ctxA.newPage();
      await installBackendSocketSeam(a);
      await waitForSession(a, `/?auto-session=${encodeURIComponent(uri)}`);
      await createOnHost(a, fragment);
      const desktopId = await a.evaluate(async () => {
        const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { activeDesktopId: string } };
        return ds.desktopStore.activeDesktopId;
      });

      // The new desktop is the active tab; give it a shell on the host.
      await a.evaluate(async ([k, u]) => {
        const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
          desktopStore: { activeDesktopId: string; createAndConnectProcess(d: string, k: string, u: string, n: string): string };
        };
        ds.desktopStore.createAndConnectProcess(ds.desktopStore.activeDesktopId, k, u, '');
      }, [kind, uri]);
      await expect(connLabel(a)).toContainText(fragment, { timeout: 120_000 });
      await runCommand(a, 'Set-Location /tmp');
      await runCommand(a, 'Write-Output "host-desktop-marker"');
      await waitForLayoutPersisted(a);

      const b = await ctxB.newPage();
      await installBackendSocketSeam(b);
      await waitForSession(b, `/?auto-session=${encodeURIComponent(uri)}`);
      // This test's own desktop, by id, once it holds the shell: other runs may have left others.
      const listed = hostSection(b, fragment).locator(`[data-desktop-id="${desktopId}"]`);
      await expect(listed).toContainText('1 process', { timeout: 60_000 });
      const tabsBefore = await tabs(b).count();
      await listed.getByRole('button').click();
      await expect(tabs(b)).toHaveCount(tabsBefore + 1, { timeout: 30_000 });

      // The attached desktop is the active tab: its transcript came back, and it is the same
      // runspace (still in /tmp), not a new one.
      await expect(connLabel(b)).toContainText(fragment, { timeout: 120_000 });
      await expect(b.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').filter({ hasText: 'host-desktop-marker' }))
        .not.toHaveCount(0, { timeout: 60_000 });
      await runCommand(b, 'Get-Location | Select-Object -ExpandProperty Path');
      await expect(b.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last()).toContainText('/tmp', { timeout: 30_000 });

      // Two pages are attached to one shell now. B's work lands in the shell A also holds, and A is
      // neither dropped nor blank: it still runs commands, in the same cwd, on the same runspace.
      await runCommand(b, 'Write-Output "from-b"');
      await runCommand(a, 'Get-Location | Select-Object -ExpandProperty Path');
      await expect(a.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last()).toContainText('/tmp', { timeout: 60_000 });
      await runCommand(a, 'Write-Output "from-a"');
      await expect(a.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last()).toContainText('from-a', { timeout: 30_000 });
      // The daemon serialises them: a third look from B still shows its own command and a live shell.
      await runCommand(b, 'Write-Output "b-again"');
      await expect(b.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last()).toContainText('b-again', { timeout: 30_000 });
    } finally {
      if (a) await shutdownActiveDesktop(a);
      await ctxA.close();
      await ctxB.close();
    }
  }

  test('SSH: an attached host desktop finds its live shell', async ({ browser }) => {
    test.skip(!sshReady, 'SSH fixture/workspace-server not available');
    test.setTimeout(360_000);
    await liveProcessSurvivesAttach(browser, SSH_URI, 'ssh', 'beagle-test-ssh');
  });

  test('WSL: an attached host desktop finds its live shell', async ({ browser }) => {
    test.skip(!wslReady, 'WSL fixture/session-server not available');
    test.setTimeout(360_000);
    await liveProcessSurvivesAttach(browser, `wsl://${distro}`, 'wsl', distro!);
  });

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
