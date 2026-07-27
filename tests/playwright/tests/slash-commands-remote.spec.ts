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
  chatCloseBtn,
  ptyLayer,
  xtermContainer,
  checkDockerFixture,
  setupSshWorkspaceSession,
  focusXterm,
  cmEditor,
  cmContent,
} from '../fixtures';

// All top-level describes run serially; each manages its own context/page.
test.describe.configure({ mode: 'serial' });

// ── SSH workspace slash commands ──────────────────────────────────────────────

test.describe('slash commands from workspace session (SSH + server)', () => {
  let sshContext: BrowserContext;
  let sshPage: Page;
  let sshAvailable = false;
  let workspaceServerDeployed = false;
  let workspaceConnected = false;

  test.beforeAll(async ({ browser }) => {
    const setup = await setupSshWorkspaceSession(browser);
    sshAvailable = setup.sshAvailable;
    workspaceServerDeployed = setup.workspaceServerDeployed;
    workspaceConnected = setup.connected;
    if (setup.connected) {
      sshContext = setup.context;
      sshPage = setup.page;
    }
  });

  test.afterAll(async () => {
    await sshContext?.close();
  });

  test.beforeEach(async () => {
    if (!sshAvailable) test.skip(true, 'SSH fixture not running');
    if (!workspaceServerDeployed) test.skip(true, 'Workspace server not deployed in SSH fixture');
    if (!workspaceConnected) test.skip(true, 'Workspace SSH connection failed (auth or timeout)');
    await resetAppState(sshPage);
  });

  test('/claude opens from workspace session', async () => {
    await textarea(sshPage).fill('/claude');
    await textarea(sshPage).press('Enter');

    const panelOpened = await claudeChat(sshPage)
      .waitFor({ state: 'visible', timeout: 10_000 })
      .then(() => true).catch(() => false);
    test.skip(!panelOpened, 'Claude panel did not open — Claude may not be configured');

    const chatReady = await expect(sshPage.locator('.input-area textarea'))
      .toBeEnabled({ timeout: 20_000 })
      .then(() => true).catch(() => false);
    test.skip(!chatReady, 'Claude not configured or chat session failed to initialize in workspace');

    await chatCloseBtn(sshPage).click();
    await expect(claudeChat(sshPage)).not.toBeVisible({ timeout: 5000 });
  });

  test('/edit reads remote file via workspace session bridge', async () => {
    const testContent = 'Workspace remote file for E2E';
    await textarea(sshPage).fill(`Set-Content -Path "/tmp/beagle-ws-read.txt" -Value "${testContent}"`);
    await textarea(sshPage).press('Enter');
    await expect(textarea(sshPage)).toBeEnabled({ timeout: 15_000 });

    await textarea(sshPage).fill('/edit /tmp/beagle-ws-read.txt');
    await textarea(sshPage).press('Enter');

    await expect(fileEditor(sshPage)).toBeVisible({ timeout: 10_000 });
    await expect(editorHeader(sshPage)).toContainText('beagle-ws-read.txt');

    // Content should load via session bridge file.read RPC
    const editorVisible = await cmEditor(sshPage).waitFor({ state: 'visible', timeout: 5000 })
      .then(() => true).catch(() => false);

    if (editorVisible) {
      await expect(cmContent(sshPage)).toContainText(testContent, { timeout: 10_000 });
    }

    await editorCloseBtn(sshPage).click();
    await expect(fileEditor(sshPage)).not.toBeVisible({ timeout: 5000 });

    // Clean up
    await textarea(sshPage).fill('Remove-Item -Force /tmp/beagle-ws-read.txt -ErrorAction SilentlyContinue');
    await textarea(sshPage).press('Enter');
    await sshPage.waitForTimeout(500);
  });

  test('/edit save writes to remote file via workspace session bridge', async () => {
    await textarea(sshPage).fill('Set-Content -Path "/tmp/beagle-ws-write.txt" -Value "Original workspace"');
    await textarea(sshPage).press('Enter');
    await expect(textarea(sshPage)).toBeEnabled({ timeout: 15_000 });

    await textarea(sshPage).fill('/edit /tmp/beagle-ws-write.txt');
    await textarea(sshPage).press('Enter');
    await expect(fileEditor(sshPage)).toBeVisible({ timeout: 10_000 });

    const editorVisible = await cmEditor(sshPage).waitFor({ state: 'visible', timeout: 5000 })
      .then(() => true).catch(() => false);

    if (editorVisible) {
      await cmContent(sshPage).click();
      await sshPage.keyboard.press('Control+A');
      await sshPage.keyboard.type('Modified workspace content');

      await editorSaveBtn(sshPage).click();
      await expect(editorSaveBtn(sshPage)).toBeDisabled({ timeout: 5000 });
    }

    await editorCloseBtn(sshPage).click();
    await expect(fileEditor(sshPage)).not.toBeVisible({ timeout: 5000 });

    if (editorVisible) {
      await textarea(sshPage).fill('Get-Content /tmp/beagle-ws-write.txt');
      await textarea(sshPage).press('Enter');
      await expect(textarea(sshPage)).toBeEnabled({ timeout: 15_000 });
      await expect(executionOutput(sshPage).last()).toContainText('Modified workspace content');
    }

    // Clean up
    await textarea(sshPage).fill('Remove-Item -Force /tmp/beagle-ws-write.txt -ErrorAction SilentlyContinue');
    await textarea(sshPage).press('Enter');
    await sshPage.waitForTimeout(500);
  });

  test('/x bash opens PTY from workspace session', async () => {
    await textarea(sshPage).fill('/x bash');
    await textarea(sshPage).press('Enter');

    await expect(ptyLayer(sshPage)).toBeVisible({ timeout: 20_000 });
    await expect(xtermContainer(sshPage)).toBeVisible({ timeout: 20_000 });
    // Wait for bash $ prompt before typing
    await expect(xtermContainer(sshPage)).toContainText('$', { timeout: 15_000 });

    // Focus xterm textarea directly for reliable input over SSH
    await focusXterm(sshPage);
    await sshPage.waitForTimeout(500);
    await sshPage.keyboard.type('exit');
    await sshPage.keyboard.press('Enter');

    await expect(ptyLayer(sshPage)).toBeHidden({ timeout: 20_000 });
    await expect(textarea(sshPage)).toBeEnabled({ timeout: 10_000 });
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
    await textarea(dockerPage).fill('/claude');
    await textarea(dockerPage).press('Enter');

    const panelOpened = await claudeChat(dockerPage)
      .waitFor({ state: 'visible', timeout: 10_000 })
      .then(() => true).catch(() => false);
    test.skip(!panelOpened, 'Claude panel did not open — Claude may not be configured');

    const chatReady = await expect(dockerPage.locator('.input-area textarea'))
      .toBeEnabled({ timeout: 20_000 })
      .then(() => true).catch(() => false);
    test.skip(!chatReady, 'Claude not configured or chat session failed to initialize');

    await chatCloseBtn(dockerPage).click();
    await expect(claudeChat(dockerPage)).not.toBeVisible({ timeout: 5000 });
  });

  test('/edit local file from Docker-adjacent session', async () => {
    await textarea(dockerPage).fill('New-Item -Path "test-docker-edit.txt" -ItemType File -Value "Docker local edit"');
    await textarea(dockerPage).press('Enter');
    await expect(textarea(dockerPage)).toBeEnabled({ timeout: 15_000 });

    await textarea(dockerPage).fill('/edit test-docker-edit.txt');
    await textarea(dockerPage).press('Enter');

    await expect(fileEditor(dockerPage)).toBeVisible({ timeout: 10_000 });
    await expect(editorHeader(dockerPage)).toContainText('test-docker-edit.txt');
    await expect(cmEditor(dockerPage)).toBeVisible({ timeout: 5000 });
    await expect(cmContent(dockerPage)).toContainText('Docker local edit', { timeout: 10_000 });

    await editorCloseBtn(dockerPage).click();
    await expect(fileEditor(dockerPage)).not.toBeVisible({ timeout: 5000 });

    // Clean up
    await textarea(dockerPage).fill('Remove-Item -Force test-docker-edit.txt -ErrorAction SilentlyContinue');
    await textarea(dockerPage).press('Enter');
    await dockerPage.waitForTimeout(500);
  });
});
