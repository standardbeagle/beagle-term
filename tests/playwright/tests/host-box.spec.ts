// e2e: windows: not yet tried on Linux
import * as crypto from 'node:crypto';
import * as fs from 'node:fs';
import * as path from 'node:path';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  closeAllSessions,
  openConnectionPicker,
  textarea,
  runCommand,
  executionOutput,
  checkSshFixture,
  checkSshFixturePort,
  sshFixtureSkipReason,
  checkWorkspaceServer,
  waitForSession,
  tabs,
  statusMenu,
  removeConsoleMachines,
} from '../fixtures';

// The Connection picker's Host box: one field for a host someone knows only by name or address.
// The backend reads the text as it is typed (connections:resolve) and the box says who it logs in
// as, on which port, and through which ~/.ssh/config Host — then Enter connects to exactly that, as a
// machine of the current desktop's console (docs/features/cli.md, Decision 7): the console's target
// button names it and says when it is connected, and the next command runs there.

test.describe.configure({ mode: 'serial' });

const hostBox = (page: Page) => page.locator('[data-testid="host-box"]');
const resolved = (page: Page) => page.locator('[data-testid="host-resolved"]');
const target = (page: Page) => page.locator('.desktop-content:not(.hidden) [data-testid="console-target"]');

/** The machine `label` is the console's target and its shell is up: a connect the Host box made has landed. */
async function expectTargetConnected(page: Page, label: string): Promise<void> {
  // By its accessible name: the button's own text shortens a long label in the middle.
  await expect(target(page), `the Host box did not add ${label} to the console`).toHaveAttribute('aria-label', new RegExp(`^Runs on ${label},`), { timeout: 10_000 });
  await expect(target(page), `${label} never connected`).toHaveAttribute('data-status', 'ready', { timeout: 180_000 });
}

async function openPicker(page: Page): Promise<void> {
  await openConnectionPicker(page);
  await expect(hostBox(page)).toBeFocused();
}

/** For the PR: the popover as the user sees it (test-results/host-box/, never asserted on). */
async function shot(page: Page, name: string): Promise<void> {
  await page.locator('.picker-popover').screenshot({ path: `test-results/host-box/${name}.png` }).catch(() => {});
}

async function closePicker(page: Page): Promise<void> {
  const backdrop = page.locator('.picker-backdrop');
  if (!(await backdrop.isVisible().catch(() => false))) return;
  const box = await backdrop.boundingBox();
  if (box) await backdrop.click({ position: { x: box.width - 5, y: box.height - 5 } });
  await expect(backdrop).toHaveCount(0, { timeout: 5_000 });
}

test.describe('Host box reads what is typed', () => {
  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
  });

  test.afterEach(async ({ localPage }) => {
    await closePicker(localPage);
    await removeConsoleMachines(localPage);
  });

  test('the Host box is offered, and Enter on it empty runs the next command on this computer', async ({ localPage: page }) => {
    const before = await tabs(page).count();
    await openPicker(page);
    await hostBox(page).press('Enter');
    await expect(page.locator('.picker-popover')).toHaveCount(0, { timeout: 5_000 });
    // This computer is the console's home here: it stays the target, and no desktop or tab is made.
    await expect(target(page)).toHaveAttribute('data-status', 'ready', { timeout: 10_000 });
    await expect(target(page)).not.toHaveClass(/\bother\b/);
    await expect(tabs(page)).toHaveCount(before);
  });

  test('an address with a user and port is shown as what it will connect to', async ({ localPage: page }) => {
    await openPicker(page);
    // TEST-NET-3: never routed, and no ~/.ssh/config block points at it.
    await hostBox(page).fill('beagle@203.0.113.9:2222');
    await expect(resolved(page)).toContainText('beagle@203.0.113.9:2222', { timeout: 5_000 });
    await expect(resolved(page)).toContainText('not in ~/.ssh/config');
    await expect(resolved(page)).toHaveAttribute('data-uri', 'workspace://beagle@203.0.113.9:2222');
    await expect(page.locator('[data-testid="host-default-user"]')).toHaveCount(0);
    await shot(page, 'user-host-port');
  });

  test('an address with no user says whose name it logs in with', async ({ localPage: page }) => {
    await openPicker(page);
    await hostBox(page).fill('203.0.113.9');
    await expect(page.locator('[data-testid="host-default-user"]')).toContainText('your user name here', { timeout: 5_000 });
    await shot(page, 'default-user');
  });

  test('text that cannot be connected to says why, and Enter does nothing', async ({ localPage: page }) => {
    await openPicker(page);
    await hostBox(page).fill('host:99999');
    await expect(page.locator('[data-testid="host-error"]')).toContainText('port', { timeout: 5_000 });
    await shot(page, 'error');
    await hostBox(page).press('Enter');
    await expect(page.locator('.picker-popover')).toBeVisible();
  });

  test('Save as profile opens Manage Connections filled in, saving nothing yet', async ({ localPage: page }) => {
    await openPicker(page);
    await hostBox(page).fill('beagle@203.0.113.9:2222');
    await expect(resolved(page)).toBeVisible({ timeout: 5_000 });
    await page.locator('[data-testid="host-save"]').click();
    const editor = page.locator('[aria-label="Manage Connections"]');
    await expect(editor).toBeVisible({ timeout: 5_000 });
    await expect(editor.locator('#ce-name')).toHaveValue('203.0.113.9');
    await expect(editor.locator('#ce-hostname')).toHaveValue('203.0.113.9');
    await expect(editor.locator('#ce-port')).toHaveValue('2222');
    await expect(editor.locator('#ce-username')).toHaveValue('beagle');
    await editor.locator('.close-btn').click();
    await expect(editor).toHaveCount(0);
  });

  // A new desktop opens on its own console now (docs/features/cli.md), so it has no empty-desktop box: this skipped on
  // every run with a reason that was not true. The same box is "New session…"'s picker.
  test('the New session picker offers to connect to a typed address instead of running it', async ({ localPage: page }) => {
    await statusMenu(page, 'new');
    const input = page.locator('.autocomplete-input');
    await expect(input).toBeVisible({ timeout: 5_000 });
    await input.fill('beagle@203.0.113.9');
    await expect(page.locator('.autocomplete-item').first()).toContainText('Connect to beagle@203.0.113.9', { timeout: 5_000 });
    await input.press('Escape');
    await expect(input).toHaveCount(0, { timeout: 5_000 });
  });
});

test.describe('Host box connects to a password-only host (beagle-test-ssh-password)', () => {
  let ready = false;
  let skipWhy: string | null = null;

  test.beforeAll(async () => {
    // beagle-test-ssh-password is the fixture's port 2223, asked where the app connects from (#463).
    if (!(await checkSshFixturePort(2223))) skipWhy = sshFixtureSkipReason();
    else if (!(await checkWorkspaceServer())) skipWhy = 'workspace server not deployed in the SSH fixture (tman fixtures)';
    ready = skipWhy === null;
  });

  test('an address that a Host block points at goes through it, asks for the password, and connects', async ({ browser, localPage }) => {
    test.skip(!ready, skipWhy ?? '');
    test.setTimeout(240_000);
    await closeAllSessions();
    const context = await browser.newContext();
    const page = await context.newPage();
    try {
      // A fresh page brought up as the worker's own is: closeAllSessions left no desktop to restore.
      await waitForSession(page, '/?auto-session');
      await openPicker(page);
      // The fixture's Host block is HostName 127.0.0.1, Port 2223: typing the address and port
      // finds it, so its password-only settings apply.
      await hostBox(page).fill('testuser@127.0.0.1:2223');
      await expect(resolved(page)).toContainText('Host beagle-test-ssh-password', { timeout: 5_000 });
      await shot(page, 'via-ssh-config');
      await hostBox(page).press('Enter');

      await expect(page.locator('.auth-card')).toBeVisible({ timeout: 60_000 });
      // The credential prompt starts empty for this request (fix/credential-prompt-clears).
      await expect(page.locator('.credential-input')).toHaveValue('');
      await page.locator('.credential-input').fill('testpass');
      await page.locator('.submit-btn').click();

      // The host joined this desktop's console as its target, and the next command runs there.
      await expectTargetConnected(page, 'beagle-test-ssh-password');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
      await runCommand(page, 'Get-Location');
      await expect(executionOutput(page).last()).toContainText('/', { timeout: 15_000 });

      // Once connected it is a Recent entry, with Save offered.
      await openPicker(page);
      // Named the way a person knows it — the ~/.ssh/config alias it went through — never the URI.
      const recent = page.locator('[data-testid="recent-item"]', { hasText: 'beagle-test-ssh-password' });
      await expect(recent.first()).toBeVisible({ timeout: 10_000 });
      await expect(recent.first().locator('.picker-item-name')).toHaveText('beagle-test-ssh-password');
      await expect(recent.first().locator('[data-testid="recent-save"]')).toBeVisible();
      await shot(page, 'recent-save');
      await closePicker(page);
    } finally {
      await removeConsoleMachines(page);
      await context.close();
      // The desktop on the password host is restored, and reconnected, by every page that loads
      // after it, asking for the password again: remove it, and bring the worker page back up.
      await closeAllSessions();
      await waitForSession(localPage, '/?auto-session');
    }
  });
});

// The connection test, and a typed host's first key. `localhost` is a host typed by hand: no
// fixture Host block names it (they all say 127.0.0.1), so its first key is shown and trusted only
// on the person's say-so. Each test first forgets the fixture port's key (forgetFixtureHostKey),
// and nothing here logs in, so nothing is recorded again.
/**
 * Removes what the isolated known_hosts (tests/playwright/.ssh-test-state, never the user's) says
 * about a fixture port, so the key is new again. Tmds.Ssh matches a host by its name AND its
 * address, as OpenSSH's CheckHostIP does, so `localhost:2223` is already known once any spec has
 * connected to `127.0.0.1:2223` — correct product behaviour, and not the case this test is about.
 * Hashed lines (`|1|salt|hash`) are matched by recomputing the hash.
 */
function forgetFixtureHostKey(port: number): void {
  const file = path.resolve(__dirname, '..', '.ssh-test-state', 'known_hosts');
  if (!fs.existsSync(file)) return;
  const names = [`[127.0.0.1]:${port}`, `[localhost]:${port}`, `[::1]:${port}`];
  const names22 = port === 22 ? ['127.0.0.1', 'localhost', '::1'] : [];
  const targets = new Set([...names, ...names22]);
  const matches = (field: string) =>
    field.split(',').some((name) => {
      if (!name.startsWith('|1|')) return targets.has(name);
      const [, , salt, hash] = name.split('|');
      return [...targets].some(
        (t) => crypto.createHmac('sha1', Buffer.from(salt, 'base64')).update(t).digest('base64') === hash
      );
    });
  const lines = fs.readFileSync(file, 'utf8').split(/\r?\n/);
  const kept = lines.filter((line) => {
    const field = line.trim().split(/\s+/)[0] ?? '';
    return !field || field.startsWith('#') || field.startsWith('@') || !matches(field);
  });
  if (kept.length !== lines.length) fs.writeFileSync(file, kept.join('\n'));
}

test.describe('Connection test and a typed host’s first key', () => {
  let ready = false;

  test.beforeAll(async () => {
    ready = await checkSshFixture();
  });

  // The first test leaves a desktop on the typed host, which every later page would restore and
  // reconnect: remove it, and bring the worker page back up as its fixture did.
  test.afterAll(async ({ localPage }) => {
    await removeConsoleMachines(localPage);
    await closeAllSessions();
    await waitForSession(localPage, '/?auto-session');
  });

  const doctor = (page: Page) => page.locator('[data-testid="rail-doctor"]');
  const row = (page: Page, label: string) =>
    doctor(page).locator('.check-row', { has: page.locator('.check-stage', { hasText: label }) });

  test('a typed host whose key is new is refused before any login, and the test opens on it with Trust', async ({ localPage: page }) => {
    test.skip(!ready, sshFixtureSkipReason());
    test.setTimeout(120_000);
    await resetAppState(page);
    forgetFixtureHostKey(2232);
    await openPicker(page);
    await hostBox(page).fill('testuser@localhost:2232');
    await expect(resolved(page)).toContainText('not in ~/.ssh/config', { timeout: 5_000 });
    await hostBox(page).press('Enter');

    await expect(doctor(page)).toBeVisible({ timeout: 60_000 });
    await expect(row(page, 'Reachable')).toHaveClass(/check-ok/, { timeout: 30_000 });
    const hostKey = row(page, 'Host key');
    await expect(hostKey).toHaveClass(/check-warning/, { timeout: 30_000 });
    await expect(hostKey).toContainText('SHA256:');
    await expect(hostKey.locator('.fix-btn')).toHaveText('Trust');
    await doctor(page).screenshot({ path: 'test-results/host-box/new-host-key.png' }).catch(() => {});
    await doctor(page).locator('.close-btn').click();
  });

  test('Test checks each step, and Trust accepts the key it showed', async ({ localPage: page }) => {
    test.skip(!ready, sshFixtureSkipReason());
    test.setTimeout(120_000);
    await resetAppState(page);
    forgetFixtureHostKey(2223);
    await openPicker(page);
    await hostBox(page).fill('testuser@localhost:2223');
    await expect(resolved(page)).toBeVisible({ timeout: 5_000 });
    await page.locator('[data-testid="host-test"]').click();

    await expect(row(page, 'Reachable')).toHaveClass(/check-ok/, { timeout: 30_000 });
    const hostKey = row(page, 'Host key');
    await expect(hostKey).toHaveClass(/check-warning/, { timeout: 30_000 });
    await hostKey.locator('.fix-btn').click();

    // The test runs again: the key is now trusted, and the login is tried with what this computer
    // has (no password is asked for in a test) and says what to do.
    await expect(row(page, 'Host key')).toHaveClass(/check-ok/, { timeout: 60_000 });
    await expect(row(page, 'Host key')).toContainText('you trusted it');
    const login = row(page, 'Log in');
    await expect(login).toHaveClass(/check-error/, { timeout: 60_000 });
    await expect(login).toContainText('password');
    await expect(login).not.toContainText('Exception');
    await doctor(page).screenshot({ path: 'test-results/host-box/connection-test.png' }).catch(() => {});
    await doctor(page).locator('.close-btn').click();
  });
});

/** The GUI's request/response layer from the page, as secrets-backup.spec.ts does. */
async function rpc(page: Page, method: string, payload: Record<string, unknown> = {}): Promise<{ ok: boolean; value?: unknown; error?: string }> {
  return page.evaluate(async ({ method, payload }) => {
    const m = (await import('/src/lib/stores/rpc.ts' as string)) as {
      tryRequest(m: string, p: Record<string, unknown>, o?: { timeoutMs?: number }): Promise<
        { ok: true; value: unknown } | { ok: false; error: { message: string } }>;
    };
    const r = await m.tryRequest(method, payload, { timeoutMs: 30_000 });
    return r.ok ? { ok: true, value: r.value } : { ok: false, error: r.error.message };
  }, { method, payload });
}

/**
 * Ends the SSH connection to the password fixture, so the next connect logs in afresh rather than
 * reusing the one an earlier test (or the first half of this one) left open.
 * The backend holds it as the user's own disconnect: only opening the host from the page connects it again.
 */
async function dropPasswordHostConnection(page: Page): Promise<void> {
  await page.evaluate(async () => {
    const msgs = (await import('/src/lib/stores/messages.ts' as string)) as { send: (t: string, p: unknown) => void };
    msgs.send('connection:detach', { connectionKey: 'testuser@beagle-test-ssh-password:2223' });
  });
  await page.waitForTimeout(1_000);
}

/** The remembered-password secrets for the password fixture's login (SshLoginPasswords.SecretName). */
async function rememberedPasswords(page: Page): Promise<string[]> {
  const list = await rpc(page, 'secret:list');
  if (!list.ok) return [];
  return ((list.value as { secrets?: { name: string }[] }).secrets ?? [])
    .map((s) => s.name)
    .filter((n) => n.startsWith('SSH_PASSWORD_TESTUSER_BEAGLE_TEST_SSH_PASSWORD_2223_'));
}

test.describe('Remember this password (beagle-test-ssh-password)', () => {
  let ready = false;

  test.beforeAll(async () => {
    ready = (await checkSshFixture()) && (await checkWorkspaceServer());
  });

  test('ticked on the login prompt, the next connect logs in without asking', async ({ browser, localPage }) => {
    test.skip(!ready, sshFixtureSkipReason());
    test.setTimeout(360_000);
    const vault = await rpc(localPage, 'secret:list');
    // On the Windows boxes the backend is started from an SSH session, where DPAPI cannot unlock the vault.
    test.skip(!vault.ok, `the secrets vault is not available to this E2E daemon: ${vault.error}`);
    for (const name of await rememberedPasswords(localPage)) await rpc(localPage, 'secret:delete', { name });

    await closeAllSessions();
    await dropPasswordHostConnection(localPage);
    const first = await browser.newContext();
    const page = await first.newPage();
    try {
      await waitForSession(page, '/?auto-session');
      await openPicker(page);
      await hostBox(page).fill('testuser@127.0.0.1:2223');
      await expect(resolved(page)).toContainText('Host beagle-test-ssh-password', { timeout: 5_000 });
      await hostBox(page).press('Enter');

      await expect(page.locator('.auth-card')).toBeVisible({ timeout: 60_000 });
      // Offered, and off: remembering is the person's choice, per question.
      const remember = page.locator('[data-testid="auth-remember"]');
      await expect(remember).toBeVisible();
      await expect(remember).not.toBeChecked();
      await expect(page.locator('.credential-input')).toHaveValue('');
      await page.locator('.credential-input').fill('testpass');
      await remember.check();
      await page.locator('.auth-card').screenshot({ path: 'test-results/host-box/remember-password.png' }).catch(() => {});
      await page.locator('.submit-btn').click();
      await expectTargetConnected(page, 'beagle-test-ssh-password');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
    } finally {
      await removeConsoleMachines(page);
      await first.close();
    }

    // Saved after the login worked, as a BeagleTerm secret: listed by name, the value never shown.
    await expect.poll(() => rememberedPasswords(localPage), { timeout: 15_000 }).toHaveLength(1);
    const listed = await rpc(localPage, 'secret:list');
    expect(JSON.stringify(listed.value)).not.toContain('testpass');

    await closeAllSessions();
    await dropPasswordHostConnection(localPage);
    const second = await browser.newContext();
    const again = await second.newPage();
    try {
      await waitForSession(again, '/?auto-session');
      await openPicker(again);
      await hostBox(again).fill('testuser@127.0.0.1:2223');
      await expect(resolved(again)).toContainText('Host beagle-test-ssh-password', { timeout: 5_000 });
      await hostBox(again).press('Enter');
      await expectTargetConnected(again, 'beagle-test-ssh-password');
      await expect(again.locator('.auth-card')).toHaveCount(0);
      await expect(textarea(again)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });

      // The connection test logs in afresh, with nobody to ask: only the remembered password opens it.
      await openPicker(again);
      await hostBox(again).fill('testuser@127.0.0.1:2223');
      await expect(resolved(again)).toContainText('Host beagle-test-ssh-password', { timeout: 5_000 });
      await again.locator('[data-testid="host-test"]').click();
      const login = again.locator('[data-testid="rail-doctor"] .check-row', { has: again.locator('.check-stage', { hasText: 'Log in' }) });
      await expect(login).toHaveClass(/check-ok/, { timeout: 60_000 });
    } finally {
      await removeConsoleMachines(again);
      await second.close();
      for (const name of await rememberedPasswords(localPage)) await rpc(localPage, 'secret:delete', { name });
      await closeAllSessions();
      await waitForSession(localPage, '/?auto-session');
    }

    // Forgotten, it is asked for again. This also leaves the host as a later spec needs it: the connection outlives its
    // sessions and would be reused without a question, and a disconnected host refuses every connect until the user
    // opens it, which this does.
    await dropPasswordHostConnection(localPage);
    try {
      await openPicker(localPage);
      await hostBox(localPage).fill('testuser@127.0.0.1:2223');
      await expect(resolved(localPage)).toContainText('Host beagle-test-ssh-password', { timeout: 5_000 });
      await hostBox(localPage).press('Enter');
      await expect(localPage.locator('.auth-card')).toBeVisible({ timeout: 60_000 });
      await localPage.locator('.auth-card .cancel-btn').click();
      await expect(localPage.locator('.auth-card')).toHaveCount(0);
      await expect(target(localPage)).not.toHaveAttribute('data-status', 'connecting', { timeout: 30_000 });
    } finally {
      await removeConsoleMachines(localPage);
    }
  });
});

test.describe('Set up key login (beagle-test-ssh-multiauth, typed as localhost:2224)', () => {
  let ready = false;
  // The isolated stand-in for ~/.ssh/id_ed25519 (BEAGLETERM_SSH_LOGIN_KEY, set by the E2E backend).
  const keyDir = path.resolve(__dirname, '..', '.ssh-test-state', 'login-key');

  test.beforeAll(async () => {
    ready = await checkSshFixture();
  });

  test.afterAll(async ({ localPage }) => {
    fs.rmSync(keyDir, { recursive: true, force: true });
    await closeAllSessions();
    await waitForSession(localPage, '/?auto-session');
  });

  const doctor = (page: Page) => page.locator('[data-testid="rail-doctor"]');
  const row = (page: Page, label: string) =>
    doctor(page).locator('.check-row', { has: page.locator('.check-stage', { hasText: label }) });

  test('Create key, then Add key with the password once, and the host logs in by key', async ({ localPage: page }) => {
    test.skip(!ready, sshFixtureSkipReason());
    test.setTimeout(360_000);
    fs.rmSync(keyDir, { recursive: true, force: true });
    forgetFixtureHostKey(2224);
    await resetAppState(page);
    await openPicker(page);
    await hostBox(page).fill('testuser@localhost:2224');
    await expect(resolved(page)).toContainText('not in ~/.ssh/config', { timeout: 5_000 });
    await page.locator('[data-testid="host-test"]').click();

    const hostKey = row(page, 'Host key');
    await expect(hostKey).toHaveClass(/check-(ok|warning)/, { timeout: 30_000 });
    if ((await hostKey.getAttribute('class'))?.includes('check-warning')) await hostKey.locator('.fix-btn').click();

    // Step 1: nothing on this computer yet. The button names its write.
    const login = row(page, 'Log in');
    await expect(login).toHaveClass(/check-error/, { timeout: 60_000 });
    await expect(login.locator('.fix-suggestion')).toContainText('step 1 of 2');
    await expect(login.locator('.fix-btn')).toHaveText('Create key');
    await doctor(page).screenshot({ path: 'test-results/host-box/key-login-step1.png' }).catch(() => {});
    await login.locator('.fix-btn').click();

    await expect(page.locator('[data-testid="doctor-last-fix"]')).toContainText('Created', { timeout: 30_000 });
    expect(fs.existsSync(path.join(keyDir, 'id_ed25519'))).toBe(true);

    // Step 2: the host. It says what it appends where, and asks for the password to do it.
    await expect(row(page, 'Log in').locator('.fix-btn')).toHaveText('Add key', { timeout: 60_000 });
    await expect(row(page, 'Log in').locator('.fix-suggestion')).toContainText('authorized_keys');
    await doctor(page).screenshot({ path: 'test-results/host-box/key-login-step2.png' }).catch(() => {});
    await row(page, 'Log in').locator('.fix-btn').click();

    await expect(page.locator('.auth-card')).toBeVisible({ timeout: 60_000 });
    await expect(page.locator('.credential-input')).toHaveValue('');
    await page.locator('.credential-input').fill('testpass');
    await page.locator('.submit-btn').click();

    await expect(page.locator('[data-testid="doctor-last-fix"]')).toContainText('Key login works', { timeout: 120_000 });
    await expect(row(page, 'Log in')).toHaveClass(/check-ok/, { timeout: 60_000 });
    await doctor(page).screenshot({ path: 'test-results/host-box/key-login-done.png' }).catch(() => {});
    await doctor(page).locator('.close-btn').click();
  });
});
