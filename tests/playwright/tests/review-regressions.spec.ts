import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import { randomUUID, createHash } from 'node:crypto';
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import {
  answerShutdown,
  addDesktop, checkSshFixture, cmContent, desktopSidebar, editorCloseBtn,
  editorSaveBtn, executionOutput, fileEditor, resetAppState, runCommand, tabs,
  textarea, xtermContainer, statusMenu} from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const SSH_URI = 'workspace://testuser@beagle-test-ssh';
const psQuote = (value: string) => `'${value.replace(/'/g, "''")}'`;
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');

test.describe.configure({ mode: 'default' });
test.setTimeout(240_000);

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

for (const host of ['local', 'SSH'] as const) {
  test(`${host}: Shut down a detached desktop stops its long-running child`, async ({ localPage: page }) => {
    if (host === 'SSH') test.skip(!await checkSshFixture(), 'SSH fixture beagle-test-ssh (port 2232) unavailable');
    const uri = host === 'SSH' ? SSH_URI : 'local';
    const token = randomUUID();
    // Keep a second desktop on the child's host for independent OS-process verification.
    await addDesktop(page, uri, 180_000);
    const observerIndex = await tabs(page).count() - 1;
    await runCommand(page, `$reviewRoot = Join-Path ([IO.Path]::GetTempPath()) 'beagle-review-${token}'; New-Item -ItemType Directory -Path $reviewRoot -ErrorAction Stop | Out-Null; Write-Output $reviewRoot`);
    const root = (await executionOutput(page).last().innerText()).trim();
    expect(root).toMatch(/beagle-review-/);
    const pidPath = `${root}/child.pid`;
    await addDesktop(page, uri, 180_000);
    const childTab = tabs(page).last();
    const childName = (await childTab.locator('.tab-name').innerText()).trim();
    const script = `[IO.File]::WriteAllText(${psQuote(pidPath)}, [string]$PID); Write-Output 'child-ready-${token}'; Start-Sleep -Seconds 600`;
    const encoded = Buffer.from(script, 'utf16le').toString('base64');
    try {
      await textarea(page).fill(`/x pwsh -NoLogo -NoProfile -EncodedCommand ${encoded}`);
      await textarea(page).press('Enter');
      await expect(xtermContainer(page).last()).toContainText(`child-ready-${token}`, { timeout: 30_000 });
      await tabs(page).nth(observerIndex).click();
      await runCommand(page, `$reviewChildPid = [int][IO.File]::ReadAllText(${psQuote(pidPath)}); Write-Output ('child-alive=' + [bool](Get-Process -Id $reviewChildPid -ErrorAction SilentlyContinue))`);
      await expect(executionOutput(page).last()).toContainText('child-alive=True');
      await expect(page.locator('.desktop-content:not(.hidden)')).not.toContainText(`child-ready-${token}`);
      await childTab.click();
      await expect(xtermContainer(page).last()).toContainText(`child-ready-${token}`);
      await tabs(page).nth(observerIndex).click();

      await childTab.hover();
      await childTab.locator('.tab-close').click({ force: true });
      // A desktop another host owns is listed under that host; this computer's are under "Closed here".
      const closedOnHost = uri !== 'local';
      if (!closedOnHost) {
        const detachedHeader = desktopSidebar(page).locator('.detached-header');
        await expect(detachedHeader).toBeVisible();
        if (await detachedHeader.getAttribute('aria-expanded') === 'false') await detachedHeader.click();
      }
      const detached = desktopSidebar(page)
        .locator(closedOnHost ? '[data-testid="not-open-host"] .host-item' : '.detached-item')
        .filter({ has: page.getByRole('button', { name: `Shut down ${childName}`, exact: true }) });
      await expect(detached).toHaveCount(1);
      if (closedOnHost) await expect(detached).toContainText('detached');
      // Detach must keep it alive; only the following Shut down may stop it.
      await runCommand(page, `Write-Output ('detached-alive=' + [bool](Get-Process -Id $reviewChildPid -ErrorAction SilentlyContinue))`);
      await expect(executionOutput(page).last()).toContainText('detached-alive=True');
      await detached.getByRole('button', { name: /^Shut down / }).click();
      await answerShutdown(page);
      await expect(detached).toHaveCount(0, { timeout: 30_000 });
      await expect.poll(async () => {
        await runCommand(page, `Write-Output ('child-alive=' + [bool](Get-Process -Id $reviewChildPid -ErrorAction SilentlyContinue))`);
        return (await executionOutput(page).last().innerText()).trim();
      }, { timeout: 20_000 }).toBe('child-alive=False');
      await runCommand(page, `Write-Output 'observer-survived-${token}'`);
      await expect(executionOutput(page).last()).toContainText(`observer-survived-${token}`);
    } finally {
      await tabs(page).nth(observerIndex).click();
      await runCommand(page, `if (Test-Path -LiteralPath ${psQuote(pidPath)}) { $cleanupPid = [int][IO.File]::ReadAllText(${psQuote(pidPath)}); Stop-Process -Id $cleanupPid -Force -ErrorAction SilentlyContinue }; Remove-Item -LiteralPath ${psQuote(root)} -Recurse -Force -ErrorAction Stop`);
    }
  });
}

test('local: editor saves to its original owner after a same-desktop foreground switch', async ({ localPage: page }) => {
  const root = mkdtempSync(join(e2eTmpdir(), 'beagle-review-editor-'));
  const ownerDir = join(root, 'owner');
  const otherDir = join(root, 'other');
  mkdirSync(ownerDir);
  mkdirSync(otherDir);
  writeFileSync(join(ownerDir, 'same.txt'), 'owner-original');
  writeFileSync(join(otherDir, 'same.txt'), 'other-untouched');
  try {
    await addDesktop(page, 'local');
    await runCommand(page, `Set-Location -LiteralPath ${psQuote(ownerDir)}`);
    await statusMenu(page, 'new');
    const autocomplete = page.locator('.autocomplete-input');
    await expect(autocomplete).toBeVisible();
    await autocomplete.fill('local');
    await page.locator('.autocomplete-item').first().click();
    await expect(processTabs(page)).toHaveCount(2, { timeout: 30_000 });
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    await runCommand(page, `Set-Location -LiteralPath ${psQuote(otherDir)}`);
    await processTabs(page).nth(0).click();
    await textarea(page).fill('/edit same.txt');
    await textarea(page).press('Enter');
    await expect(cmContent(page)).toHaveText('owner-original', { timeout: 15_000 });
    await cmContent(page).click();
    await page.keyboard.press('ControlOrMeta+A');
    await page.keyboard.insertText('owner-saved-after-switch');
    await processTabs(page).nth(1).click();
    await expect(processTabs(page).nth(1)).toHaveClass(/foreground/);
    await expect(fileEditor(page)).toBeVisible();
    await expect(cmContent(page)).toHaveText('owner-saved-after-switch');
    await expect(editorSaveBtn(page)).toBeEnabled();
    await editorSaveBtn(page).click();
    await expect(fileEditor(page).locator('.modified-indicator')).toBeHidden({ timeout: 15_000 });
    await expect(editorSaveBtn(page)).toBeDisabled({ timeout: 15_000 });
    expect(readFileSync(join(ownerDir, 'same.txt'), 'utf8')).toBe('owner-saved-after-switch');
    expect(readFileSync(join(otherDir, 'same.txt'), 'utf8')).toBe('other-untouched');
    await editorCloseBtn(page).click();
  } finally {
    // Release both working directories before deleting the fixture on Windows.
    if (await fileEditor(page).isVisible()) {
      if (await fileEditor(page).locator('.modified-indicator').isVisible()) {
        page.once('dialog', dialog => dialog.accept());
      }
      await editorCloseBtn(page).click();
    }
    for (let index = 0; index < await processTabs(page).count(); index++) {
      await processTabs(page).nth(index).click();
      await runCommand(page, 'Set-Location -LiteralPath ([IO.Path]::GetTempPath())');
    }
    rmSync(root, { recursive: true, force: true });
  }
});

// Single-file transfer messages have no correlation id. Match the unique fixture filename
// on transfer:started, then its transferId; never accept another desktop's completion.
async function transfer(page: Page, operation: 'upload' | 'download', fileName: string, payload: Record<string, unknown>) {
  return page.evaluate(async ({ operation, fileName, payload }) => {
    const socket = (window as unknown as { __beagleBackendSocket?: WebSocket }).__beagleBackendSocket;
    if (!socket || socket.readyState !== WebSocket.OPEN) throw new Error('Backend socket is not open');
    return new Promise<Record<string, unknown>>((resolve, reject) => {
      let transferId: string | undefined;
      const finish = (error?: Error, result?: Record<string, unknown>) => {
        clearTimeout(timer);
        socket.removeEventListener('message', onMessage);
        if (error) reject(error); else resolve(result!);
      };
      const onMessage = (event: MessageEvent) => {
        const message = JSON.parse(String(event.data));
        const data = message.payload;
        if (message.type === 'transfer:started' && data?.fileName === fileName && data.operation === operation) {
          transferId = data.transferId;
        }
        if (message.type === 'transfer:error' && (data?.fileName === fileName || (transferId && data?.transferId === transferId))) {
          finish(new Error(String(data.error)));
        }
        if (message.type === 'transfer:complete' && transferId && data?.transferId === transferId) finish(undefined, data);
      };
      const timer = setTimeout(() => finish(new Error(`transfer:${operation} timed out`)), 60_000);
      socket.addEventListener('message', onMessage);
      socket.send(JSON.stringify({ type: `transfer:${operation}`, payload }));
    });
  }, { operation, fileName, payload });
}

test('SSH: single-file upload and download preserve every binary byte', async ({ localPage: page }) => {
  test.skip(!await checkSshFixture(), 'SSH fixture beagle-test-ssh (port 2232) unavailable');
  const root = mkdtempSync(join(e2eTmpdir(), 'beagle-review-bytes-'));
  const fileName = `review-${randomUUID()}.bin`;
  const source = join(root, fileName);
  const remotePath = `/tmp/${fileName}`;
  const downloadDir = join(root, 'download');
  // Includes NUL, invalid UTF-8, and all byte values across multiple buffers.
  const bytes = Buffer.from(Array.from({ length: 131_073 }, (_, index) => index % 256));
  writeFileSync(source, bytes);
  mkdirSync(downloadDir);
  try {
    await addDesktop(page, SSH_URI, 180_000);
    const sessionId = await page.evaluate(() =>
      (window as unknown as { __beagleDesktop?: { activeSessionManagerId?: string } }).__beagleDesktop?.activeSessionManagerId);
    expect(sessionId).toBeTruthy();
    const uploaded = await transfer(page, 'upload', fileName, { sessionId, localPath: source, remotePath });
    expect(uploaded.totalSize).toBe(bytes.length);
    const hash = createHash('sha256').update(bytes).digest('hex').toUpperCase();
    await runCommand(page, `(Get-FileHash -LiteralPath ${psQuote(remotePath)} -Algorithm SHA256).Hash`);
    await expect(executionOutput(page).last()).toContainText(hash);
    const downloaded = await transfer(page, 'download', fileName, { sessionId, path: remotePath, localPath: downloadDir });
    expect(downloaded.totalSize).toBe(bytes.length);
    expect(readFileSync(join(downloadDir, fileName))).toEqual(bytes);
  } finally {
    try {
      await runCommand(page, `Remove-Item -LiteralPath ${psQuote(remotePath)} -Force -ErrorAction SilentlyContinue`);
    } finally {
      rmSync(root, { recursive: true, force: true });
    }
  }
});
