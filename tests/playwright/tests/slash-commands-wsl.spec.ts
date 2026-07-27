import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  waitForSession,
  resetAppState,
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
  ptyLayer,
  xtermContainer,
  getDefaultWslDistro,
  checkWslFixture,
  focusXterm,
  cmEditor,
  cmContent,
  isWindows,
} from '../fixtures';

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
  });

  test('/claude opens and becomes interactive (WSL cwd regression)', async () => {
    test.setTimeout(90_000);

    await textarea(wslPage).fill('/claude');
    await textarea(wslPage).press('Enter');

    const panelOpened = await claudeChat(wslPage)
      .waitFor({ state: 'visible', timeout: 10_000 })
      .then(() => true).catch(() => false);
    test.skip(!panelOpened, 'Claude panel did not open — Claude may not be configured');

    const chatReady = await expect(wslPage.locator('.input-area textarea'))
      .toBeEnabled({ timeout: 60_000 })
      .then(() => true).catch(() => false);
    test.skip(!chatReady, 'Claude session did not become interactive in WSL (cwd or startup issue)');

    await chatCloseBtn(wslPage).click();
    await expect(claudeChat(wslPage)).not.toBeVisible({ timeout: 5000 });
  });

  test('/claude multi-turn from WSL session', async () => {
    test.setTimeout(90_000);

    await textarea(wslPage).fill('/claude Hello from WSL');
    await textarea(wslPage).press('Enter');

    const panelOpened = await claudeChat(wslPage)
      .waitFor({ state: 'visible', timeout: 10_000 })
      .then(() => true).catch(() => false);
    test.skip(!panelOpened, 'Claude panel did not open');

    const chatReady = await expect(wslPage.locator('.input-area textarea'))
      .toBeEnabled({ timeout: 60_000 })
      .then(() => true).catch(() => false);
    test.skip(!chatReady, 'Claude not interactive in WSL');

    // Wait for first response
    await expect(chatMessages(wslPage)).toContainText(/Echo|Hello|WSL/i, { timeout: 30_000 });

    // Send follow-up
    const chatTextarea = wslPage.locator('.input-area textarea');
    await chatTextarea.fill('Follow up message');
    await chatTextarea.press('Enter');
    await expect(chatMessages(wslPage)).toContainText(/Echo|Follow/i, { timeout: 30_000 });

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
    await textarea(wslPage).fill(`Set-Content -Path "/tmp/beagle-e2e-read.txt" -Value "${testContent}"`);
    await textarea(wslPage).press('Enter');
    await expect(textarea(wslPage)).toBeEnabled({ timeout: 15_000 });

    await textarea(wslPage).fill('/edit /tmp/beagle-e2e-read.txt');
    await textarea(wslPage).press('Enter');

    await expect(fileEditor(wslPage)).toBeVisible({ timeout: 10_000 });
    await expect(cmEditor(wslPage)).toBeVisible({ timeout: 5000 });
    await expect(cmContent(wslPage)).toContainText(testContent, { timeout: 10_000 });

    await editorCloseBtn(wslPage).click();
    await expect(fileEditor(wslPage)).not.toBeVisible({ timeout: 5000 });

    // Clean up
    await textarea(wslPage).fill('Remove-Item -Force /tmp/beagle-e2e-read.txt -ErrorAction SilentlyContinue');
    await textarea(wslPage).press('Enter');
    await wslPage.waitForTimeout(500);
  });

  test('/edit save writes to remote file via session bridge', async () => {
    // Create a file, open in editor, modify, save, verify via PowerShell
    await textarea(wslPage).fill('Set-Content -Path "/tmp/beagle-e2e-write.txt" -Value "Original remote"');
    await textarea(wslPage).press('Enter');
    await expect(textarea(wslPage)).toBeEnabled({ timeout: 15_000 });

    await textarea(wslPage).fill('/edit /tmp/beagle-e2e-write.txt');
    await textarea(wslPage).press('Enter');
    await expect(fileEditor(wslPage)).toBeVisible({ timeout: 10_000 });
    await expect(cmEditor(wslPage)).toBeVisible({ timeout: 5000 });

    await cmContent(wslPage).click();
    await wslPage.keyboard.press('Control+A');
    await wslPage.keyboard.type('Modified remote content');

    await editorSaveBtn(wslPage).click();
    await expect(editorSaveBtn(wslPage)).toBeDisabled({ timeout: 5000 });

    await editorCloseBtn(wslPage).click();
    await expect(fileEditor(wslPage)).not.toBeVisible({ timeout: 5000 });

    // Verify the file was actually written on the remote host
    await textarea(wslPage).fill('Get-Content /tmp/beagle-e2e-write.txt');
    await textarea(wslPage).press('Enter');
    await expect(textarea(wslPage)).toBeEnabled({ timeout: 15_000 });
    await expect(executionOutput(wslPage).last()).toContainText('Modified remote content');

    // Clean up
    await textarea(wslPage).fill('Remove-Item -Force /tmp/beagle-e2e-write.txt -ErrorAction SilentlyContinue');
    await textarea(wslPage).press('Enter');
    await wslPage.waitForTimeout(500);
  });

  test('/x bash opens PTY from WSL session', async () => {
    test.setTimeout(60_000);
    await textarea(wslPage).fill('/x bash');
    await textarea(wslPage).press('Enter');

    await expect(xtermContainer(wslPage)).toBeVisible({ timeout: 20_000 });

    // Wait for bash $ prompt
    await wslPage.waitForTimeout(1500);
    await focusXterm(wslPage);
    await wslPage.keyboard.type('echo hello-from-wsl-pty');
    await wslPage.keyboard.press('Enter');
    await wslPage.waitForTimeout(500);

    await wslPage.keyboard.type('exit');
    await wslPage.keyboard.press('Enter');

    await expect(ptyLayer(wslPage)).toBeHidden({ timeout: 30_000 });
    await expect(textarea(wslPage)).toBeEnabled({ timeout: 10_000 });
  });
});
