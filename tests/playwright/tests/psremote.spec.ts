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
import {
  addDesktop, runCommand, tabs, checkSshFixture, isWindows, statusMenu,
  textarea, fileEditor, editorSaveBtn, editorCloseBtn,
} from '../fixtures';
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

  /**
   * The daemon that carries this tab is this computer's, so a path opened by it would be opened HERE. Each step names a
   * file, folder or repository that really is on this computer: one that got through would be shown, changed or copied.
   */
  test('files, the Git panel and uploads are refused by name, and nothing on this computer is touched', async ({ localPage: page, tempDir }) => {
    const refusal = /This tab reaches 127\.0\.0\.1 through PowerShell remoting.*nothing on this computer was used/;
    const mine = tempDir.file('mine.txt').replace(/\\/g, '/');
    fs.writeFileSync(mine, 'kept on this computer');
    const repo = tempDir.file('repo');
    execFileSync('git', ['init', '-q', repo]);
    fs.writeFileSync(path.join(repo, 'local-only.txt'), 'x');

    await addDesktop(page, uri, 120_000);

    await test.step('file tree', async () => {
      await statusMenu(page, 'filetree');
      const tree = page.locator('.desktop-content:not(.hidden) .filetree');
      await expect(tree.getByRole('alert')).toContainText(refusal, { timeout: 20_000 });
      await expect(tree.locator('.node')).toHaveCount(0);
      await statusMenu(page, 'filetree');
    });

    await test.step('editor: open and save', async () => {
      await textarea(page).fill(`/edit ${mine}`);
      await textarea(page).press('Enter');
      await expect(fileEditor(page).locator('.editor-error')).toContainText(refusal, { timeout: 20_000 });
      await expect(fileEditor(page)).not.toContainText('kept on this computer');
      await expect(editorSaveBtn(page)).toBeDisabled();
      await editorCloseBtn(page).click();
      await expect(fileEditor(page)).toHaveCount(0);

      // The editor never loaded, so its button cannot save: the request it sends is refused as well.
      const saved = await page.evaluate(async (file) => {
        const { tryRequest } = await import('/src/lib/stores/rpc.ts' as string);
        const sessionId = (window as any).__beagleDesktop?.activeSessionManagerId;
        const r = await tryRequest('file:write', { path: file, content: 'overwritten', sessionId });
        return { sessionId, ok: r.ok as boolean, message: r.ok ? '' : (r.error.message as string) };
      }, mine);
      expect(saved.sessionId, 'the remoting tab has no session manager').toBeTruthy();
      expect(saved.ok).toBe(false);
      expect(saved.message).toMatch(refusal);
      expect(fs.readFileSync(mine, 'utf8')).toBe('kept on this computer');
    });

    await test.step('Git panel', async () => {
      // As a chat's "Git panel" opens it: bound to the tab's session, on a folder.
      await page.evaluate(async (repoPath) => {
        const { widgetPanelStore } = await import('/src/lib/stores/widget-panels.svelte.ts' as string);
        const { desktopStore } = await import('/src/lib/stores/desktop.svelte.ts' as string);
        const sessionManagerId = (window as any).__beagleDesktop.activeSessionManagerId;
        widgetPanelStore.open(desktopStore.activeDesktop.id, 'gitStatus', { sessionManagerId, repoPath });
      }, repo);
      const panel = page.locator('.desktop-content:not(.hidden) .widget-panel');
      await expect(panel.locator('.error-badge')).toHaveAttribute('title', refusal, { timeout: 20_000 });
      await expect(panel).not.toContainText('local-only.txt');
      await panel.locator('.panel-btn.close').click();
      await expect(panel).toHaveCount(0);
    });

    await test.step('upload', async () => {
      const target = tempDir.file('uploaded.txt').replace(/\\/g, '/');
      await textarea(page).fill(`/upload ${mine} ${target}`);
      await textarea(page).press('Enter');
      await expect(page.locator('.desktop-content:not(.hidden)').getByText(/Upload failed: This tab reaches 127\.0\.0\.1/).first())
        .toBeVisible({ timeout: 20_000 });
      expect(fs.existsSync(target)).toBe(false);
    });

    // The tab itself still works.
    await runCommand(page, '"still-there=$($IsLinux)"');
    await expect(page.locator(`${active}.execution-block`).last()).toContainText('still-there=True', { timeout: 30_000 });
  });
});
