import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand, assertTextOutput, newTabButton, closeAllSessions } from '../fixtures';

// A tab stuck on "Connecting..." must be something the user can end, from the tab itself, and
// ending it must clean up: the tab goes at once, nothing comes back when the abandoned connect
// finally fails, and no "Connection failed" toast arrives for a tab the user already closed.
//
// The host is RFC 5737 TEST-NET-2, which no network routes: the connect hangs until its deadline,
// exactly the "Connecting... forever" a real unreachable host produces. No fixture needed.
const UNREACHABLE = 'beagle@198.51.100.42';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('a tab stuck connecting can be cancelled from its menu, and stays gone', async ({ localPage: page }) => {
  test.setTimeout(120_000);

  await textarea(page).fill(`/workspace ${UNREACHABLE}`);
  await textarea(page).press('Enter');

  const tab = page.locator('.process-taskbar .process-tab', { hasText: '198.51.100.42' });
  await expect(tab, 'the connecting tab never appeared').toHaveCount(1, { timeout: 10_000 });

  await tab.click({ button: 'right' });
  const cancel = page.locator('.context-menu .context-menu-item', { hasText: 'Cancel connection and close' });
  await expect(cancel, 'a connecting tab offers no way to cancel it').toBeVisible({ timeout: 5_000 });
  await cancel.click();

  await expect(tab, 'Cancel did not close the connecting tab').toHaveCount(0, { timeout: 5_000 });

  // Outlive the abandoned connect's own deadline: it must neither resurrect the tab nor report a
  // failure the user did not ask about.
  await page.waitForTimeout(40_000);
  await expect(tab).toHaveCount(0);
  await expect(page.getByText('Connection failed')).toHaveCount(0);

  // And the desktop is usable: the local session is in front and takes commands.
  await runCommand(page, 'Write-Output "after-connect-cancel"');
  await assertTextOutput(page, 'after-connect-cancel');
});

test('a saved connection stuck connecting can be cancelled from the picker, whether or not the backend confirms', async ({ localPage: page }) => {
  test.setTimeout(150_000);
  const host = '198.51.100.44';
  type Socketed = { __beagleBackendSocket: WebSocket; __beagleOrigSend?: WebSocket['send'] };

  // A saved profile for an unroutable host, through the app's own backend socket.
  const profileId = await page.evaluate(async (hostname) => {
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
        profile: { name: '__e2e_picker_cancel__', transportKind: 'ssh', hostname, port: 22, username: 'beagle' } } }));
      setTimeout(() => reject(new Error('profile:create got no answer')), 10_000);
    });
  }, host);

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
  /** Connects the profile from the picker and reopens it on the Connecting badge. */
  const startConnect = async () => {
    await openPicker();
    await item.click();
    await openPicker();
    await expect(item, 'the picker never showed the connect in progress')
      .toHaveAttribute('data-connection-state', /connecting|reconnecting/, { timeout: 15_000 });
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
    await startConnect();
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
      await item.getByTestId('connection-cancel').click();
      await expect(item, 'an unconfirmed Cancel left the badge on Connecting for good')
        .toHaveAttribute('data-failure-reason', 'cancelled', { timeout: 15_000 });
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
    // The connects made desktops on an unroutable host; leave none for the specs that follow.
    await closeAllSessions();
  }
});

test('every tab offers Close from its menu', async ({ localPage: page }) => {
  // Two processes so the taskbar shows; the second is local and connects at once.
  await textarea(page).fill('/workspace beagle@198.51.100.43');
  await textarea(page).press('Enter');
  const local = page.locator('.process-taskbar .process-tab').first();
  await expect(local).toBeVisible({ timeout: 10_000 });
  await local.click({ button: 'right' });
  await expect(page.locator('.context-menu .context-menu-item', { hasText: /^(Close|Cancel connection and close)$/ }))
    .toBeVisible({ timeout: 5_000 });
  await page.locator('.context-menu-backdrop').click({ position: { x: 2, y: 2 } });

  // Leave nothing connecting behind for the next spec.
  const stuck = page.locator('.process-taskbar .process-tab', { hasText: '198.51.100.43' });
  await stuck.click({ button: 'right' });
  await page.locator('.context-menu .context-menu-item', { hasText: 'Cancel connection and close' }).click();
  await expect(stuck).toHaveCount(0, { timeout: 5_000 });
});
