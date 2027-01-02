// e2e: windows: an SSH session never binds its foreground process on a Linux backend (Linux tier run 2026-12-13); investigate
import { test, expect, type Page } from '@playwright/test';
import {
  gotoApp,
  textarea,
  tabs,
  newTabButton,
  addDesktop as addDesktopFixture,
  runCommand,
  checkSshFixture,
  checkWorkspaceServer,
  statusMenu,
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
 *   WindowStatusBar.svelte → status ⋯ → status-menu-ports, status-port-prompt
 *   App.svelte        → .ports-panel
 *   PortsDrawer.svelte → [data-testid=ports-panel|ports-empty|ports-elsewhere|forward-prompt|port-row]
 */

const active = '.desktop-content:not(.hidden) ';

// The PORTS button moved into the status bar's ⋯ (core-state UI, Decision 6); a waiting prompt is a status item.
const togglePorts = (page: Page) => statusMenu(page, 'ports');
const portPrompt = (page: Page) => page.getByTestId('status-port-prompt');
const drawer = (page: Page) => page.locator(`${active}[data-testid="ports-panel"]`);
const prompts = (page: Page) => drawer(page).locator('[data-testid="forward-prompt"]');
const elsewhereNote = (page: Page) => drawer(page).locator('[data-testid="ports-elsewhere"]');

async function openDrawer(page: Page): Promise<void> {
  if (!(await drawer(page).isVisible().catch(() => false))) {
    await togglePorts(page);
  }
  await expect(drawer(page)).toBeVisible({ timeout: 5_000 });
}

// See the shared fixture: it also handles the connection-picker popover the "+" button opens
// once any profile exists, which this file's own copy did not.
async function addDesktop(page: Page, connectionUri: string): Promise<void> {
  await addDesktopFixture(page, connectionUri, 60_000);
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

  await togglePorts(page);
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

    // This was opt-in for a while, "no forward:detected arrives for a listener started on the
    // host". The fixture image has no `ss` (iproute2), the watcher's only source, so every
    // snapshot threw and was caught as "no listeners". NetworkService now reads /proc/net when
    // ss cannot run (ProcNetListeners) — the same gap on any minimal host a user connects to.
  });

  test('appears in its own desktop and not in another', async ({ page }) => {
    // Desktop 2 is the SSH host; open a listener there and let the watcher detect it.
    await addDesktop(page, 'workspace://testuser@beagle-test-ssh');
    const port = 18000 + (Date.now() % 900);

    // The remote session is PowerShell, not bash — `cmd &` there is the call operator, not
    // backgrounding, so a `nohup ... &` line starts nothing and the test reads as a detection
    // failure. Start the program from PowerShell instead — with
    // [Diagnostics.Process]::Start, not Start-Process: under a host terminal ps-bash's lookup hook
    // (HostTerminalLookup) swaps every program for an Invoke-BashNative stand-in, and Start-Process
    // resolves its -FilePath through that same lookup and tries to exec the stand-in's script text
    // ("An error occurred trying to start process 'begin { $__psbash_argv = ..."). That is a ps-bash
    // bug of its own; this spec is about the drawer.
    await runCommand(
      page,
      `$null = [System.Diagnostics.Process]::Start('python3', '-m http.server ${port}'); Start-Sleep -Seconds 2; 'started'`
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
    await expect(elsewhereNote(page).or(portPrompt(page)).first())
      .toBeVisible({ timeout: 10_000 });

    // Clean up the listener on the SSH host.
    await tabs(page).nth(1).click();
    await runCommand(page, `pkill -f "http.server ${port}" || true`);
  });
});
