// e2e: linux
import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import { resetAppState, textarea, runCommand, assertTextOutput, openConnectionPicker, closeAllSessions, tabs, removeConsoleMachines } from '../fixtures';
import { startSshTarpit, type SshTarpit } from '../fixtures/ssh-tarpit';

// A machine stuck connecting must be something the user can end, and ending it must clean up. A host picked in the
// Connection picker joins the current desktop's console (docs/features/cli.md, Decision 7): its connecting state is on
// the console's target button and its row in the target dialog, and Cancel is on that row. Cancelled, the machine
// stays in the console as `⊘ … cancelled` (its waiting commands fail, nothing runs elsewhere), nothing comes back
// when the abandoned connect finally fails, and no "Connection failed" toast arrives for a connect the user ended.
// A connect left to fail says so in a toast and on its row ("couldn't connect", with Retry), and the command line goes
// back to the machine it was on (the entry in the output that says why is connect-failed.spec.ts's).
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

test.afterEach(async ({ localPage }) => {
  await removeConsoleMachines(localPage);
  await tarpit?.close();
});

const target = (page: Page) => page.locator('.desktop-content:not(.hidden) [data-testid="console-target"]');

/** Types the tarpit's address into the Connection picker's Host box and presses Enter: the machine joins the console. */
async function addTarpitFromPicker(page: Page, port: number): Promise<string> {
  const label = `beagle@127.0.0.1:${port}`;
  await openConnectionPicker(page);
  const box = page.locator('[data-testid="host-box"]');
  await box.fill(label);
  await expect(page.locator('[data-testid="host-resolved"]')).toHaveAttribute('data-uri', `workspace://${label}`, { timeout: 5_000 });
  await box.press('Enter');
  await expect(page.locator('.picker-popover')).toHaveCount(0, { timeout: 5_000 });
  return label;
}

test('a machine stuck connecting can be cancelled from its row in the target dialog, and stays cancelled', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  const tabsBefore = await tabs(page).count();

  await addTarpitFromPicker(page, tarpit.port);
  // No tab: the machine is the console's target, connecting.
  // By its accessible name: the button's own text shortens a long label in the middle.
  await expect(target(page), 'the picked host did not become the target').toHaveAttribute('aria-label', /Runs on 127\.0\.0\.1,/, { timeout: 10_000 });
  await expect(target(page)).toHaveAttribute('data-status', 'connecting');
  await expect(tabs(page)).toHaveCount(tabsBefore);
  // The connect has reached the host and is waiting in the handshake: what is cancelled below is
  // a live connect, not one that has not started or has already failed.
  await expect.poll(() => tarpit.accepted(), { timeout: 10_000, message: 'the connect never reached the host' })
    .toBeGreaterThan(0);

  await target(page).click();
  const row = page.getByTestId('console-target-dialog').locator('[data-testid="console-machine-row"]', { hasText: '127.0.0.1' });
  await expect(row).toHaveAttribute('data-status', 'connecting');
  await expect(row).toContainText('connecting…');
  await row.getByTestId('console-machine-cancel').click();
  await expect(row, 'Cancel did not end the connect').toHaveAttribute('data-status', 'failed', { timeout: 5_000 });
  await expect(row).toContainText('cancelled');
  await expect(row.getByTestId('console-machine-retry')).toBeVisible();
  await expect(target(page)).toHaveAttribute('data-status', 'failed');
  await page.keyboard.press('Escape');

  // Outlive the abandoned connect: the backend runs it to its end, which against the tarpit is the handshake deadline,
  // and the host sees the socket close then. That is the moment a failure would be reported, so it is what the checks
  // below wait past. (A failed bootstrap starts the backend's background doctor, whose probe dials the host once more
  // and puts nothing on screen, so the accept count is not asserted.)
  await tarpit.idle(HANDSHAKE_BUDGET_MS + 10_000);
  // A deliberate window, not a stand-in for a signal: what is asserted is that NOTHING arrives
  // after the connect ended — no machine coming back to life, no failure toast for a connect already cancelled.
  await page.waitForTimeout(2_000);
  await expect(target(page)).toHaveAttribute('data-status', 'failed');
  await expect(page.getByText('Connection failed')).toHaveCount(0);
  await expect(tabs(page)).toHaveCount(tabsBefore);

  // And the console is usable: back on this computer (machine 1), it takes commands.
  await textarea(page).focus();
  await page.keyboard.press('Control+Alt+1');
  await expect(target(page)).toHaveAttribute('data-status', 'ready', { timeout: 5_000 });
  await runCommand(page, 'Write-Output "after-connect-cancel"');
  await assertTextOutput(page, 'after-connect-cancel');
});

test('a machine whose connect fails says so on its row and a toast, gives the line back, and offers Retry', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  const home = (await target(page).textContent())!.trim();
  await addTarpitFromPicker(page, tarpit.port);
  await expect(target(page)).toHaveAttribute('aria-label', /Runs on 127\.0\.0\.1,/, { timeout: 10_000 });
  await expect(target(page)).toHaveAttribute('data-status', 'connecting');

  // Left alone, the tarpit holds the connect for the handshake budget and the backend fails it.
  await expect(page.getByText('Connection failed').first()).toBeVisible({ timeout: HANDSHAKE_BUDGET_MS + 30_000 });
  // Nothing is typed, so the line goes back to the machine it was on, and the output keeps the reason.
  await expect(target(page), 'the command line stayed on the machine that failed').toHaveText(home, { timeout: 10_000 });
  await expect(target(page)).toHaveAttribute('data-status', 'ready');
  const entry = page.locator('.desktop-content:not(.hidden) .execution-block').filter({ has: page.getByTestId('connect-failed-acts') });
  await expect(entry, 'the output does not say the connect failed').toHaveCount(1);
  await expect(entry).toContainText('127.0.0.1');
  await target(page).click();
  const row = page.getByTestId('console-target-dialog').locator('[data-testid="console-machine-row"]', { hasText: '127.0.0.1' });
  await expect(row).toContainText("couldn't connect");
  await expect(row).not.toContainText('cancelled');

  // Retry connects again (the tarpit sees a new dial), and the row is connecting until it is cancelled.
  const dialled = tarpit.accepted();
  await row.getByTestId('console-machine-retry').click();
  await expect(row).toHaveAttribute('data-status', 'connecting', { timeout: 5_000 });
  await expect.poll(() => tarpit.accepted(), { timeout: 10_000, message: 'Retry never dialled the host' }).toBeGreaterThan(dialled);
  await row.getByTestId('console-machine-cancel').click();
  await expect(row).toHaveAttribute('data-status', 'failed', { timeout: 5_000 });
  await page.keyboard.press('Escape');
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
    await openConnectionPicker(page);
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
    const tabsBefore = await tabs(page).count();
    await startConnect();
    // The profile's machine joined this desktop's console as its target; no desktop or tab was made for it.
    await expect(target(page)).toHaveAttribute('aria-label', /Runs on __e2e_picker_cancel__,/, { timeout: 5_000 });
    await expect(tabs(page)).toHaveCount(tabsBefore);
    await item.getByTestId('connection-cancel').click();
    await expect(item, 'a confirmed Cancel left the badge on Connecting')
      .not.toHaveAttribute('data-connection-state', /connecting|reconnecting/, { timeout: 8_000 });
    await closePicker();
    // The console's machine was cancelled with it.
    await expect(target(page)).toHaveAttribute('data-status', 'failed', { timeout: 5_000 });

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
      socket.send = (data: Parameters<WebSocket['send']>[0]) => {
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
    // The connects added the tarpit host to the console; leave nothing for the specs that follow.
    await removeConsoleMachines(page);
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
