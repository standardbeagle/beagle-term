// e2e: windows: drives WSL
/**
 * Hosts on the rail, end to end (spec v11 §4.2, §9.3 `rail-connections`): a host is disconnected
 * on purpose from the connections popover and reconnected from the rail, for WSL and for SSH; two
 * desktops on one host are reconnected from desktop B's banner, which sends B's own manager and
 * stays pending until both are usable; and a host's desktops not open here outlive its disconnect.
 *
 * What a disconnect does to the session managers was not traced when the spec was written; these
 * tests establish it: `connection:detach` reports `disconnected` for the key, the backend fans that
 * out as `sm:state-changed` to EVERY manager on it (`EventBridge.EmitSmStateChanged`), so each pane
 * on the host shows the banner and the rail shows the host note. Nothing reconnects by itself.
 *
 * Every page waits for its restore to settle before it disconnects anything: a page opened with
 * `?auto-session` opens its process's session twice — once for the auto-session, once more when
 * restore reaches it — and a disconnect between the two is undone by restore's connect (measured:
 * a warm SSH page disconnected 1.4s before restore's `workspace:openTab` connected the host again).
 *
 * Run alone and last: a disconnect drops the host's connection for every page on the backend.
 */

import { test, expect } from '@playwright/test';
import type { Browser, BrowserContext, Page } from '@playwright/test';
import {
  addDesktop,
  closeAllSessions,
  runCommand,
  waitForSession,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  checkSshFixture,
  checkWorkspaceServer,
} from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';

const isWindows = process.platform === 'win32';
const SSH_URI = 'workspace://testuser@beagle-test-ssh';
const SSH_FRAGMENT = 'beagle-test-ssh';
/** The WSL connect budget (180s) plus room: a reconnect may redeploy after a rebuild. */
const RECONNECT_MS = 200_000;

const active = '.desktop-content:not(.hidden) .exec-slot:not(.parked) ';
const popover = (page: Page) => page.locator('[data-testid="connections-popover"]');
const hostRow = (page: Page, fragment: string) =>
  popover(page).locator(`[data-testid="host-row"][data-connection-key*="${fragment}"]`);
const hostNote = (page: Page, fragment: string) =>
  page.locator(`[data-testid="host-note"][data-connection-key*="${fragment}"]`);
// Each desktop renders its own banner; the one shown is the visible desktop's.
const banner = (page: Page) => page.locator('.desktop-content:not(.hidden) .reconnect-banner:not(.older-server)');

interface Frame {
  at: number;
  type: string;
  payload: Record<string, unknown>;
}

/**
 * Every message the page sends the backend and receives from it, in order. Registered before the
 * page navigates, so the first frames are not missed.
 */
function recordFrames(page: Page): { sent: Frame[]; received: Frame[] } {
  const sent: Frame[] = [];
  const received: Frame[] = [];
  const parse = (data: string | Buffer, into: Frame[]) => {
    try {
      const m = JSON.parse(typeof data === 'string' ? data : data.toString('utf8'));
      if (m && typeof m.type === 'string') into.push({ at: Date.now(), type: m.type, payload: m.payload ?? {} });
    } catch { /* not a bus message */ }
  };
  page.on('websocket', (ws) => {
    ws.on('framesent', (f) => parse(f.payload, sent));
    ws.on('framereceived', (f) => parse(f.payload, received));
  });
  return { sent, received };
}

const ofType = (frames: Frame[], type: string) => frames.filter((f) => f.type === type);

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

/** The active desktop's foreground process's session manager, and the key it is on. */
async function activeManager(page: Page): Promise<{ desktopId: string; smId: string; key: string }> {
  return page.evaluate(async () => {
    const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktopId: string; desktops: { id: string; foregroundProcessId?: string; processes: { id: string; sessionManagerId?: string }[] }[] };
    };
    const sms = (await import('/src/lib/stores/session-manager.svelte.ts' as string)) as {
      sessionManagerStore: { getSessionManager(id: string): { connectionKey?: string } | undefined };
    };
    const d = ds.desktopStore.desktops.find((x) => x.id === ds.desktopStore.activeDesktopId)!;
    const p = d.processes.find((x) => x.id === d.foregroundProcessId) ?? d.processes.find((x) => x.sessionManagerId);
    const smId = p?.sessionManagerId ?? '';
    return { desktopId: d.id, smId, key: sms.sessionManagerStore.getSessionManager(smId)?.connectionKey ?? '' };
  });
}

async function managerStates(page: Page, ids: string[]): Promise<(string | undefined)[]> {
  return page.evaluate(async (ids) => {
    const sms = (await import('/src/lib/stores/session-manager.svelte.ts' as string)) as {
      sessionManagerStore: { getSessionManager(id: string): { state?: string } | undefined };
    };
    return ids.map((id) => sms.sessionManagerStore.getSessionManager(id)?.state);
  }, ids);
}

/** Disconnect <host> from its popover row, answering the question it asks. */
async function disconnectFromPopover(page: Page, fragment: string): Promise<void> {
  await openConnections(page);
  const row = hostRow(page, fragment);
  await expect(row).toHaveAttribute('data-state', 'connected', { timeout: 60_000 });
  const asked = new Promise<string>((resolve) => {
    page.once('dialog', (d) => {
      resolve(d.message());
      void d.accept();
    });
  });
  await row.locator('[data-act="disconnect"]').click();
  expect(await asked).toMatch(/^Disconnect .+\? Its sessions keep running there/);
  await expect(row).toHaveAttribute('data-state', /disconnected|failed/, { timeout: 30_000 });
  await expect(row).toContainText('unreachable');
}

/** Expands the active desktop's row in the tree, so its host note (a child row) is shown. */
async function expandActiveDesktop(page: Page): Promise<void> {
  const row = page.locator('.tab-bar .tab.active');
  if ((await row.getAttribute('aria-expanded')) === 'true') return;
  await row.hover();
  await row.locator('.chev').dispatchEvent('mousedown');
  await expect(row).toHaveAttribute('aria-expanded', 'true');
}

async function expectOutput(page: Page, text: string): Promise<void> {
  await expect(page.locator(`${active}.execution-block`).last()).toContainText(text, { timeout: 60_000 });
}

/** Ends a desktop a test made on a host: the daemon owns it, so closing the page does not. */
async function shutdownDesktop(page: Page, id: string): Promise<void> {
  await page.evaluate(async (id) => {
    const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { shutdownDesktop(id: string, options?: { force?: boolean }): Promise<unknown> };
    };
    await ds.desktopStore.shutdownDesktop(id, { force: true });
  }, id).catch(() => undefined);
}

test.describe('Hosts on the rail: disconnect and reconnect', () => {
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

  /**
   * Disconnect from the popover → the host reads unreachable on every surface, and each of its
   * managers is told → Reconnect from the rail's host note → a command runs on the host.
   */
  async function disconnectThenReconnect(browser: Browser, uri: string, fragment: string): Promise<void> {
    const ctx: BrowserContext = await browser.newContext();
    try {
      const page = await ctx.newPage();
      const frames = recordFrames(page);
      await installBackendSocketSeam(page);
      await waitForSession(page, `/?auto-session=${encodeURIComponent(uri)}`);
      await waitForRestoreSettled(page, 60_000);
      await runCommand(page, 'Write-Output "before-disconnect"');
      await expectOutput(page, 'before-disconnect');
      const { smId, key } = await activeManager(page);
      expect(smId).not.toBe('');
      expect(key).toContain(fragment);

      const detachedAt = Date.now();
      await disconnectFromPopover(page, fragment);

      // The wire: the host was detached by key; no manager was ended.
      expect(ofType(frames.sent, 'connection:detach').map((f) => f.payload.connectionKey)).toEqual([key]);
      expect(ofType(frames.sent, 'sm:disconnect')).toHaveLength(0);
      // What the managers are told: `disconnected`, and nothing brings them back by itself.
      await expect.poll(() => managerStates(page, [smId]), { timeout: 30_000 }).toEqual(['disconnected']);
      expect(ofType(frames.received, 'sm:state-changed').some(
        (f) => f.payload.sessionManagerId === smId && f.payload.state === 'disconnected')).toBe(true);
      await closeConnections(page);
      await expect(banner(page)).toBeVisible({ timeout: 10_000 });
      await expect(banner(page)).toContainText('Connection lost');
      await expect(page.locator('[data-testid="connection-strip"]')).toHaveAttribute('data-state', /disconnected|failed/);
      await page.waitForTimeout(3_000);
      expect(await managerStates(page, [smId])).toEqual(['disconnected']);
      expect(ofType(frames.sent, 'sm:reconnect')).toHaveLength(0);
      // Nor did the page ask the host anything that connects it: a listing of a down host used to
      // undo the Disconnect 27ms after it (the rail listed it again under a second manager's URI).
      const asked = frames.sent.filter((f) => f.at >= detachedAt && (
        (f.type === 'desktop:list' && String(f.payload.host ?? '').includes(fragment)) ||
        f.type === 'workspace:openTab' || f.type === 'sm:connect'));
      expect(asked.map((f) => f.type)).toEqual([]);

      // The rail: the host note under the desktop says so, and its first act reconnects.
      await expandActiveDesktop(page);
      const note = hostNote(page, fragment);
      await expect(note).toBeVisible({ timeout: 10_000 });
      await expect(note).toContainText('unreachable');
      await note.locator('[data-act="reconnect"]').click();

      await expect(note).toHaveCount(0, { timeout: RECONNECT_MS });
      await expect.poll(() => managerStates(page, [smId]), { timeout: 30_000 }).toEqual(['connected']);
      expect(ofType(frames.sent, 'sm:reconnect').map((f) => f.payload.sessionManagerId)).toEqual([smId]);
      await expect(banner(page)).toHaveCount(0, { timeout: 30_000 });

      await runCommand(page, 'Write-Output "after-reconnect"');
      await expectOutput(page, 'after-reconnect');
      await openConnections(page);
      await expect(hostRow(page, fragment)).toHaveAttribute('data-state', 'connected');
    } finally {
      await ctx.close();
    }
  }

  test('WSL: disconnect from the popover, reconnect from the rail, and a command runs', async ({ browser }) => {
    test.skip(!wslReady, 'WSL fixture/session-server not available');
    test.setTimeout(480_000);
    await disconnectThenReconnect(browser, `wsl://${distro}`, distro!);
  });

  test('SSH: disconnect from the popover, reconnect from the rail, and a command runs', async ({ browser }) => {
    test.skip(!sshReady, 'SSH fixture/workspace-server not available');
    test.setTimeout(480_000);
    await disconnectThenReconnect(browser, SSH_URI, SSH_FRAGMENT);
  });

  /**
   * §4.2 "Reconnect is one act": two desktops hold two managers on one host. Reconnect pressed in
   * desktop B's banner sends B's manager first, a second press while it runs sends nothing, the act
   * stays pending past the backend's acknowledgement until both sessions are usable, and then
   * both desktops run a command.
   */
  test('SSH: two desktops on one host, reconnected from desktop B\'s banner', async ({ browser }) => {
    test.skip(!sshReady, 'SSH fixture/workspace-server not available');
    test.setTimeout(600_000);
    const ctx = await browser.newContext();
    try {
      const page = await ctx.newPage();
      const frames = recordFrames(page);
      await installBackendSocketSeam(page);
      await waitForSession(page, `/?auto-session=${encodeURIComponent(SSH_URI)}`);
      await waitForRestoreSettled(page, 60_000);
      const a = await activeManager(page);
      await addDesktop(page, SSH_URI, 120_000);
      const b = await activeManager(page);
      expect(b.desktopId).not.toBe(a.desktopId);
      expect(b.smId).not.toBe(a.smId);
      expect(b.key).toBe(a.key);
      const tabA = page.locator(`.tab-bar .tab[data-row-key="desktop:${a.desktopId}"]`);

      await disconnectFromPopover(page, SSH_FRAGMENT);
      await closeConnections(page);
      // Both managers are told, not only the one this page is looking at.
      await expect.poll(() => managerStates(page, [a.smId, b.smId]), { timeout: 30_000 })
        .toEqual(['disconnected', 'disconnected']);

      const sentBefore = ofType(frames.sent, 'sm:reconnect').length;
      expect(sentBefore).toBe(0);
      await expect(banner(page)).toBeVisible({ timeout: 10_000 });
      await banner(page).locator('.reconnect-btn.primary').click();

      // B's manager is the one sent.
      await expect.poll(() => ofType(frames.sent, 'sm:reconnect').length, { timeout: 10_000 }).toBeGreaterThan(0);
      const first = ofType(frames.sent, 'sm:reconnect')[0];
      expect(first.payload.sessionManagerId).toBe(b.smId);

      // A second press while the act runs sends nothing.
      const second = await page.evaluate(async (key) => {
        const cs = (await import('/src/lib/utils/connection-summary.ts' as string)) as {
          hostReconnect(): { reconnectHost(key: string, prefer?: string): Promise<string> };
        };
        return cs.hostReconnect().reconnectHost(key);
      }, b.key);
      expect(second).toBe('already-reconnecting');

      // Pending past the acknowledgement: when the act ends, every session it waited for is
      // usable. Read in the page at the moment the act concludes, not after the fact.
      const atEnd = await page.evaluate(async ({ key, ids, bound }) => {
        const cs = (await import('/src/lib/utils/connection-summary.ts' as string)) as {
          hostReconnect(): { isReconnecting(key: string): boolean };
        };
        const sms = (await import('/src/lib/stores/session-manager.svelte.ts' as string)) as {
          sessionManagerStore: { getSessionManager(id: string): { state?: string } | undefined };
        };
        const until = Date.now() + bound;
        while (cs.hostReconnect().isReconnecting(key) && Date.now() < until) {
          await new Promise((r) => setTimeout(r, 20));
        }
        return { endedAt: Date.now(), states: ids.map((id) => sms.sessionManagerStore.getSessionManager(id)?.state) };
      }, { key: b.key, ids: [a.smId, b.smId], bound: RECONNECT_MS });
      expect(atEnd.states).toEqual(['connected', 'connected']);
      const ack = frames.received.find(
        (f) => f.type !== 'rpc:progress' && f.type.startsWith('sm:reconnect')
          && f.payload.correlationId === first.payload.correlationId);
      expect(ack, 'the backend acknowledged the sm:reconnect').toBeDefined();
      expect(atEnd.endedAt).toBeGreaterThanOrEqual(ack!.at);

      // How many reconnects it took: one for B, and A only if it was still down after the grace
      // period. Each is a distinct manager, B's first.
      const sent = ofType(frames.sent, 'sm:reconnect').map((f) => f.payload.sessionManagerId as string);
      test.info().annotations.push({ type: 'sm:reconnect sent', description: sent.join(', ') });
      expect(sent[0]).toBe(b.smId);
      expect(new Set(sent).size).toBe(sent.length);
      expect(sent.length).toBeLessThanOrEqual(2);

      // Both desktops are usable.
      await runCommand(page, 'Write-Output "from-b-after"');
      await expectOutput(page, 'from-b-after');
      await tabA.click();
      await expect(page.locator(`.tab-bar .tab.active[data-row-key="desktop:${a.desktopId}"]`)).toHaveCount(1);
      await runCommand(page, 'Write-Output "from-a-after"');
      await expectOutput(page, 'from-a-after');
    } finally {
      await ctx.close();
    }
  });

  /**
   * §4.2 "Listings when a host is down": a host's desktops not open here stay listed after a
   * disconnect, marked with when they were last seen, not attachable, with Reconnect beside them;
   * after Reconnect they are live again.
   */
  test('SSH: a host\'s desktops not open here outlive its disconnect', async ({ browser }) => {
    test.skip(!sshReady, 'SSH fixture/workspace-server not available');
    test.setTimeout(480_000);
    const ctxA = await browser.newContext();
    const ctxB = await browser.newContext();
    let a: Page | undefined;
    let made: string | null = null;
    try {
      // Page A makes a desktop on the host and closes it: one that is a tab anywhere is a tab in B too (#489).
      a = await ctxA.newPage();
      await installBackendSocketSeam(a);
      await waitForSession(a, `/?auto-session=${encodeURIComponent(SSH_URI)}`);
      await waitForRestoreSettled(a, 60_000);
      await openConnections(a);
      const rowA = hostRow(a, SSH_FRAGMENT);
      await expect(rowA.locator('[data-testid="host-status"]')).toHaveCount(0, { timeout: 60_000 });
      await rowA.getByRole('button', { name: /New desktop on/ }).click();
      made = await a.evaluate(async () => {
        const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { activeDesktopId: string } };
        return ds.desktopStore.activeDesktopId;
      });
      await waitForLayoutPersisted(a, (ds) => ds.some((d) => d.id === made));
      await a.evaluate(async (id) => {
        const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { closeDesktop(id: string): void } };
        ds.desktopStore.closeDesktop(id);
      }, made);
      await waitForLayoutPersisted(a, (ds) => ds.some((d) => d.id === made && !!d.detachedAt));

      // Page B, another window, lists it under "On <host>".
      const b = await ctxB.newPage();
      await installBackendSocketSeam(b);
      await waitForSession(b, `/?auto-session=${encodeURIComponent(SSH_URI)}`);
      await waitForRestoreSettled(b, 60_000);
      const group = b.locator(`[data-testid="not-open-host"][data-connection-key*="${SSH_FRAGMENT}"]`);
      const item = group.locator(`.host-item[data-desktop-id="${made}"]`);
      await expect(item).toBeVisible({ timeout: 60_000 });
      await expect(item.getByRole('button').first()).toBeEnabled();

      await disconnectFromPopover(b, SSH_FRAGMENT);
      await closeConnections(b);

      // Kept, marked, not attachable, Reconnect offered.
      await expect(group).toHaveAttribute('data-stale', 'true', { timeout: 30_000 });
      await expect(group.locator('[data-testid="not-open-host-note"]')).toHaveText(/· last seen \d{1,2}:\d\d/);
      await expect(item).toBeVisible();
      await expect(item.getByRole('button').first()).toBeDisabled();
      const reconnect = group.locator('[data-act="reconnect"]');
      await expect(reconnect).toBeVisible();
      await reconnect.click();

      await expect(group).not.toHaveAttribute('data-stale', 'true', { timeout: RECONNECT_MS });
      await expect(item.getByRole('button').first()).toBeEnabled({ timeout: 60_000 });
    } finally {
      if (a && made) await shutdownDesktop(a, made);
      await ctxA.close();
      await ctxB.close();
    }
  });
});
