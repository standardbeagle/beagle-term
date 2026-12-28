// e2e: linux and windows: the local shell's program is node on Windows
/**
 * Files and text into terminals: every content x every place a terminal can be shown x every kind of host
 * (docs/design/file-transfer.md, section 10; the parts are in fixtures/file-table.ts). WSL is file-table-wsl.spec.ts.
 */
import { randomUUID } from 'node:crypto';
import { existsSync, writeFileSync } from 'node:fs';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  acpChat, acpChatHeader, acpChatInput, checkSshFixture, checkSshFixturePort, closeAllSessions, isWindows,
  sshFixtureSkipReason, textarea, waitForSession
} from '../fixtures';
import { dropPaths, expectFiles, hostInFront, processInFront, readOnHost, startRecorder, terminalTable } from '../fixtures/file-table';

const ssh = async () => ((await checkSshFixture()) ? null : sshFixtureSkipReason());

/** Puts a new terminal beside what is in front, which is then a small pane that shows a last line or a screen as text. */
async function makeSmall(page: Page) {
  const process = await processInFront(page);
  await page.setViewportSize({ width: 1000, height: 800 });
  await page.evaluate(async (process) => {
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { activeDesktopId: string } };
    const { paneActions } = (await import('/src/lib/stores/pane-actions-live.ts' as string)) as
      { paneActions: { splitNew(desktopId: string, processId: string, side: 'right'): unknown } };
    await paneActions.splitNew(desktopStore.activeDesktopId, process, 'right');
  }, process);
  const small = page.locator(`[data-testid="layout-pane"][data-process-id="${process}"]`);
  await expect(small).toHaveAttribute('data-pane-mode', /^(?!live$)/, { timeout: 30_000 });
  return small;
}

test.describe('files into terminals', () => {
  test.afterEach(async () => { await closeAllSessions().catch(() => {}); });

  terminalTable(test, 'this computer', '', async () => null);
  terminalTable(test, 'an SSH host', 'workspace://testuser@beagle-test-ssh-ed25519', ssh);
  terminalTable(test, 'a host behind another', 'workspace://testuser@beagle-test-ssh-behind',
    async () => (await ssh()) ?? ((await checkSshFixturePort(2224)) ? null : sshFixtureSkipReason()));

  test('a file let go on the small pane of a program in a console goes to that program', async ({ page, tempDir }) => {
    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    const host = await hostInFront(page);
    const program = await startRecorder(page, host, !isWindows, false, false);
    const small = await makeSmall(page);
    const content = `for the program ${randomUUID()}`;
    const path = tempDir.file('small.txt');
    writeFileSync(path, content);
    await dropPaths(page, small, [path]);
    await expectFiles(page, host, program, [content], 'a file dropped on a small pane');
    await expect(small.locator('.pane')).toHaveClass(/focused/);
  });

  test('a file dropped on a console goes to the machine its prompt runs on', async ({ page, tempDir }) => {
    test.setTimeout(120_000);
    test.skip(!(await checkSshFixture()), sshFixtureSkipReason());
    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await hostInFront(page);
    const machine = await page.evaluate(async () => {
      const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { activeDesktop: unknown } };
      const { consoleStore, cliOf } = (await import('/src/lib/stores/console.svelte.ts' as string)) as {
        cliOf(desktop: unknown): unknown;
        consoleStore: {
          addMachine(cli: unknown, other: Record<string, string>): Promise<{ hostKey?: string }>;
          targetOf(cli: unknown): unknown; sessionManagerOf(machine: unknown, cli: unknown): string | undefined;
        };
      };
      const cli = () => cliOf(desktopStore.activeDesktop);
      (window as unknown as { __target: () => string | undefined }).__target = () => consoleStore.sessionManagerOf(consoleStore.targetOf(cli()), cli());
      return (await consoleStore.addMachine(cli(), { kind: 'ssh', uri: 'workspace://testuser@beagle-test-ssh-ed25519', label: 'other', detail: '' })).hostKey;
    });
    expect(machine, 'the machine was refused').toBeTruthy();
    const target = () => page.evaluate(() => (window as unknown as { __target: () => string | undefined }).__target() ?? '');
    const button = page.locator('.desktop-content:not(.hidden)').getByTestId('console-target');
    await expect(button).toContainText('other', { timeout: 60_000 });
    await expect.poll(target, { timeout: 60_000 }).not.toBe('');
    const content = `for the other machine ${randomUUID()}`;
    const path = tempDir.file('other.txt');
    writeFileSync(path, content);
    await dropPaths(page, page.locator('.desktop-content:not(.hidden) .output-container'), [path]);
    await expect(textarea(page)).toHaveValue(/pasted-files/, { timeout: 60_000 });
    const landed = (await textarea(page).inputValue()).trim().replace(/^'|'$/g, '');
    expect(await readOnHost(page, await target(), landed)).toBe(content);
    expect(existsSync(landed), 'the file is on the wrong computer').toBe(false);
  });

  test('a file let go on the small pane of a chat is attached to that chat', async ({ page, tempDir }) => {
    test.skip(isWindows, 'the mock agent is started as on Linux');
    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await hostInFront(page);
    await textarea(page).fill('/acp');
    await textarea(page).press('Enter');
    await expect(acpChatHeader(page)).not.toContainText('Starting...', { timeout: 60_000 });
    await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });
    const small = await makeSmall(page);
    const path = tempDir.file('for-the-chat.txt');
    writeFileSync(path, 'for the chat');
    await dropPaths(page, small, [path]);
    const items = acpChat(page).getByTestId('chat-attachment');
    await expect(items).toHaveCount(1, { timeout: 15_000 });
    await expect(items).toHaveAttribute('data-state', 'complete', { timeout: 30_000 });
    await expect(items).toContainText('for-the-chat.txt');
    await expect(small.locator('.pane')).toHaveClass(/focused/);
  });

  test('files let go beside every pane are refused, and the window stays', async ({ page, tempDir }) => {
    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    const path = tempDir.file('stray.txt');
    writeFileSync(path, 'stray');
    const before = page.url();
    // After the app's own listeners: whether it refused the drag. Headless Chromium does not open a file nobody refused, so the
    // address alone would prove nothing.
    await page.evaluate(() => {
      const seen = ((window as unknown as { __drags: string[] }).__drags = []) as string[];
      window.addEventListener('dragover', (e) => seen.push(`${e.defaultPrevented ? 'refused' : 'left to the browser'}: ${e.dataTransfer?.dropEffect}`));
    });
    for (const place of ['nav.sidebar', '.status-bar']) {
      await page.evaluate(() => { (window as unknown as { __drags: string[] }).__drags.length = 0; });
      await dropPaths(page, page.locator(place).first(), [path]);
      const drags = await page.evaluate(() => (window as unknown as { __drags: string[] }).__drags);
      expect([...new Set(drags)], place).toEqual(['refused: none']);
      await expect(page.locator('.command-input textarea').first(), `${place}: the file was opened in place of the window`).toBeVisible();
      expect(page.url()).toBe(before);
    }
  });
});
