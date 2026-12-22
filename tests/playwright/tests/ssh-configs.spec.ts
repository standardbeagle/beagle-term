// e2e: windows: local shell or ConPTY terminal
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '@playwright/test';
import {
  waitForSession,
  resetAppState,
  runCommand,
  textarea,
  executionOutput,
  xtermContainer,
  activePty,
  ptyHeader,
  checkSshFixture,
  checkWorkspaceServer,
  focusXterm,
  readXtermContent,
  closeAllSessions,
} from '../fixtures';

// All describe groups run serially; each manages its own context/page.
test.describe.configure({ mode: 'serial' });

async function expectXtermText(page: Page, text: string, timeout = 15_000): Promise<void> {
  await expect.poll(() => readXtermContent(page), { timeout }).toContain(text);
}

/**
 * Helper: connect to a workspace URI with a 45s timeout, return the page.
 * Starts from a fresh layout (closeAllSessions), as ssh-pty's groups do: the shared worker-scoped local
 * page this invalidates is re-established by the next resetAppState on it (reestablishSessionIfClosed).
 *
 * Throws on failure — callers must only invoke this when the fixture is confirmed
 * available. If the fixture is unavailable, use test.skip() BEFORE calling this.
 * This ensures connection failures against an available fixture cause test FAILURE,
 * not a silent skip.
 */
async function connectWorkspace(
  browser: import('@playwright/test').Browser,
  uri: string,
): Promise<{ context: BrowserContext; page: Page }> {
  // A fresh layout for each group. The E2E instance keeps its layout, so every group's page used to restore the tabs of
  // the groups before it and reconnect each one: the direct-IP group's tab (127.0.0.1, no key) asked for a password again
  // on every later page, and the "PTY over workspace session" page got an "Authentication required" dialog over its clicks.
  await closeAllSessions();
  const context = await browser.newContext();
  const page = await context.newPage();
  // A connect that needs a credential the fixture's keys cannot give (the direct-IP group: no key for 127.0.0.1) asks
  // for a password and waits for an answer, for the prompt's full three minutes. Closing this page does not end that
  // connect: the backend re-asks the question of the next page that mounts (auth:resync, so a reload never loses one),
  // and the next group's page got an "Authentication required" dialog over everything it clicked. So a question is
  // answered here, with Cancel, which ends the connect — and it ends the wait at once instead of after 45s.
  const authDialog = page.locator('.overlay[aria-label="Authentication required"]');
  let timer: ReturnType<typeof setTimeout> | undefined;
  try {
    await Promise.race([
      waitForSession(page, `/?auto-session=${encodeURIComponent(uri)}`),
      authDialog.waitFor({ state: 'visible', timeout: 0 }).then(() => {
        throw new Error('workspace connection asked for a credential');
      }),
      new Promise((_, reject) => {
        timer = setTimeout(() => reject(new Error('workspace connection timeout')), 45_000);
      }),
    ]);
    return { context, page };
  } catch (err) {
    await cancelCredentialPrompts(page);
    await context.close();
    throw err;
  } finally {
    clearTimeout(timer);
  }
}

/** Answers every credential question on the page with Cancel, so no connect is left waiting on one. */
async function cancelCredentialPrompts(page: Page): Promise<void> {
  const authDialog = page.locator('.overlay[aria-label="Authentication required"]');
  for (let i = 0; i < 3 && (await authDialog.isVisible().catch(() => false)); i++) {
    await authDialog.locator('.cancel-btn').first().click({ timeout: 2_000 }).catch(() => {});
    await expect(authDialog).toBeHidden({ timeout: 2_000 }).catch(() => {});
  }
}

let sshAvailable = false;
let workspaceServerDeployed = false;

test.beforeAll(async () => {
  sshAvailable = await checkSshFixture();
  if (sshAvailable) {
    workspaceServerDeployed = await checkWorkspaceServer();
  }
});

/**
 * Skip the current test if the SSH fixture or workspace server is unavailable.
 * Call this at the START of beforeAll/beforeEach BEFORE attempting any connection,
 * so that connection failures against an available fixture cause FAILURE not SKIP.
 */
function skipIfFixtureUnavailable(reason?: string): boolean {
  if (!sshAvailable) {
    test.skip(true, 'SSH fixture not running (cd tests/playwright/fixtures/ssh && ./setup.sh)');
    return true;
  }
  if (!workspaceServerDeployed) {
    test.skip(true, 'Workspace server not deployed in SSH fixture');
    return true;
  }
  if (reason) {
    test.skip(true, reason);
    return true;
  }
  return false;
}

// ── SSH config alias resolution ──────────────────────────────────────────────
// Tests that the backend correctly resolves SSH config aliases (Host entries)
// to their underlying HostName, Port, User, and IdentityFile directives.

test.describe('SSH config alias (workspace://testuser@beagle-test-ssh)', () => {
  let conn: { context: BrowserContext; page: Page } | null = null;

  test.beforeAll(async ({ browser }) => {
    if (skipIfFixtureUnavailable()) return;
    conn = await connectWorkspace(browser, 'workspace://testuser@beagle-test-ssh');
  });

  test.afterAll(async () => {
    await conn?.context.close();
  });

  test.beforeEach(async () => {
    skipIfFixtureUnavailable();
    await resetAppState(conn!.page);
  });

  test('connects and runs ls via SSH alias', async () => {
    await runCommand(conn!.page, 'ls /tmp | Select-Object -First 3');
    await expect(xtermContainer(conn!.page)).toBeHidden({ timeout: 2_000 });
    await expect(conn!.page.locator('.error-message')).toHaveCount(0);
    await expect(executionOutput(conn!.page).first()).toBeVisible({ timeout: 15_000 });
  });

  test('Get-Location returns Linux path', async () => {
    await runCommand(conn!.page, 'cd /tmp; Get-Location');
    await expect(executionOutput(conn!.page).last()).toContainText('/tmp', { timeout: 15_000 });
  });
});

// ── Direct IP + explicit port ────────────────────────────────────────────────
// Tests workspace connection using direct IP:port without SSH config alias.
// The backend still needs an IdentityFile — on this machine the SSH config
// has a beagle-test-ssh entry, but here we test the raw IP route.
// SSH config won't match 127.0.0.1:2232, so the backend must find keys
// from the beagle-test-ssh alias's IdentityFile (which is only matched by alias).
// Instead we use the SSH config entry that matches, proving explicit port works.

test.describe('explicit port (workspace://testuser@beagle-test-ssh:2232)', () => {
  let conn: { context: BrowserContext; page: Page } | null = null;

  test.beforeAll(async ({ browser }) => {
    if (skipIfFixtureUnavailable()) return;
    // Port 2232 is the actual fixture port; SSH config also has Port 2232.
    // TransportConfig gives precedence to explicit port over SSH config.
    conn = await connectWorkspace(browser, 'workspace://testuser@beagle-test-ssh:2232');
  });

  test.afterAll(async () => {
    await conn?.context.close();
  });

  test.beforeEach(async () => {
    skipIfFixtureUnavailable();
    await resetAppState(conn!.page);
  });

  test('connects with explicit port and runs Get-Location', async () => {
    await runCommand(conn!.page, 'cd /home; Get-Location');
    await expect(executionOutput(conn!.page).last()).toContainText('/home', { timeout: 15_000 });
  });
});

// ── Direct IP without SSH alias ──────────────────────────────────────────────
// Tests that workspace://testuser@127.0.0.1:2232 works when the SSH config
// contains a matching Host entry with IdentityFile. On this test machine,
// ~/.ssh/config has "Host beagle-test-ssh" with HostName 127.0.0.1 and Port 2232,
// but there's no "Host 127.0.0.1" entry — so the backend must fall back to default
// identity files (~/.ssh/id_ed25519, etc.) or agent forwarding.
// This test may skip if no default keys can authenticate to the fixture.

test.describe('direct IP (workspace://testuser@127.0.0.1:2232)', () => {
  let conn: { context: BrowserContext; page: Page } | null = null;
  // directIpAuthFailed is distinct from fixture unavailability: the fixture IS up
  // but the direct-IP route requires default SSH keys which may not be configured
  // on this machine. This is a known conditional skip, not a real breakage.
  let directIpAuthFailed = false;

  test.beforeAll(async ({ browser }) => {
    if (skipIfFixtureUnavailable()) return;
    try {
      conn = await connectWorkspace(browser, 'workspace://testuser@127.0.0.1:2232');
    } catch {
      // Auth failed using default keys — this is expected on machines without a
      // matching SSH key for 127.0.0.1. Skip gracefully, do not fail.
      directIpAuthFailed = true;
    }
  });

  test.afterAll(async () => {
    await conn?.context.close();
  });

  test.beforeEach(async () => {
    skipIfFixtureUnavailable();
    if (directIpAuthFailed) {
      test.skip(true, 'Direct IP connection failed (no matching SSH keys for 127.0.0.1)');
    }
    await resetAppState(conn!.page);
  });

  test('connects via direct IP and runs Get-Location', async () => {
    await runCommand(conn!.page, 'cd /tmp; Get-Location');
    await expect(executionOutput(conn!.page).last()).toContainText('/tmp', { timeout: 15_000 });
  });
});

// ── Case-insensitive scheme ──────────────────────────────────────────────────
// TransportConfig.Parse is case-insensitive for URI schemes.

test.describe('case-insensitive scheme (WORKSPACE://testuser@beagle-test-ssh)', () => {
  let conn: { context: BrowserContext; page: Page } | null = null;

  test.beforeAll(async ({ browser }) => {
    if (skipIfFixtureUnavailable()) return;
    conn = await connectWorkspace(browser, 'WORKSPACE://testuser@beagle-test-ssh');
  });

  test.afterAll(async () => {
    await conn?.context.close();
  });

  test.beforeEach(async () => {
    skipIfFixtureUnavailable();
    await resetAppState(conn!.page);
  });

  test('connects with uppercase WORKSPACE:// scheme', async () => {
    await runCommand(conn!.page, 'Get-Location');
    await expect(conn!.page.locator('.error-message')).toHaveCount(0);
    await expect(executionOutput(conn!.page).last()).toContainText('/', { timeout: 15_000 });
  });
});

// ── PTY session over workspace (bash) ────────────────────────────────────────
// Verifies that /x bash works through the workspace session bridge.

test.describe('PTY over workspace session', () => {
  let conn: { context: BrowserContext; page: Page } | null = null;

  test.beforeAll(async ({ browser }) => {
    if (skipIfFixtureUnavailable()) return;
    conn = await connectWorkspace(browser, 'workspace://testuser@beagle-test-ssh');
  });

  test.afterAll(async () => {
    await conn?.context.close();
  });

  test.beforeEach(async () => {
    skipIfFixtureUnavailable();
    await resetAppState(conn!.page);
  });

  test('/x bash runs and echo shows output from remote host', async () => {
    const p = conn!.page;
    await textarea(p).fill('/x bash');
    await textarea(p).press('Enter');

    await expect(xtermContainer(p)).toBeVisible({ timeout: 20_000 });
    await expect(ptyHeader(p)).toBeVisible({ timeout: 10_000 });

    await focusXterm(p);
    await p.keyboard.type('echo hello-from-workspace-pty\n');
    await expectXtermText(p, 'hello-from-workspace-pty', 10_000);

    await p.keyboard.type('exit\n');
    await expect(activePty(p)).toBeHidden({ timeout: 20_000 });
    await expect(textarea(p)).toBeEnabled({ timeout: 10_000 });
  });

  test('session state persists across commands', async () => {
    const p = conn!.page;
    await runCommand(p, 'cd /tmp; Get-Location');
    await expect(executionOutput(p).last()).toContainText('/tmp', { timeout: 15_000 });

    await runCommand(p, 'Get-Location');
    await expect(executionOutput(p).last()).toContainText('/tmp', { timeout: 15_000 });
  });

  test('environment is remote Linux (not local Windows)', async () => {
    const p = conn!.page;
    await runCommand(p, '$PSVersionTable.OS');
    await expect(p.locator('.error-message')).toHaveCount(0);
    // Remote host is Linux (Docker container running Ubuntu)
    await expect(executionOutput(p).last()).toContainText(/Linux|Ubuntu/, { timeout: 15_000 });
  });
});

// ── Connection error handling ────────────────────────────────────────────────
// Tests that invalid URIs and unreachable hosts fail gracefully.

test.describe('connection error handling', () => {
  test('invalid host shows error (does not hang)', async ({ browser }) => {
    // Skip if SSH fixture isn't even up — we need a working backend
    skipIfFixtureUnavailable();

    const context = await browser.newContext();
    const page = await context.newPage();
    try {
      // Use waitForSession directly — no closeAllSessions() to avoid killing
      // the shared worker-scoped local session.
      const uri = 'workspace://testuser@192.0.2.1:22';
      // Assert the app REPORTS the failure, rather than inferring success from
      // waitForSession resolving. That resolves as soon as a usable composer exists — and a
      // restored desktop's own local session provides one immediately — so "connected" was
      // being read off a composer belonging to a different session entirely. Verified against
      // the running app: with an unreachable host the composer is present and enabled at t=0
      // while the connection is still in flight, and the failure toast lands seconds later.
      //
      // The real contract is in this test's own name: it shows an error, and it does not hang.
      // Both halves are asserted directly, and the bounded timeout is what proves "no hang".
      await page.goto(`/?auto-session=${encodeURIComponent(uri)}`);
      // `:visible` matters. The same failure exists twice in the DOM — as a toast, and as a
      // card inside the notifications panel, which is collapsed by default. Without the
      // pseudo-class, .first() picks whichever comes first in document order, and asserting
      // toBeVisible on the panel's hidden copy fails while the toast is on screen the whole
      // time. Measured: the toast appears ~7.5s after navigating to an unreachable host.
      const failure = page
        .locator('[class*="toast"]:visible, [class*="notification-card"]:visible')
        .filter({ hasText: /could not open session|connection failed|failed|unreachable|timed out/i });
      await expect(failure.first()).toBeVisible({ timeout: 25_000 });
    } finally {
      await context.close();
    }
  });

  test('invalid scheme falls back gracefully', async ({ browser }) => {
    skipIfFixtureUnavailable();

    const context = await browser.newContext();
    const page = await context.newPage();
    try {
      // Use waitForSession directly — no closeAllSessions() to avoid killing
      // the shared worker-scoped local session.
      const uri = 'ftp://testuser@beagle-test-ssh';

      // Same correction as the test above: 'connected' was inferred from waitForSession
      // resolving, which it does as soon as ANY composer is usable — and the desktop's own
      // restored local session supplies one immediately, whatever this URI does. The assertion
      // could therefore never observe the scheme being handled at all.
      //
      // What must actually happen is that an unsupported scheme is REFUSED and said out loud.
      // Falling back silently is the real hazard: `ftp://host` opening a shell on this machine
      // while the remote address stays on screen is how a command runs somewhere nobody asked
      // for. `:visible` because the same notification also exists in the collapsed panel.
      await page.goto(`/?auto-session=${encodeURIComponent(uri)}`);
      const refused = page
        .locator('[class*="toast"]:visible, [class*="notification-card"]:visible')
        .filter({ hasText: /unsupported connection scheme|could not open session/i });
      await expect(refused.first()).toBeVisible({ timeout: 20_000 });
    } finally {
      await context.close();
    }
  });
});
