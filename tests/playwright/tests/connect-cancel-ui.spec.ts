import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand, assertTextOutput, newTabButton, closeAllSessions } from '../fixtures';
import { startSshTarpit, type SshTarpit } from '../fixtures/ssh-tarpit';

// A tab stuck on "Connecting..." must be something the user can end, from the tab itself, and
// ending it must clean up: the tab goes at once, nothing comes back when the abandoned connect
// finally fails, and no "Connection failed" toast arrives for a tab the user already closed.
//
// The host is a local tarpit (fixtures/ssh-tarpit.ts): it accepts the TCP connect and never
// speaks, so the connect sits in the SSH handshake for the backend's full handshake budget (15s,
// WorkspaceConnection.SshAuthTimeoutMs) — the "Connecting... forever" a host that answers and
// then hangs produces. A TEST-NET address no longer does: an unanswered TCP connect now fails as
// HostUnreachable at its own 5s budget, and these tests would race that failure instead of
// cancelling a connect. No backend setting is changed; E2E runs the production budgets.
/** WorkspaceConnection.SshAuthTimeoutMs: how long the tarpit can hold a connect in the handshake. */
const HANDSHAKE_BUDGET_MS = 15_000;

test.describe.configure({ mode: 'serial' });

let tarpit: SshTarpit;

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
  // One per test: a fresh port is a fresh connection key, so nothing a previous test abandoned
  // can be mistaken for this test's connect.
  tarpit = await startSshTarpit();
});

test.afterEach(async () => {
  await tarpit?.close();
});

test('a tab stuck connecting can be cancelled from its menu, and stays gone', async ({ localPage: page }) => {
  test.setTimeout(120_000);

  // A shell TAB connecting to the host. `/workspace` adds a machine to the desktop's console now (docs/features/cli.md),
  // so the tab is opened through the store's own path — the one `/workspace` used to take.
  await page.evaluate(async (port) => {
    const m = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktopId: string | null; createAndConnectProcess(d: string, k: string, uri: string, name: string): string } };
    if (m.desktopStore.activeDesktopId) {
      m.desktopStore.createAndConnectProcess(m.desktopStore.activeDesktopId, 'ssh', `workspace://beagle@127.0.0.1:${port}`, `beagle@127.0.0.1:${port}`);
    }
  }, tarpit.port);

  const tab = page.locator('.children[data-active] [data-testid="process-row"]', { hasText: '127.0.0.1' });
  await expect(tab, 'the connecting tab never appeared').toHaveCount(1, { timeout: 10_000 });
  // The connect has reached the host and is waiting in the handshake: what is cancelled below is
  // a live connect, not one that has not started or has already failed.
  await expect.poll(() => tarpit.accepted(), { timeout: 10_000, message: 'the connect never reached the host' })
    .toBeGreaterThan(0);

  await tab.click({ button: 'right' });
  const cancel = page.locator('.context-menu .context-menu-item', { hasText: 'Cancel connection and close' });
  await expect(cancel, 'a connecting tab offers no way to cancel it').toBeVisible({ timeout: 5_000 });
  await cancel.click();

  await expect(tab, 'Cancel did not close the connecting tab').toHaveCount(0, { timeout: 5_000 });

  // Outlive the abandoned connect. Closing the tab abandons it (ProcessTaskbar): the backend runs
  // it to its end, which against the tarpit is the handshake deadline, and the host sees the
  // socket close then. That is the moment a failure would be reported, so it is what the checks
  // below wait past. (The host is dialled once more after it: a failed bootstrap starts the
  // backend's background doctor — WorkspaceMessageHandler.OnManagerBootstrapFailed — whose probe
  // is not a reconnect and puts nothing on screen. So the accept count is not asserted.)
  await tarpit.idle(HANDSHAKE_BUDGET_MS + 10_000);
  // A deliberate window, not a stand-in for a signal: what is asserted is that NOTHING arrives
  // after the connect ended — no resurrected tab, no failure toast for a tab already closed.
  await page.waitForTimeout(2_000);
  await expect(tab).toHaveCount(0);
  await expect(page.getByText('Connection failed')).toHaveCount(0);

  // And the desktop is usable: the local session is in front and takes commands.
  await runCommand(page, 'Write-Output "after-connect-cancel"');
  await assertTextOutput(page, 'after-connect-cancel');
});

test('a saved connection stuck connecting can be cancelled from the picker, whether or not the backend confirms', async ({ localPage: page }) => {
  test.setTimeout(150_000);
  type Socketed = { __beagleBackendSocket: WebSocket; __beagleOrigSend?: WebSocket['send'] };

  // A saved profile for the tarpit, through the app's own backend socket.
  const profileId = await page.evaluate(async (port) => {
    const socket = (window as unknown as Socketed).__beagleBackendSocket;
    const correlationId = `e2e-picker-${Date.now()}`;
    return new Promise<string>((resolve, reject) => {
      const onMessage = (e: MessageEvent) => {
        const msg = JSON.parse(String(e.data)) as { type: string; payload?: { correlationId?: string; profile?: { id: string }; error?: string } };
        if (msg.payload?.correlationId !== correlationId) return;
        socket.removeEventListener('message', onMessage);
        if (msg.type === 'profile:created' && msg.payload.profile) resolve(msg.payload.profile.id);
        else reject(new Error(msg.payload?.error ?? msg.type));
      };
      socket.addEventListener('message', onMessage);
      socket.send(JSON.stringify({ type: 'profile:create', payload: { correlationId,
        profile: { name: '__e2e_picker_cancel__', transportKind: 'ssh', hostname: '127.0.0.1', port, username: 'beagle' } } }));
      setTimeout(() => reject(new Error('profile:create got no answer')), 10_000);
    });
  }, tarpit.port);

  const item = page.locator(`.picker-popover [data-profile-id="${profileId}"]`);
  const openPicker = async () => {
    await newTabButton(page).click();
    await expect(page.locator('.picker-popover')).toBeVisible({ timeout: 5_000 });
  };
  // Clicked away, as a user does. Escape only reaches the picker with focus inside it, and a
  // picker left open intercepts the next "+ New" click until the test times out.
  const closePicker = async () => {
    const backdrop = page.locator('.picker-backdrop');
    if (!(await backdrop.isVisible().catch(() => false))) return;
    const box = await backdrop.boundingBox();
    if (box) await backdrop.click({ position: { x: box.width - 5, y: box.height - 5 } });
    await expect(backdrop).toHaveCount(0, { timeout: 5_000 });
  };
  /**
   * Connects the profile from the picker and reopens it on the Connecting badge. Returns when the
   * connect started, which bounds how long the tarpit can still hold it.
   */
  const startConnect = async (): Promise<number> => {
    await openPicker();
    const started = Date.now();
    await item.click();
    await openPicker();
    await expect(item, 'the picker never showed the connect in progress')
      .toHaveAttribute('data-connection-state', /connecting|reconnecting/, { timeout: 15_000 });
    return started;
  };

  try {
    // 1. Cancel, and the backend confirms it: the badge ends well before the local fallback.
    await startConnect();
    await item.getByTestId('connection-cancel').click();
    await expect(item, 'a confirmed Cancel left the badge on Connecting')
      .not.toHaveAttribute('data-connection-state', /connecting|reconnecting/, { timeout: 8_000 });
    await closePicker();

    // 2. Cancel that never reaches the backend (a bridge that has stopped answering): the
    //    user's Cancel still ends the badge, on its own, and says the host did not confirm.
    //    The local fallback is CANCEL_CONFIRM_MS (10s, stores/connection.svelte.ts) after the
    //    click, and the backend's own failure is the handshake budget (15s) after the connect
    //    began; the reason must read `cancelled`, so the fallback has to land first.
    const started = await startConnect();
    await page.evaluate(() => {
      const w = window as unknown as Socketed;
      const socket = w.__beagleBackendSocket;
      w.__beagleOrigSend ??= socket.send.bind(socket);
      const orig = w.__beagleOrigSend;
      socket.send = (data: string | ArrayBufferLike | Blob | ArrayBufferView) => {
        if (typeof data === 'string' && data.includes('"type":"workspace:cancel"')) return;
        orig(data);
      };
    });
    try {
      const clicked = Date.now();
      await item.getByTestId('connection-cancel').click();
      await expect(item, 'an unconfirmed Cancel left the badge on Connecting for good')
        .toHaveAttribute('data-failure-reason', 'cancelled', { timeout: 15_000 });
      // The margin this step runs on: how far ahead of the backend's own failure the local
      // fallback landed. Printed so a squeeze shows in the log before it shows as a flake.
      console.log(`[connect-cancel-ui] unconfirmed cancel: clicked ${clicked - started}ms into the connect, ` +
        `settled at ${Date.now() - started}ms; backend failure due at ~${HANDSHAKE_BUDGET_MS}ms`);
      await expect(item).toHaveAttribute('data-connection-state', 'failed');
    } finally {
      await page.evaluate(() => {
        const w = window as unknown as Socketed;
        if (w.__beagleOrigSend) { w.__beagleBackendSocket.send = w.__beagleOrigSend; delete w.__beagleOrigSend; }
      });
    }
    await closePicker();

    // 3. The link to the backend drops mid-connect: nothing will ever report on that connect to
    //    this page, so the badge must end rather than spin.
    await startConnect();
    await page.evaluate(() => (window as unknown as Socketed).__beagleBackendSocket.close());
    await expect(item, 'a dropped link left the badge on Connecting')
      .toHaveAttribute('data-failure-reason', 'disconnected', { timeout: 5_000 });
    await closePicker();
  } finally {
    await closePicker().catch(() => {});
    // After the link drop the page reconnects on a new socket, which the seam re-captures.
    await page.waitForFunction(() => (window as unknown as Socketed).__beagleBackendSocket?.readyState === WebSocket.OPEN,
      undefined, { timeout: 30_000 }).catch(() => {});
    await page.evaluate(async (id) => {
      const socket = (window as unknown as Socketed).__beagleBackendSocket;
      socket.send(JSON.stringify({ type: 'profile:delete', payload: { id, correlationId: `e2e-del-${Date.now()}` } }));
    }, profileId).catch(() => {});
    // The connects made desktops on the tarpit host; leave none for the specs that follow.
    await closeAllSessions();
  }
});

test('every tab offers Close from its menu', async ({ localPage: page }) => {
  // Two processes so the taskbar shows; the second is local and connects at once.
  // A shell tab connecting to the host, through the store's own path (see the first test).
  await page.evaluate(async (port) => {
    const m = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktopId: string | null; createAndConnectProcess(d: string, k: string, uri: string, name: string): string } };
    if (m.desktopStore.activeDesktopId) {
      m.desktopStore.createAndConnectProcess(m.desktopStore.activeDesktopId, 'ssh', `workspace://beagle@127.0.0.1:${port}`, `beagle@127.0.0.1:${port}`);
    }
  }, tarpit.port);
  const local = page.locator('.children[data-active] [data-testid="process-row"]').first();
  await expect(local).toBeVisible({ timeout: 10_000 });
  await local.click({ button: 'right' });
  await expect(page.locator('.context-menu .context-menu-item', { hasText: /^(Close|Cancel connection and close)$/ }))
    .toBeVisible({ timeout: 5_000 });
  await page.locator('.context-menu-backdrop').click({ position: { x: 2, y: 2 } });

  // Leave nothing connecting behind for the next spec.
  const stuck = page.locator('.children[data-active] [data-testid="process-row"]', { hasText: '127.0.0.1' });
  await stuck.click({ button: 'right' });
  await page.locator('.context-menu .context-menu-item', { hasText: 'Cancel connection and close' }).click();
  await expect(stuck).toHaveCount(0, { timeout: 5_000 });
});
