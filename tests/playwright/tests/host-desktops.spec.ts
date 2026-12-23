// e2e: windows: drives WSL
/**
 * Desktops owned by a remote host's daemon: one page creates a desktop ON the host, and a second,
 * independent page shows the same one. Nothing is copied; the daemon is the owner. How the second
 * page gets it depends on when the backend was connected to the host (AGENTS.md, "A reload restores
 * the tabs other hosts own"): already connected when the page loads, it is a tab at once; connected
 * later, it is listed on the rail as not open here, and one click attaches it.
 *
 * Hosts: the dedicated WSL distro and the `beagle-test-ssh` Docker container. Both skip visibly
 * when their fixture is missing.
 *
 * The rail's selectors (spec v11 §9.2): a host is a `host-row` in the connections popover, opened
 * from the footer's `connection-strip`, where its counts, its `host-status` and "New desktop on
 * <host>" live; a host's desktops not open here are `.host-item` rows under
 * `not-open-host[data-connection-key]`. Both are keyed by connection key, which for these hosts
 * contains the host name (`testuser@beagle-test-ssh:2232`, the distro's name).
 */

import { test, expect } from '@playwright/test';
import type { Page } from '@playwright/test';
import {
  addDesktop,
  answerShutdown,
  closeAllSessions,
  runCommand,
  textarea,
  tabs,
  waitForSession,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  checkSshFixture,
  checkWorkspaceServer,
  foregroundHostLabel,
} from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';

const isWindows = process.platform === 'win32';
const SSH_URI = 'workspace://testuser@beagle-test-ssh';

// The foreground's machine, as its pane header names it: the status bar stopped naming the foreground's host (b27f1beb).
const connLabel = (page: Page) => foregroundHostLabel(page);
/** A host's desktops not open here ("On <host>"). */
const hostSection = (page: Page, hostFragment: string) =>
  page.locator(`[data-testid="not-open-host"][data-connection-key*="${hostFragment}"]`);
const popover = (page: Page) => page.locator('[data-testid="connections-popover"]');
const hostRow = (page: Page, hostFragment: string) =>
  popover(page).locator(`[data-testid="host-row"][data-connection-key*="${hostFragment}"]`);

/** Opens the connections popover from the footer strip (a no-op if it is open). */
async function openConnections(page: Page): Promise<void> {
  if (await popover(page).isVisible().catch(() => false)) return;
  await page.locator('[data-testid="connection-strip"]').click();
  await expect(popover(page)).toBeVisible({ timeout: 5_000 });
}

async function closeConnections(page: Page): Promise<void> {
  if (!(await popover(page).isVisible().catch(() => false))) return;
  await page.keyboard.press('Escape');
  await expect(popover(page)).toHaveCount(0, { timeout: 5_000 });
}

/** A desktop's tab, by the desktop's id. */
const tabOf = (page: Page, desktopId: string) => page.locator(`.tab-bar .tab[data-row-key="desktop:${desktopId}"]`);

const activeDesktopId = (page: Page): Promise<string> =>
  page.evaluate(async () => {
    const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { activeDesktopId: string } };
    return ds.desktopStore.activeDesktopId;
  });

/** A shell on the host, on the page's active desktop. */
async function openShellOn(page: Page, kind: 'ssh' | 'wsl', uri: string): Promise<void> {
  await page.evaluate(async ([k, u]) => {
    const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktopId: string; createAndConnectProcess(d: string, k: string, u: string, n: string): string };
    };
    ds.desktopStore.createAndConnectProcess(ds.desktopStore.activeDesktopId, k, u, '');
  }, [kind, uri] as const);
}

/** Ends the desktop a test made on the host: the daemon owns it, so closing the page does not. */
async function shutdownActiveDesktop(page: Page): Promise<void> {
  await page.evaluate(async () => {
    const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktopId: string; shutdownDesktop(id: string, options?: { force?: boolean }): Promise<unknown> };
    };
    await ds.desktopStore.shutdownDesktop(ds.desktopStore.activeDesktopId, { force: true });
  }).catch(() => undefined);
}

/** "New desktop on <host>" from the host's popover row, once its listing has answered. */
async function createOnHost(page: Page, hostFragment: string): Promise<void> {
  await openConnections(page);
  const row = hostRow(page, hostFragment);
  await expect(row).toBeVisible({ timeout: 60_000 });
  await expect(row).toHaveAttribute('data-state', 'connected', { timeout: 60_000 });
  // `host-status` names a listing that is not simply ok ("checking…", "unreachable").
  await expect(row.locator('[data-testid="host-status"]')).toHaveCount(0, { timeout: 60_000 });
  await row.getByRole('button', { name: /New desktop on/ }).click();
  await expect(popover(page)).toHaveCount(0, { timeout: 5_000 });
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

      const before = await hostSection(a, fragment).locator('.host-item').count().catch(() => 0);
      const tabsInA = await tabs(a).count();
      await createOnHost(a, fragment);
      // It opens here as a tab, so this page's host list does not offer it again.
      await expect(tabs(a)).toHaveCount(tabsInA + 1, { timeout: 30_000 });
      await expect(hostSection(a, fragment).locator('.host-item')).toHaveCount(before);
      const desktopId = await activeDesktopId(a);

      // The tab is there before the host has the desktop: wait for the host's own record of it.
      await waitForLayoutPersisted(a, (ds) => ds.some((d) => d.id === desktopId), 30_000, [uri]);

      // The host goes away, so a page loaded now has nothing to restore its desktops from.
      await openConnections(a);
      a.once('dialog', (d) => void d.accept());
      await hostRow(a, fragment).locator('[data-act="disconnect"]').click();
      await expect(hostRow(a, fragment)).toHaveAttribute('data-state', /disconnected|failed/, { timeout: 30_000 });

      // A second page that has never seen this desktop connects to the same host. The daemon, not
      // page A, is the record: B lists it as soon as it is on the host.
      const b = await ctxB.newPage();
      await installBackendSocketSeam(b);
      // Not waitForSession: the first desktop's shell is on the host, so nothing here has a prompt yet.
      await b.goto('/');
      await waitForRestoreSettled(b, 60_000);
      await expect(tabs(b)).not.toHaveCount(0);
      await expect(tabOf(b, desktopId)).toHaveCount(0);
      await hostRow(a, fragment).locator('[data-act="reconnect"]').click();
      await expect(hostRow(a, fragment)).toHaveAttribute('data-state', 'connected', { timeout: 150_000 });
      await openShellOn(b, kind, uri);
      await expect(connLabel(b)).toContainText(fragment, { timeout: 120_000 });
      const listed = hostSection(b, fragment).locator('.host-item');
      await expect(listed).toHaveCount(before + 1, { timeout: 60_000 });
      await expect(tabOf(b, desktopId)).toHaveCount(0);
      // The popover counts them: what is not open here on that host.
      await openConnections(b);
      await expect(hostRow(b, fragment)).toContainText(`${before + 1} not open here`, { timeout: 30_000 });
      await closeConnections(b);

      const tabsBefore = await tabs(b).count();
      await hostSection(b, fragment).locator(`[data-desktop-id="${desktopId}"] .host-name`).click();
      await expect(tabOf(b, desktopId)).toHaveCount(1, { timeout: 30_000 });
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
      const desktopId = await activeDesktopId(a);

      // The new desktop is the active tab; give it a shell on the host.
      await openShellOn(a, kind, uri);
      await expect(connLabel(a)).toContainText(fragment, { timeout: 120_000 });
      await runCommand(a, 'Set-Location /tmp');
      await runCommand(a, 'Write-Output "host-desktop-marker"');
      await waitForLayoutPersisted(a);

      const b = await ctxB.newPage();
      await installBackendSocketSeam(b);
      // A plain load, as a second window or a reload is: `?auto-session` would put a shell of its own in front.
      await b.goto('/');
      await waitForRestoreSettled(b, 60_000);
      // The backend is connected to the host, so the host's desktop is a tab here from the start (#489), once,
      // is not offered as one that is not open, and is in front, as it was.
      await expect(tabOf(b, desktopId)).toHaveCount(1, { timeout: 60_000 });
      await expect(hostSection(b, fragment).locator(`[data-desktop-id="${desktopId}"]`)).toHaveCount(0);
      await expect(tabOf(b, desktopId)).toHaveClass(/active/);

      // Its transcript came back, and it is the same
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

  /**
   * Clearing out old desktops is one act. Three desktops a host owns, each running a program, are closed
   * and then ended from the host's own group without opening any of them: the programs are gone on the
   * host, and a reload does not bring a desktop back.
   */
  async function clearsOutThreeAtOnce(page: Page, uri: string, kind: 'ssh' | 'wsl', fragment: string): Promise<void> {
    await installBackendSocketSeam(page);
    await waitForSession(page, `/?auto-session=${encodeURIComponent(uri)}`);
    // The first desktop's shell is on the same host: it watches the programs the others run there.
    const mark = 700_000 + Math.floor(Math.random() * 90_000);
    const running = async (): Promise<string> => {
      await runCommand(page, `Write-Output ('left=' + @(Get-Process sleep -ErrorAction SilentlyContinue | Where-Object CommandLine -match '${mark}').Count)`);
      return (await page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last().innerText());
    };

    const made: string[] = [];
    for (let i = 0; i < 3; i++) {
      await createOnHost(page, fragment);
      const id = await page.evaluate(async ([k, u]) => {
        const { desktopStore: ds } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
          desktopStore: { activeDesktopId: string; createAndConnectProcess(d: string, k: string, u: string, n: string): string };
        };
        ds.createAndConnectProcess(ds.activeDesktopId, k, u, '');
        return ds.activeDesktopId;
      }, [kind, uri]);
      made.push(id);
      await expect(connLabel(page)).toContainText(fragment, { timeout: 120_000 });
      // A command that answers: the input says "Enter command" before the remote session is bound.
      await runCommand(page, 'Write-Output "ready"');
      await textarea(page).fill(`/x sleep ${mark}`);
      await textarea(page).press('Enter');
      await expect(page.locator('.desktop-content:not(.hidden) .xterm')).toHaveCount(1, { timeout: 30_000 });
    }
    await waitForLayoutPersisted(page);
    await tabs(page).first().click();
    await expect.poll(running, { timeout: 60_000 }).toContain('left=3');

    // Close all three. Each goes to its host's group, and only there.
    const section = hostSection(page, fragment);
    for (let i = 0; i < 3; i++) {
      const tab = tabs(page).last();
      await tab.hover();
      await tab.locator('.tab-close').click({ force: true });
    }
    for (const id of made) await expect(section.locator(`[data-desktop-id="${id}"]`)).toBeVisible({ timeout: 10_000 });
    await expect(page.locator('nav.sidebar .detached-item')).toHaveCount(0);
    await page.screenshot({ path: test.info().outputPath('1-closed-on-host.png') });

    await section.locator('[data-act="clear-out"]').click();
    const dialog = page.getByTestId('shutdown-desktop-dialog');
    await expect(dialog.getByTestId('shutdown-desktop-row').filter({ hasText: '2 terminals' })).toHaveCount(3, { timeout: 15_000 });
    await page.screenshot({ path: test.info().outputPath('2-one-question.png') });
    await answerShutdown(page);
    for (const id of made) await expect(page.locator(`[data-desktop-id="${id}"]`)).toHaveCount(0, { timeout: 30_000 });
    // Nor is the last close still offered back.
    await expect(page.locator('nav.sidebar').getByRole('button', { name: 'Undo' })).toHaveCount(0);
    await page.screenshot({ path: test.info().outputPath('3-cleared.png') });
    await expect.poll(running, { timeout: 30_000 }).toContain('left=0');

    // They stay gone, here and on the host that owned them.
    await waitForSession(page, `/?auto-session=${encodeURIComponent(uri)}`);
    const onHost = await page.evaluate(async (host) => {
      const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as {
        tryRequest(t: string, p: object, o: object): Promise<{ ok: boolean; value: { status: string; desktops: { id: string }[] } }>;
      };
      const r = await rpc.tryRequest('desktop:list', { host }, { resultTypes: ['desktop:listed'] });
      return { status: r.value?.status, ids: r.value?.desktops.map((d) => d.id) ?? [] };
    }, uri);
    expect(onHost.status).toBe('ok');
    for (const id of made) {
      expect(onHost.ids).not.toContain(id);
      await expect(page.locator(`[data-desktop-id="${id}"]`)).toHaveCount(0);
    }
  }

  test('SSH: closed host desktops are cleared out with one question, and stay gone', async ({ page }) => {
    test.skip(!sshReady, 'SSH fixture/workspace-server not available');
    test.setTimeout(420_000);
    await clearsOutThreeAtOnce(page, SSH_URI, 'ssh', 'beagle-test-ssh');
  });

  test('WSL: closed host desktops are cleared out with one question, and stay gone', async ({ page }) => {
    test.skip(!wslReady, 'WSL fixture/session-server not available');
    test.setTimeout(420_000);
    await clearsOutThreeAtOnce(page, `wsl://${distro}`, 'wsl', distro!);
  });

  /**
   * A desktop with a terminal on a host that cannot be reached: the question names the host and what is
   * there. Keep leaves the desktop with the reason on its row. The second time the window knows the host
   * is down, so it is the first question and nothing waits for a connect.
   */
  test('a desktop with work on an unreachable host names the host, and forgets only when told to', async ({ page }) => {
    test.setTimeout(300_000);
    await installBackendSocketSeam(page);
    await waitForSession(page, '/?auto-session');
    await addDesktop(page);
    const id = await page.evaluate(async () => {
      const { desktopStore: ds } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { activeDesktopId: string } };
      const { sendLayoutCommand } = (await import('/src/lib/stores/layout-commands.ts' as string)) as {
        sendLayoutCommand(t: string, p: object): void;
      };
      sendLayoutCommand('desktop:addProcess', { desktopId: ds.activeDesktopId, process: {
        id: crypto.randomUUID(), name: 'far', type: 'powershell', state: 'running', sortOrder: 5,
        sourceKind: 'workspace', sourceUri: 'workspace://nobody@old-box.invalid'
      } });
      return ds.activeDesktopId;
    });
    await waitForLayoutPersisted(page);
    const name = (await tabs(page).last().locator('.tab-name').innerText()).trim();
    await tabs(page).last().hover();
    await tabs(page).last().locator('.tab-close').click({ force: true });
    const row = page.locator('nav.sidebar .detached-item').filter({ hasText: name });
    const shutdown = row.getByRole('button', { name: /^Shut down / });
    const dialog = page.getByTestId('shutdown-desktop-dialog');

    await shutdown.click();
    await expect(dialog).toContainText('This ends 2 terminals', { timeout: 15_000 });
    await answerShutdown(page);
    await expect(dialog).toContainText("old-box.invalid can't be reached, so 1 terminal there can't be stopped.", { timeout: 200_000 });
    await page.screenshot({ path: test.info().outputPath('4-unreachable.png') });
    await answerShutdown(page, 'keep');
    await expect(row.getByTestId('shutdown-kept')).toContainText("old-box.invalid can't be reached");
    await page.screenshot({ path: test.info().outputPath('5-kept.png') });

    await shutdown.click();
    await expect(dialog).toContainText("old-box.invalid can't be reached", { timeout: 15_000 });
    await expect(dialog.getByTestId('shutdown-desktop-keep')).toBeFocused();
    await page.screenshot({ path: test.info().outputPath('6-asked-up-front.png') });
    await answerShutdown(page);
    await expect(row).toHaveCount(0, { timeout: 30_000 });
    expect(await page.evaluate(async (gone) => {
      const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as {
        tryRequest(t: string, p: object): Promise<{ ok: boolean; value: { known: boolean } }>;
      };
      return (await rpc.tryRequest('desktop:shutdownPreview', { id: gone })).value.known;
    }, id)).toBe(false);
  });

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

  test('SSH: a page that reaches the host later lists and attaches a desktop created there', async ({ browser }) => {
    test.skip(!sshReady, 'SSH fixture/workspace-server not available');
    test.setTimeout(300_000);
    await createThenAttachFromSecondPage(browser, SSH_URI, 'ssh', 'beagle-test-ssh');
  });

  test('WSL: a page that reaches the host later lists and attaches a desktop created there', async ({ browser }) => {
    test.skip(!wslReady, 'WSL fixture/session-server not available');
    test.setTimeout(300_000);
    await createThenAttachFromSecondPage(browser, `wsl://${distro}`, 'wsl', distro!);
  });
});
