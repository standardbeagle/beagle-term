// e2e: windows: branches on win32
import { execSync } from 'node:child_process';
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  closeAllSessions,
  waitForSession,
  runCommand,
  resetAppState,
  textarea,
  executionOutput,
  fileEditor,
  editorHeader,
  editorCloseBtn,
  editorSaveBtn,
  claudeChat,
  chatCloseBtn,
  xtermContainer,
  activePty,
  checkDockerFixture,
  setupSshWorkspaceSession,
  focusXterm,
  cmEditor,
  cmContent,
} from '../fixtures';

/** Whether the SSH fixture's user resolves `cmd` in a login shell (what the daemon reads). */
function sshContainerHas(cmd: string): boolean {
  const docker = process.platform === 'win32' ? 'wsl docker' : 'docker';
  try {
    execSync(`${docker} exec -u testuser beagleterm-ssh-fixture bash -lc ${JSON.stringify(`command -v ${cmd}`)}`,
      { stdio: 'pipe', timeout: 30_000 });
    return true;
  } catch {
    return false;
  }
}

// All top-level describes run serially; each manages its own context/page.
test.describe.configure({ mode: 'serial' });

// ── SSH workspace slash commands ──────────────────────────────────────────────

test.describe('slash commands from workspace session (SSH + server)', () => {
  let sshContext: BrowserContext;
  let sshPage: Page;
  let sshAvailable = false;
  let workspaceServerDeployed = false;
  let workspaceConnected = false;
  let connectError: string | undefined;

  test.beforeAll(async ({ browser }) => {
    const setup = await setupSshWorkspaceSession(browser);
    sshAvailable = setup.sshAvailable;
    workspaceServerDeployed = setup.workspaceServerDeployed;
    workspaceConnected = setup.connected;
    connectError = setup.connectError;
    if (setup.connected) {
      sshContext = setup.context;
      sshPage = setup.page;
    }
  });

  test.afterAll(async () => {
    await sshContext?.close();
    // Its desktop stays with the server: the local page below would restore it, and look for claude on the SSH host.
    if (workspaceConnected) await closeAllSessions();
  });

  test.beforeEach(async () => {
    if (!sshAvailable) test.skip(true, 'SSH fixture not running');
    if (!workspaceServerDeployed) test.skip(true, 'Workspace server not deployed in SSH fixture');
    // The fixture is up and deployed, so a failed connect is the product failing: report it.
    if (!workspaceConnected) throw new Error(`workspace connect failed: ${connectError}`);
    await resetAppState(sshPage);
  });

  test('/claude opens from workspace session', async () => {
    // /claude runs the CLI on the REMOTE host. Whether that host has one is an environment
    // fact, asked before any interaction — this used to wait 20s for a chat that could never
    // start, catch the failed assertion and SKIP, so the test exercised nothing on every run.
    const hostHasClaude = sshContainerHas('claude');

    await textarea(sshPage).fill('/claude');
    await textarea(sshPage).press('Enter');
    await expect(claudeChat(sshPage)).toBeVisible({ timeout: 10_000 });

    if (hostHasClaude) {
      await expect(sshPage.locator('.input-area textarea')).toBeEnabled({ timeout: 20_000 });
    } else {
      // No CLI on the host: the panel must say so promptly, and say what to do about it.
      await expect(claudeChat(sshPage)).toContainText(
        "'claude' was not found on the host's PATH", { timeout: 10_000 });
    }

    await chatCloseBtn(sshPage).click();
    await expect(claudeChat(sshPage)).not.toBeVisible({ timeout: 5000 });
  });

  test('/edit reads remote file via workspace session bridge', async () => {
    const testContent = 'Workspace remote file for E2E';
    await runCommand(sshPage, `Set-Content -Path "/tmp/beagle-ws-read.txt" -Value "${testContent}"`);

    await textarea(sshPage).fill('/edit /tmp/beagle-ws-read.txt');
    await textarea(sshPage).press('Enter');

    await expect(fileEditor(sshPage)).toBeVisible({ timeout: 10_000 });
    await expect(editorHeader(sshPage)).toContainText('beagle-ws-read.txt');

    // Content loads via the session bridge's file.read RPC.
    await expect(cmEditor(sshPage)).toBeVisible({ timeout: 5000 });
    await expect(cmContent(sshPage)).toContainText(testContent, { timeout: 10_000 });

    await editorCloseBtn(sshPage).click();
    await expect(fileEditor(sshPage)).not.toBeVisible({ timeout: 5000 });

    // Clean up
    await runCommand(sshPage, 'Remove-Item -Force /tmp/beagle-ws-read.txt -ErrorAction SilentlyContinue');
  });

  test('/edit save writes to remote file via workspace session bridge', async () => {
    await runCommand(sshPage, 'Set-Content -Path "/tmp/beagle-ws-write.txt" -Value "Original workspace"');

    await textarea(sshPage).fill('/edit /tmp/beagle-ws-write.txt');
    await textarea(sshPage).press('Enter');
    await expect(fileEditor(sshPage)).toBeVisible({ timeout: 10_000 });

    await expect(cmEditor(sshPage)).toBeVisible({ timeout: 5000 });
    await expect(cmContent(sshPage)).toContainText('Original workspace', { timeout: 10_000 });
    await cmContent(sshPage).click();
    await sshPage.keyboard.press('Control+A');
    await sshPage.keyboard.type('Modified workspace content');

    await editorSaveBtn(sshPage).click();
    // A disabled Save no longer proves the save landed: it is also disabled while a conflict
    // banner is up (B04). The buffer reading clean, with no conflict, is what a completed save
    // looks like — and closing before that point closes over an unsaved buffer, which keeps the
    // editor open (the assertion below then fails).
    await expect(sshPage.locator('.desktop-content:not(.hidden) .file-editor .modified-indicator'),
      'the save did not complete').toHaveCount(0, { timeout: 10_000 });
    await expect(sshPage.locator('.desktop-content:not(.hidden) .file-editor .editor-conflict'),
      'the save was refused as a conflict').toHaveCount(0);

    await editorCloseBtn(sshPage).click();
    await expect(fileEditor(sshPage)).not.toBeVisible({ timeout: 5000 });

    await runCommand(sshPage, 'Get-Content /tmp/beagle-ws-write.txt');
    await expect(executionOutput(sshPage).last()).toContainText('Modified workspace content');

    // Clean up
    await runCommand(sshPage, 'Remove-Item -Force /tmp/beagle-ws-write.txt -ErrorAction SilentlyContinue');
  });

  test('/x bash opens PTY from workspace session', async () => {
    await textarea(sshPage).fill('/x bash');
    await textarea(sshPage).press('Enter');

    await expect(xtermContainer(sshPage)).toBeVisible({ timeout: 20_000 });
    // Wait for bash $ prompt before typing
    await expect(xtermContainer(sshPage)).toContainText('$', { timeout: 15_000 });

    // Focus xterm textarea directly for reliable input over SSH
    await focusXterm(sshPage);
    await sshPage.waitForTimeout(500);
    await sshPage.keyboard.type('exit');
    await sshPage.keyboard.press('Enter');

    await expect(activePty(sshPage)).toBeHidden({ timeout: 20_000 });
    await expect(textarea(sshPage)).toBeEnabled({ timeout: 10_000 });
  });

  test('a bare `bash` (no /x) opens a terminal on the remote host', async () => {
    // ps-bash shadows `bash` with a nested, non-interactive transpile; on a remote host that
    // ran in the session and failed with "bash: ps-bash executable not found".
    await textarea(sshPage).fill('bash');
    await textarea(sshPage).press('Enter');

    await expect(xtermContainer(sshPage)).toBeVisible({ timeout: 20_000 });
    await expect(xtermContainer(sshPage)).toContainText('$', { timeout: 15_000 });
    await focusXterm(sshPage);
    // A marker only the host's bash computes.
    await sshPage.keyboard.type('echo "bare-bash-$((6*7))-$(uname -s)"');
    await sshPage.keyboard.press('Enter');
    await expect(xtermContainer(sshPage)).toContainText('bare-bash-42-Linux', { timeout: 10_000 });
    await expect(sshPage.getByText('ps-bash executable not found')).toHaveCount(0);

    await sshPage.keyboard.type('exit');
    await sshPage.keyboard.press('Enter');
    await expect(activePty(sshPage)).toBeHidden({ timeout: 20_000 });
  });
});

// ── Docker slash commands ─────────────────────────────────────────────────────

test.describe('slash commands from Docker session', () => {
  let dockerContext: BrowserContext;
  let dockerPage: Page;
  let dockerAvailable = false;

  test.beforeAll(async ({ browser }) => {
    dockerAvailable = await checkDockerFixture();
    if (dockerAvailable) {
      dockerContext = await browser.newContext();
      dockerPage = await dockerContext.newPage();
      try {
        await waitForSession(dockerPage, '/?auto-session');
      } catch {
        await dockerContext.close();
        dockerContext = undefined!;
        dockerPage = undefined!;
        dockerAvailable = false;
      }
    }
  });

  test.afterAll(async () => {
    await dockerContext?.close();
  });

  test.beforeEach(async () => {
    if (!dockerAvailable) {
      test.skip(true, 'Docker fixture not running (cd tests/playwright/fixtures/docker && ./setup.sh)');
      return;
    }
    await resetAppState(dockerPage);
  });

  test('/claude opens from Docker-adjacent local session', async () => {
    // A missing fixture is the only skip; a chat that fails to start is a failure.
    test.skip(!process.env.BEAGLE_CLAUDE_PATH, 'BEAGLE_CLAUDE_PATH is not set — start the backend with the mock-claude fixture');
    await textarea(dockerPage).fill('/claude');
    await textarea(dockerPage).press('Enter');

    await expect(claudeChat(dockerPage)).toBeVisible({ timeout: 10_000 });
    await expect(dockerPage.locator('.input-area textarea')).toBeEnabled({ timeout: 20_000 });

    await chatCloseBtn(dockerPage).click();
    await expect(claudeChat(dockerPage)).not.toBeVisible({ timeout: 5000 });
  });

  test('/edit local file from Docker-adjacent session', async () => {
    await runCommand(dockerPage, 'New-Item -Path "test-docker-edit.txt" -ItemType File -Value "Docker local edit"');

    await textarea(dockerPage).fill('/edit test-docker-edit.txt');
    await textarea(dockerPage).press('Enter');

    await expect(fileEditor(dockerPage)).toBeVisible({ timeout: 10_000 });
    await expect(editorHeader(dockerPage)).toContainText('test-docker-edit.txt');
    await expect(cmEditor(dockerPage)).toBeVisible({ timeout: 5000 });
    await expect(cmContent(dockerPage)).toContainText('Docker local edit', { timeout: 10_000 });

    await editorCloseBtn(dockerPage).click();
    await expect(fileEditor(dockerPage)).not.toBeVisible({ timeout: 5000 });

    // Clean up
    await runCommand(dockerPage, 'Remove-Item -Force test-docker-edit.txt -ErrorAction SilentlyContinue');
  });
});
