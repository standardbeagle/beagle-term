// e2e: windows: local shell or ConPTY terminal
/**
 * PowerShell remoting (psremote://) — a remote runspace the LOCAL daemon owns, whose output
 * arrives as deserialized objects and is drawn by the same widgets as a local session.
 *
 * Runs over the SSH transport (`transport=ssh`) against the Docker SSH fixture (port 2232), whose
 * sshd serves the `powershell` subsystem: a WinRM endpoint is not something the E2E boxes have,
 * and the WinRM transport is covered on a throwaway runner by the `wsman-remoting` CI job
 * (PsRemoteWsmanIntegrationTests). The connect uses the system ssh client with a COPY of the
 * fixture key under tests/playwright/.ssh-test-state/ (ssh refuses a key others can read) and the
 * isolated known_hosts the backend already points BEAGLETERM_SSH_KNOWN_HOSTS at — no user or
 * system SSH file is read or written.
 *
 * Skips, visibly, when the fixture is not up.
 */
import { test, expect } from '../fixtures/shared';
import { addDesktop, runCommand, tabs, checkSshFixture, isWindows } from '../fixtures';
import type { Page } from '@playwright/test';
import * as fs from 'fs';
import * as path from 'path';
import { execFileSync } from 'child_process';

test.describe.configure({ mode: 'serial' });

const active = '.desktop-content:not(.hidden) .exec-slot:not(.parked) ';
const STATE_DIR = path.resolve(__dirname, '..', '.ssh-test-state');
const FIXTURE_KEY = path.resolve(__dirname, '..', 'fixtures', 'ssh', 'test_key');

/** A private copy of the fixture key that the system ssh client will accept. */
function privateKeyCopy(): string {
  fs.mkdirSync(STATE_DIR, { recursive: true });
  // One per process: the copy is made read-only for its owner, so a later run cannot overwrite it.
  const key = path.join(STATE_DIR, `psremote_test_key_${process.pid}`);
  fs.copyFileSync(FIXTURE_KEY, key);
  if (isWindows) {
    // Windows OpenSSH checks the ACL, not the mode: only the current user may read it.
    execFileSync('icacls', [key, '/inheritance:r', '/grant:r', `${process.env.USERNAME}:R`], { stdio: 'ignore' });
  } else {
    fs.chmodSync(key, 0o600);
  }
  return key;
}

async function switchTo(page: Page, index: number): Promise<void> {
  await tabs(page).nth(index).click();
  await expect(tabs(page).nth(index)).toHaveClass(/active/);
}

test.describe('psremote:// — PowerShell remoting session', () => {
  let available = false;
  let uri = '';

  test.beforeAll(async () => {
    available = await checkSshFixture();
    if (available) {
      const key = privateKeyCopy();
      uri = `psremote://testuser@127.0.0.1:2232?transport=ssh&keyfile=${encodeURIComponent(key)}`;
    }
  });

  test.afterAll(() => {
    const key = path.join(STATE_DIR, `psremote_test_key_${process.pid}`);
    if (!fs.existsSync(key)) return;
    try {
      if (isWindows) execFileSync('icacls', [key, '/grant:r', `${process.env.USERNAME}:F`], { stdio: 'ignore' });
      fs.rmSync(key, { force: true });
    } catch {
      /* a leftover key copy in the gitignored test state is harmless */
    }
  });

  test.beforeEach(async () => {
    test.skip(!available, 'SSH Docker fixture not up — run tests/playwright/fixtures/ssh/setup.sh');
  });

  test('Get-Process on the remote host renders a table widget, on its own desktop only', async ({ localPage: page }) => {
    const before = await tabs(page).count();
    await addDesktop(page, uri, 120_000);
    const remoteIndex = before;

    // It ran THERE: a Linux container, whatever the machine running the test is.
    await runCommand(page, '"remote-os=$($IsLinux)"');
    await expect(page.locator(`${active}.execution-block`).last()).toContainText('remote-os=True', { timeout: 30_000 });

    // Objects, not text: the rich table widget draws them.
    await runCommand(page, 'Get-Process | Select-Object -First 3');
    const block = page.locator(`${active}.execution-block`).last();
    await expect(block.locator('.object-table-wrapper')).toBeVisible({ timeout: 30_000 });
    await expect(block.locator('.object-table-wrapper')).toContainText(/ProcessName|Name/);

    // A program that needs a terminal is refused with the reason, not hung on.
    await runCommand(page, 'vim notes.txt');
    await expect(page.locator(`${active}.execution-block`).last()).toContainText('needs a terminal', { timeout: 30_000 });

    // Isolation: the remote output is on the remote desktop and nowhere else.
    if (remoteIndex > 0) {
      await switchTo(page, 0);
      await expect(page.locator(`${active}.execution-block`, { hasText: 'remote-os=True' })).toHaveCount(0);
      await switchTo(page, remoteIndex);
      await expect(page.locator(`${active}.execution-block`, { hasText: 'remote-os=True' })).toHaveCount(1);
    }
  });
});
