// e2e: linux
import type { Page } from '@playwright/test';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  runCommand,
  textarea,
  executionOutput,
  fileEditor,
  editorSaveBtn,
  editorCloseBtn,
  cmEditor,
  cmContent,
} from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

/**
 * The editor never saves over a file it did not read (B04), and never saves to a different file
 * than the one it opened (B03).
 *
 * Both used to fail silently. A save sent the buffer with no baseline and `file.write` replaced
 * whatever was on disk, so an agent's (or another editor's) change made after the read was gone.
 * And a relative path was re-resolved against the session's cwd of the moment on every read and
 * write, so a `cd` while the editor was open sent the save to the same name in the NEW directory.
 *
 * Local session only: the daemon runs as this user on this machine, so the test process can make
 * the "external" change and read the result with node:fs, exactly where the editor's host sees it.
 */

test.describe.configure({ mode: 'serial' });

const active = '.desktop-content:not(.hidden) ';
const conflictBanner = (page: Page) => page.locator(`${active}.file-editor .editor-conflict`);
const modifiedIndicator = (page: Page) => page.locator(`${active}.file-editor .modified-indicator`);

let root: string;

test.beforeAll(() => {
  root = mkdtempSync(join(e2eTmpdir(), 'beagle-editor-safety-'));
});

test.afterAll(() => {
  rmSync(root, { recursive: true, force: true });
});

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

async function openEditor(page: Page, path: string, expectContent: string) {
  await textarea(page).fill(`/edit ${path}`);
  await textarea(page).press('Enter');
  await expect(fileEditor(page)).toBeVisible({ timeout: 10_000 });
  await expect(cmEditor(page)).toBeVisible({ timeout: 5_000 });
  await expect(cmContent(page)).toContainText(expectContent, { timeout: 10_000 });
}

async function replaceBuffer(page: Page, text: string) {
  await cmContent(page).click();
  await page.keyboard.press('Control+A');
  await page.keyboard.type(text);
  await expect(modifiedIndicator(page)).toHaveCount(1, { timeout: 2_000 });
}

/**
 * Moves the session's cwd while the editor overlay covers the terminal, as a second client of the
 * same shell would (tmux model: the shell is the daemon's, not this pane's). Sent on the app's
 * own backend socket against the active desktop's session manager; resolves once the daemon has
 * finished the command.
 */
async function moveSessionCwd(page: Page, dir: string): Promise<void> {
  const sessionManagerId = await page.evaluate(
    () => (window as any).__beagleDesktop?.activeSessionManagerId as string | undefined
  );
  expect(sessionManagerId, 'the active desktop has no session manager id').toBeTruthy();
  const outcome = await page.evaluate(
    async ({ sessionManagerId, dir }) => {
      const exposed = (window as any).__beagleBackendSocket as WebSocket | undefined;
      if (!exposed) throw new Error('__beagleBackendSocket is not exposed');
      const socket: WebSocket = exposed;
      const executionId = `e2e-cd-${Date.now()}-${Math.random().toString(36).slice(2)}`;
      // `sm:exec:started` maps this client id to the daemon's execution id (`clientExecutionId`);
      // `sm:complete` names only the daemon's. Nothing orders the two, so a completion seen
      // before its start is held until the start says whose it is.
      let daemonExecutionId: string | undefined;
      const completedEarly = new Set<string>();
      return await new Promise<string>((resolve) => {
        const timer = setTimeout(() => finish('timeout'), 20_000);
        function finish(outcome: string) {
          clearTimeout(timer);
          socket.removeEventListener('message', onMessage);
          resolve(outcome);
        }
        function onMessage(event: MessageEvent) {
          let msg: { type?: string; payload?: any };
          try { msg = JSON.parse(String(event.data)); } catch { return; }
          const p = msg.payload ?? {};
          if (msg.type === 'sm:exec:started' && p.clientExecutionId === executionId) {
            daemonExecutionId = p.executionId;
            if (daemonExecutionId && completedEarly.has(daemonExecutionId)) finish('sm:complete');
          } else if (msg.type === 'sm:exec:error' && (p.correlationId === executionId || p.clientExecutionId === executionId)) {
            finish(`error: ${p.error ?? p.message ?? 'sm:exec failed'}`);
          } else if (msg.type === 'sm:complete' && typeof p.executionId === 'string') {
            if (p.executionId === daemonExecutionId) finish('sm:complete');
            else if (!daemonExecutionId) completedEarly.add(p.executionId);
          }
        }
        socket.addEventListener('message', onMessage);
        socket.send(JSON.stringify({
          type: 'sm:exec',
          payload: { sessionManagerId, command: `Set-Location -LiteralPath '${dir}'`, bashMode: false, executionId, correlationId: executionId },
        }));
      });
    },
    { sessionManagerId: sessionManagerId!, dir }
  );
  expect(outcome, 'the cwd change was not completed by the daemon').not.toMatch(/timeout|error/);
}

test.describe('editor file safety', () => {
  // B04: a change made on disk after the read must not be overwritten by a stale buffer.
  test('a save over a file changed on disk is refused, keeps the draft, and overwrites only when asked', async ({ localPage: page }) => {
    const file = join(root, 'stale-save.txt');
    writeFileSync(file, 'baseline\n');

    await openEditor(page, file, 'baseline');
    await replaceBuffer(page, 'stale-editor-buffer');

    // Another writer — an agent's shell, another editor — changes the file after the read.
    writeFileSync(file, 'external-agent-work\n');

    await editorSaveBtn(page).click();
    await expect(conflictBanner(page), 'a stale save was not reported as a conflict').toBeVisible({ timeout: 10_000 });
    await expect(conflictBanner(page)).toHaveAttribute('data-reason', 'modified');
    expect(readFileSync(file, 'utf8'), 'the conflicting save still wrote the file').toBe('external-agent-work\n');
    // The draft is intact and still unsaved.
    await expect(cmContent(page)).toContainText('stale-editor-buffer');
    await expect(modifiedIndicator(page)).toHaveCount(1);
    await expect(editorSaveBtn(page), 'Save must stay disabled until the conflict is resolved').toBeDisabled();

    // Compare shows what is on disk now beside the draft.
    await conflictBanner(page).locator('.conflict-compare').click();
    const compare = page.locator(`${active}.file-editor .editor-compare`);
    await expect(compare).toBeVisible({ timeout: 10_000 });
    await expect(compare).toContainText('external-agent-work');
    await expect(compare).toContainText('stale-editor-buffer');

    // An explicit overwrite replaces exactly the version shown — and only then.
    await conflictBanner(page).locator('.conflict-overwrite').click();
    await expect(conflictBanner(page)).toHaveCount(0, { timeout: 10_000 });
    await expect(modifiedIndicator(page), 'the overwrite did not land').toHaveCount(0, { timeout: 10_000 });
    expect(readFileSync(file, 'utf8')).toContain('stale-editor-buffer');
    expect(readFileSync(file, 'utf8')).not.toContain('external-agent-work');

    await editorCloseBtn(page).click();
    await expect(fileEditor(page)).toHaveCount(0, { timeout: 5_000 });
  });

  test('"Discard mine & reload" loads the disk copy and leaves the file untouched', async ({ localPage: page }) => {
    const file = join(root, 'stale-reload.txt');
    writeFileSync(file, 'first-read\n');

    await openEditor(page, file, 'first-read');
    await replaceBuffer(page, 'draft-to-discard');
    writeFileSync(file, 'newer-on-disk\n');

    await editorSaveBtn(page).click();
    await expect(conflictBanner(page)).toBeVisible({ timeout: 10_000 });

    await conflictBanner(page).locator('.conflict-reload').click();
    await expect(conflictBanner(page)).toHaveCount(0, { timeout: 10_000 });
    await expect(cmContent(page)).toContainText('newer-on-disk', { timeout: 10_000 });
    await expect(cmContent(page)).not.toContainText('draft-to-discard');
    await expect(modifiedIndicator(page), 'the reloaded copy should read as clean').toHaveCount(0);
    expect(readFileSync(file, 'utf8')).toBe('newer-on-disk\n');

    // And the reload took the new baseline: an ordinary save now goes through.
    await replaceBuffer(page, 'saved-after-reload');
    await editorSaveBtn(page).click();
    await expect(modifiedIndicator(page)).toHaveCount(0, { timeout: 10_000 });
    await expect(conflictBanner(page)).toHaveCount(0);
    expect(readFileSync(file, 'utf8')).toContain('saved-after-reload');

    await editorCloseBtn(page).click();
    await expect(fileEditor(page)).toHaveCount(0, { timeout: 5_000 });
  });

  // B03: the file is pinned by the absolute path the first read resolved.
  test('a relative path stays pinned to the file it opened when the session cwd moves', async ({ localPage: page }) => {
    test.setTimeout(60_000);
    const dirA = join(root, 'a');
    const dirB = join(root, 'b');
    mkdirSync(dirA, { recursive: true });
    mkdirSync(dirB, { recursive: true });
    writeFileSync(join(dirA, 'same.txt'), 'a-original\n');
    writeFileSync(join(dirB, 'same.txt'), 'b-untouched\n');

    try {
      await runCommand(page, `Set-Location -LiteralPath '${dirA}'`);
      await openEditor(page, 'same.txt', 'a-original');

      // The shell moves on while the editor is open.
      await moveSessionCwd(page, dirB);

      await replaceBuffer(page, 'edited-from-a');
      await editorSaveBtn(page).click();
      await expect(modifiedIndicator(page), 'the save did not complete').toHaveCount(0, { timeout: 10_000 });
      await expect(conflictBanner(page)).toHaveCount(0);

      expect(readFileSync(join(dirA, 'same.txt'), 'utf8'), 'the save did not reach the file that was opened')
        .toContain('edited-from-a');
      expect(readFileSync(join(dirB, 'same.txt'), 'utf8'), 'the save landed on the same name in the NEW cwd')
        .toBe('b-untouched\n');

      await editorCloseBtn(page).click();
      await expect(fileEditor(page)).toHaveCount(0, { timeout: 5_000 });

      // Prove the premise: the shell really was in b when the save happened.
      await runCommand(page, '(Get-Location).Path');
      await expect(executionOutput(page).last()).toContainText(dirB);
    } finally {
      // The worker-shared session outlives this spec; leave it at home, not in a temp dir.
      await resetAppState(page);
      await runCommand(page, 'Set-Location $HOME');
    }
  });
});
