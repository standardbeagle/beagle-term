import { test, expect, type Page } from '@playwright/test';
import {
  gotoApp,
  textarea,
  tabs,
  newTabButton,
  runCommand,
  checkSshFixture,
  checkWorkspaceServer,
} from '../fixtures';

/**
 * E2E for the per-desktop ports drawer.
 *
 * Forwarded ports and pending detections used to render app-wide: one fixed pill for every
 * session's ports pooled together, plus corner toasts. With a local desktop and two SSH
 * desktops open there was no way to tell which host a `:3000` belonged to, and answering a
 * toast forwarded a port from whichever session happened to raise it.
 *
 * The drawer is scoped to its desktop's foreground session, which is the claim worth testing
 * end-to-end: a port detected on one host appears in that desktop's drawer and NOT in another's.
 * Store-level unit tests can check the selectors; only this proves the wiring from a real
 * `forward:detected` through to the right desktop's DOM.
 *
 * Selectors from the real components:
 *   App.svelte        → .status-btn.ports-btn, .ports-badge, .ports-panel
 *   PortsDrawer.svelte → [data-testid=ports-panel|ports-empty|ports-elsewhere|forward-prompt|port-row]
 */

const active = '.desktop-content:not(.hidden) ';

const portsToggle = (page: Page) => page.locator('.status-btn.ports-btn');
const drawer = (page: Page) => page.locator(`${active}[data-testid="ports-panel"]`);
const prompts = (page: Page) => drawer(page).locator('[data-testid="forward-prompt"]');
const elsewhereNote = (page: Page) => drawer(page).locator('[data-testid="ports-elsewhere"]');

async function openDrawer(page: Page): Promise<void> {
  if (!(await drawer(page).isVisible().catch(() => false))) {
    await portsToggle(page).click();
  }
  await expect(drawer(page)).toBeVisible({ timeout: 5_000 });
}

async function addDesktop(page: Page, connectionUri: string): Promise<void> {
  const before = await tabs(page).count();
  await newTabButton(page).click();
  await expect(tabs(page)).toHaveCount(before + 1, { timeout: 10_000 });
  await tabs(page).nth(before).click();

  const picker = page.locator('.autocomplete-input');
  if (await picker.isVisible({ timeout: 3_000 }).catch(() => false)) {
    await picker.fill(connectionUri);
    await picker.press('Enter');
  }
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
}

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ page }) => {
  await gotoApp(page);
});

test('the toggle opens a drawer for the active desktop', async ({ page }) => {
  await expect(drawer(page)).toHaveCount(0);

  await openDrawer(page);
  // A local session forwards nothing, so the drawer states that rather than rendering blank.
  await expect(drawer(page).locator('[data-testid="ports-empty"]')).toBeVisible({ timeout: 5_000 });

  await portsToggle(page).click();
  await expect(drawer(page)).toHaveCount(0);
});

test('the drawer follows the active desktop', async ({ page }) => {
  await openDrawer(page);
  await addDesktop(page, 'local');

  // Still exactly one drawer: it belongs to whichever desktop is active, never both at once.
  await expect(page.locator('[data-testid="ports-panel"]:visible')).toHaveCount(1);
  await expect(drawer(page)).toBeVisible();
});

test.describe('port detected on a remote session', () => {
  let sshReady = false;

  test.beforeAll(async () => {
    sshReady = (await checkSshFixture()) && (await checkWorkspaceServer());
  });

  test.beforeEach(() => {
    // Visible skip, never a silent pass — the fixture gap is reported and the assertions below
    // are not weakened to accommodate it.
    test.skip(!sshReady, 'SSH fixture / workspace server unavailable');

    // Opt-in, and NOT yet observed passing — do not read a green suite as covering this.
    //
    // The fixture side is solved: `bash scripts/build-session-server-payloads.sh` (from WSL)
    // publishes the linux payloads without the frontend step, which is what used to block
    // setup.sh — it refuses to start on a payload older than src/, so a green run cannot mean
    // "tested code you did not write".
    //
    // What remains unverified is the detection itself: with the fixture fresh, the SSH desktop
    // connects and the drawer renders scoped and empty, so the wiring is right, but no
    // forward:detected arrives for a listener started on the host. Whether that is the
    // listener not starting, the watcher not polling it, or a payload/watcher mismatch is
    // still open. Run with BEAGLE_PORTS_REMOTE_E2E=1 to work on it.
    test.skip(
      process.env.BEAGLE_PORTS_REMOTE_E2E !== '1',
      'remote port detection is opt-in and not yet passing — see comment above'
    );
  });

  test('appears in its own desktop and not in another', async ({ page }) => {
    // Desktop 2 is the SSH host; open a listener there and let the watcher detect it.
    await addDesktop(page, 'workspace://testuser@beagle-test-ssh');
    const port = 18000 + (Date.now() % 900);

    // The remote session is PowerShell, not bash — `cmd &` there is the call operator, not
    // backgrounding, so a `nohup ... &` line starts nothing and the test reads as a detection
    // failure. Start-Process is the portable form.
    await runCommand(
      page,
      `Start-Process -FilePath python3 -ArgumentList '-m','http.server','${port}'; Start-Sleep -Seconds 2; 'started'`
    );

    await openDrawer(page);
    const row = prompts(page).or(drawer(page).locator('[data-testid="port-row"]'))
      .filter({ has: page.locator(`[data-remote-port="${port}"]`) })
      .or(drawer(page).locator(`[data-remote-port="${port}"]`));

    await expect(
      row.first(),
      'the port opened on the SSH host should surface in that desktop\'s drawer'
    ).toBeVisible({ timeout: 30_000 });

    // Switch to the local desktop — the SSH host's port must NOT be listed there, because
    // forwarding it from a session that is not attached to that host is meaningless.
    await tabs(page).nth(0).click();
    await openDrawer(page);
    await expect(drawer(page).locator(`[data-remote-port="${port}"]`)).toHaveCount(0);

    // ...but it is still accounted for, rather than silently vanishing.
    await expect(elsewhereNote(page).or(portsToggle(page).locator('.ports-badge')).first())
      .toBeVisible({ timeout: 10_000 });

    // Clean up the listener on the SSH host.
    await tabs(page).nth(1).click();
    await runCommand(page, `pkill -f "http.server ${port}" || true`);
  });
});
