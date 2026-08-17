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

    // The container runs a DEPLOYED linux session-server payload, and port detection lives in
    // it. `tests/playwright/fixtures/ssh/setup.sh` refuses to start when that payload is older
    // than src/, precisely so a green run cannot mean "tested code you did not write" — this
    // test then exercises an old watcher and reports a product failure for a fixture problem.
    // Rebuild with `bash scripts/build.sh` (needs a WSL-native node; a corepack that resolves
    // to the Windows nvm install fails with ERR_VM_DYNAMIC_IMPORT_CALLBACK_MISSING), then set
    // BEAGLE_PORTS_REMOTE_E2E=1 to run this.
    test.skip(
      process.env.BEAGLE_PORTS_REMOTE_E2E !== '1',
      'remote port detection needs a freshly built SSH fixture payload — see comment above'
    );
  });

  test('appears in its own desktop and not in another', async ({ page }) => {
    // Desktop 2 is the SSH host; open a listener there and let the watcher detect it.
    await addDesktop(page, 'workspace://testuser@beagle-test-ssh');
    const port = 18000 + (Date.now() % 900);

    await runCommand(page, `nohup python3 -m http.server ${port} >/dev/null 2>&1 & sleep 1; echo started`);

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
