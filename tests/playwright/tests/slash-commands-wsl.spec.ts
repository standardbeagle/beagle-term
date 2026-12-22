// e2e: windows: drives WSL
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  waitForSession,
  resetAppState,
  closeAllSessions,
  runCommand,
  textarea,
  executionOutput,
  fileEditor,
  editorHeader,
  editorCloseBtn,
  editorSaveBtn,
  claudeChat,
  chatHeader,
  chatMessages,
  chatCloseBtn,
  xtermContainer,
  activePty,
  getDefaultWslDistro,
  checkWslFixture,
  checkWslClaudeCli,
  focusXterm,
  readXtermContent,
  cmEditor,
  cmContent,
  isWindows,
  activeTab,
} from '../fixtures';

/**
 * Runs a clean-up command and waits for its own block to succeed, so the file is gone before the
 * next test (was a 500ms sleep that confirmed nothing).
 */
async function runCleanup(p: Page, command: string): Promise<void> {
  await textarea(p).fill(command);
  await textarea(p).press('Enter');
  const block = p.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last();
  await expect(block).toContainText('Remove-Item', { timeout: 30_000 });
  await expect(block.locator('.badge.success')).toBeVisible({ timeout: 30_000 });
}

// All top-level describes run serially; each manages its own context/page.
test.describe.configure({ mode: 'serial' });

// ── WSL slash commands ────────────────────────────────────────────────────────

test.describe('slash commands from WSL session', () => {
  let wslContext: BrowserContext;
  let wslPage: Page;
  let distro: string | null = null;
  let wslAvailable = false;

  test.beforeAll(async ({ browser }) => {
    if (!isWindows) return;
    wslAvailable = await checkWslFixture();
    if (wslAvailable) distro = await getDefaultWslDistro();
    if (!wslAvailable || !distro) return;

    // A fresh page restores every desktop the E2E daemons still hold, and resetAppState keeps the
    // FIRST tab. With an earlier spec's local desktop left behind ("Second", from
    // sidebar-interactions), that was the one kept: the WSL desktop was closed as an extra, the
    // re-navigation below brought back the same layout, and /claude ran on the local shell.
    // Start from none, so this page's only desktop is the WSL one it connects.
    await closeAllSessions();
    wslContext = await browser.newContext();
    wslPage = await wslContext.newPage();
    try {
      await waitForSession(wslPage, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
    } catch {
      await wslContext.close();
      wslContext = undefined!;
      wslPage = undefined!;
      wslAvailable = false;
    }
  });

  test.afterAll(async () => {
    await wslContext?.close();
  });

  test.beforeEach(async () => {
    if (!isWindows || !wslAvailable || !distro) {
      test.skip(true, 'WSL not available or no distros with pwsh installed');
      return;
    }
    await resetAppState(wslPage);
    // resetAppState keeps the FIRST tab and closes the rest. Desktops belong to their hosts and
    // every window lists them all, so when the worker's local page has a Desktop 1 on this
    // computer, that is the first tab here too and the WSL desktop is the one closed — and the
    // test then ran /claude on the local shell ("Closed \"Desktop 2\"", a local status bar).
    // A tab with no connection badge is local: bring the WSL desktop back the way it came.
    if ((await activeTab(wslPage).locator('.connection-badge').count()) === 0) {
      await waitForSession(wslPage, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
    }
  });

  // The Claude mock cannot reach a WSL-hosted session server (see checkWslClaudeCli), so
  // these two need the real CLI installed in the distro. That absence is a fixture gap and
  // may skip; anything after it is asserted.
  let wslClaude = false;
  test.beforeAll(async () => {
    if (isWindows) wslClaude = await checkWslClaudeCli();
  });

  // These two assert rather than skip on failure. The previous shape wrapped every
  // assertion in .catch(() => false) and fed it to test.skip(), so the exact production
  // bug they exist to catch — the panel opening and then sitting on "Starting..." because
  // the CLI was spawned without its stream-json flags — reported as a pass. test.skip
  // belongs on missing fixtures (handled in beforeEach), never on a failed assertion.

  test('/claude opens and becomes interactive (WSL cwd regression)', async () => {
    test.setTimeout(90_000);
    test.skip(!wslClaude, 'no claude CLI inside the WSL distro (mock cannot cross the boundary)');

    await textarea(wslPage).fill('/claude');
    await textarea(wslPage).press('Enter');

    await expect(
      claudeChat(wslPage),
      'Claude panel did not open from a WSL session'
    ).toBeVisible({ timeout: 10_000 });

    // The status starts at "Starting..." and only leaves it when the CLI emits its
    // system/init line. Assert on the status directly so a hang is reported as a hang
    // rather than as a generically disabled textarea.
    await expect(
      chatHeader(wslPage),
      'Claude never left "Starting..." — the CLI emitted no system/init line'
    ).not.toContainText('Starting...', { timeout: 60_000 });

    await expect(
      wslPage.locator('.input-area textarea'),
      'Claude chat input never became enabled in WSL'
    ).toBeEnabled({ timeout: 10_000 });

    await chatCloseBtn(wslPage).click();
    await expect(claudeChat(wslPage)).not.toBeVisible({ timeout: 5000 });
  });

  test('/claude multi-turn from WSL session', async () => {
    test.setTimeout(90_000);
    test.skip(!wslClaude, 'no claude CLI inside the WSL distro (mock cannot cross the boundary)');

    await textarea(wslPage).fill('/claude Hello from WSL');
    await textarea(wslPage).press('Enter');

    await expect(
      claudeChat(wslPage),
      'Claude panel did not open from a WSL session'
    ).toBeVisible({ timeout: 10_000 });

    await expect(
      wslPage.locator('.input-area textarea'),
      'Claude chat input never became enabled in WSL'
    ).toBeEnabled({ timeout: 60_000 });

    // The initial prompt must actually reach the CLI, not just appear in the transcript.
    await expect(
      chatMessages(wslPage),
      'no reply to the /claude initial prompt — it was rendered but never sent to the CLI'
    ).toContainText(/Echo|Hello|WSL/i, { timeout: 30_000 });

    // Send follow-up
    const chatTextarea = wslPage.locator('.input-area textarea');
    await chatTextarea.fill('Follow up message');
    await chatTextarea.press('Enter');
    await expect(
      chatMessages(wslPage),
      'no reply to the follow-up message'
    ).toContainText(/Echo|Follow/i, { timeout: 30_000 });

    await chatCloseBtn(wslPage).click();
    await expect(claudeChat(wslPage)).not.toBeVisible({ timeout: 5000 });
  });

  test('/edit with WSL absolute path translates to UNC path (WSL /edit regression)', async () => {
    await textarea(wslPage).fill('/edit /tmp/beagle-e2e-test.txt');
    await textarea(wslPage).press('Enter');

    await expect(fileEditor(wslPage)).toBeVisible({ timeout: 10_000 });
    await expect(editorHeader(wslPage)).toContainText('beagle-e2e-test.txt');
    await expect(cmEditor(wslPage)).toBeVisible({ timeout: 5000 });

    await editorCloseBtn(wslPage).click();
    await expect(fileEditor(wslPage)).not.toBeVisible({ timeout: 5000 });
  });

  test('/edit reads remote file content via session bridge', async () => {
    // Create a file on the remote host, then open in editor — content should load
    const testContent = 'Remote WSL file content for E2E';
    // Wait for the block's own success badge. Neither the enabled textarea (it stays enabled while a
    // command runs) nor runCommand's idle placeholder proves the write happened: a submitted command
    // reads as idle until the daemon STARTS it, so on a cold session (first spec after a backend
    // restart in the full run) /edit opened the file before Set-Content had run and showed it empty.
    // The read is a daemon file op, not a pipeline queued behind the command.
    await runCommand(wslPage, `Set-Content -Path "/tmp/beagle-e2e-read.txt" -Value "${testContent}"`);
    await expect(wslPage.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last().locator('.badge.success'))
      .toBeVisible({ timeout: 30_000 });

    await textarea(wslPage).fill('/edit /tmp/beagle-e2e-read.txt');
    await textarea(wslPage).press('Enter');

    await expect(fileEditor(wslPage)).toBeVisible({ timeout: 10_000 });
    await expect(cmEditor(wslPage)).toBeVisible({ timeout: 5000 });
    await expect(cmContent(wslPage)).toContainText(testContent, { timeout: 10_000 });

    await editorCloseBtn(wslPage).click();
    await expect(fileEditor(wslPage)).not.toBeVisible({ timeout: 5000 });

    // Clean up
    await runCleanup(wslPage, 'Remove-Item -Force /tmp/beagle-e2e-read.txt -ErrorAction SilentlyContinue');
  });

  test('/edit save writes to remote file via session bridge', async () => {
    // Create a file, open in editor, modify, save, verify via PowerShell
    await runCommand(wslPage, 'Set-Content -Path "/tmp/beagle-e2e-write.txt" -Value "Original remote"');

    await textarea(wslPage).fill('/edit /tmp/beagle-e2e-write.txt');
    await textarea(wslPage).press('Enter');
    await expect(fileEditor(wslPage)).toBeVisible({ timeout: 10_000 });
    await expect(cmEditor(wslPage)).toBeVisible({ timeout: 5000 });

    await cmContent(wslPage).click();
    await wslPage.keyboard.press('Control+A');
    await wslPage.keyboard.type('Modified remote content');

    await editorSaveBtn(wslPage).click();
    // A disabled Save no longer proves the save landed: it is also disabled while a conflict
    // banner is up (B04). The buffer reading clean, with no conflict, is what a completed save
    // looks like — and closing before that point closes over an unsaved buffer.
    await expect(wslPage.locator('.desktop-content:not(.hidden) .file-editor .modified-indicator'),
      'the save did not complete').toHaveCount(0, { timeout: 10_000 });
    await expect(wslPage.locator('.desktop-content:not(.hidden) .file-editor .editor-conflict'),
      'the save was refused as a conflict').toHaveCount(0);

    await editorCloseBtn(wslPage).click();
    await expect(fileEditor(wslPage)).not.toBeVisible({ timeout: 5000 });

    // Verify the file was actually written on the remote host
    await textarea(wslPage).fill('Get-Content /tmp/beagle-e2e-write.txt');
    await textarea(wslPage).press('Enter');
    await expect(textarea(wslPage)).toBeEnabled({ timeout: 15_000 });
    await expect(executionOutput(wslPage).last()).toContainText('Modified remote content');

    // Clean up
    await runCleanup(wslPage, 'Remove-Item -Force /tmp/beagle-e2e-write.txt -ErrorAction SilentlyContinue');
  });

  test('/x bash opens PTY from WSL session', async () => {
    test.setTimeout(60_000);
    await textarea(wslPage).fill('/x bash');
    await textarea(wslPage).press('Enter');

    await expect(xtermContainer(wslPage)).toBeVisible({ timeout: 20_000 });

    // bash has drawn its prompt (was a 1.5s sleep). The prompt's text is the distro's own, so this
    // waits for any output rather than for a particular character.
    await expect.poll(() => readXtermContent(wslPage), { timeout: 20_000, message: 'bash drew nothing' })
      .not.toBe('');
    await focusXterm(wslPage);
    // A computed marker: only bash, not the echo of the typed line, can print 42 (was a 500ms
    // sleep, after which nothing was checked).
    await wslPage.keyboard.type('echo "hello-from-wsl-pty-$((40+2))"');
    await wslPage.keyboard.press('Enter');
    await expect(xtermContainer(wslPage)).toContainText('hello-from-wsl-pty-42', { timeout: 10_000 });

    await wslPage.keyboard.type('exit');
    await wslPage.keyboard.press('Enter');

    await expect(activePty(wslPage)).toBeHidden({ timeout: 30_000 });
    await expect(textarea(wslPage)).toBeEnabled({ timeout: 10_000 });
  });
});
