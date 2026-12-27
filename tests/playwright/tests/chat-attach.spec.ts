// e2e: linux
/**
 * Files on a chat message (docs/design/file-transfer.md): dropped on the chat, pasted into it and chosen with its button, they go to
 * the computer the agent runs on, and the agent is told where they are. On this computer and on an SSH host.
 *
 * A real OS drag or clipboard cannot be scripted, so a drop and a paste are the DOM events the browser would send. What
 * arrived is read back from the agent's own host, at the path the agent was given.
 */
import { randomUUID } from 'node:crypto';
import { existsSync } from 'node:fs';
import type { Page } from '@playwright/test';
import { test, expect } from '@playwright/test';
import {
  acpChat, acpChatCloseBtn, acpChatHeader, acpChatInput, acpChatMessages, checkSshFixture, closeAllSessions, textarea, waitForSession
} from '../fixtures';
import { shutDownChat } from '../fixtures/dock';
import { installBackendSocketSeam } from '../fixtures/layout-signals';

const SSH_URI = 'workspace://testuser@beagle-test-ssh-ed25519';

async function dispatchFile(page: Page, kind: 'drop' | 'paste', name: string, content: string, text = ''): Promise<void> {
  const target = kind === 'drop' ? acpChatMessages(page) : acpChatInput(page);
  await target.evaluate((el, { kind, name, content, text }) => {
    const data = new DataTransfer();
    data.items.add(new File([content], name, { type: 'image/png' }));
    if (text) data.setData('text/plain', text);
    if (kind === 'paste') {
      el.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
      return;
    }
    for (const type of ['dragenter', 'dragover', 'drop']) {
      el.dispatchEvent(new DragEvent(type, { dataTransfer: data, bubbles: true, cancelable: true }));
    }
  }, { kind, name, content, text });
}

/** The session manager the page's terminal is on. Asked before a chat is in front: a chat names none, and a read without one is this computer's. */
async function terminalSessionManager(page: Page): Promise<string> {
  const read = () => page.evaluate(() =>
    (window as unknown as { __beagleDesktop?: { activeSessionManagerId?: string } }).__beagleDesktop?.activeSessionManagerId ?? '');
  await expect.poll(read).not.toBe('');
  return read();
}

/** A file as the host of `sessionManagerId` has it. */
async function readOnHost(page: Page, sessionManagerId: string, path: string): Promise<string> {
  return page.evaluate(async ({ sessionManagerId, path }) => {
    const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as { tryRequest: unknown };
    const t = (await import('/src/lib/utils/host-file-transfer.ts' as string)) as {
      downloadFromHost(p: string, r: Record<string, unknown>, tr: unknown, o: { maxBytes: number }): Promise<{ blob: Blob }>;
    };
    return (await t.downloadFromHost(path, { sessionManagerId }, rpc.tryRequest, { maxBytes: 1_000_000 })).blob.text();
  }, { sessionManagerId, path });
}

for (const place of [
  { name: 'this computer', uri: '', command: '/acp' },
  { name: 'an SSH host', uri: SSH_URI, command: '/acp /usr/bin/python3 /usr/local/bin/mock-acp.py' }
]) {
  test(`files dropped, pasted and chosen in a chat reach the agent on ${place.name}`, async ({ page }) => {
    test.setTimeout(180_000);
    test.skip(!!place.uri && !(await checkSshFixture()), 'SSH Docker fixture unavailable');
    const token = randomUUID().slice(0, 8);
    await closeAllSessions();
    await installBackendSocketSeam(page);
    await waitForSession(page, `/?auto-session${place.uri ? `=${encodeURIComponent(place.uri)}` : ''}`);
    const sessionManagerId = await terminalSessionManager(page);
    await textarea(page).fill(place.command);
    await textarea(page).press('Enter');
    await expect(acpChat(page)).toBeVisible({ timeout: 10_000 });
    await expect(acpChatHeader(page)).not.toContainText('Starting...', { timeout: 60_000 });
    await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });

    const wanted = {
      [`dropped "${token}" 図.png`]: `dropped ${token}`,
      [`pasted-${token}.png`]: `pasted ${token}`,
      // Several slices, so the end is only right when every one of them arrived in order.
      [`chosen-${token}.txt`]: `${token} `.repeat(60_000)
    };
    const [dropped, pasted, chosen] = Object.keys(wanted);
    await dispatchFile(page, 'drop', dropped, wanted[dropped]);
    await dispatchFile(page, 'paste', pasted, wanted[pasted]);
    await acpChat(page).getByTestId('chat-attach-input').setInputFiles({ name: chosen, mimeType: 'text/plain', buffer: Buffer.from(wanted[chosen]) });

    const items = acpChat(page).getByTestId('chat-attachment');
    await expect(items).toHaveCount(3);
    for (let i = 0; i < 3; i++) await expect(items.nth(i)).toHaveAttribute('data-state', 'complete', { timeout: 30_000 });
    await acpChatInput(page).fill(`What is in these, ${token}?`);
    await acpChat(page).screenshot({ path: `test-results/pr-shots/chat-attach-${place.uri ? 'ssh' : 'local'}.png` });
    await acpChatInput(page).press('Enter');
    await expect(items).toHaveCount(0);

    // The agent's own echo, not the message as the window drew it.
    const echo = acpChatMessages(page).locator('.message.assistant', { hasText: `Echo: What is in these, ${token}?` });
    await expect(echo).toContainText(chosen, { timeout: 30_000 });
    const paths = [...(await echo.innerText()).matchAll(/(\/\S*pasted-files\/\S+)/g)].map((m) => m[1]);
    expect(paths).toHaveLength(3);
    for (const [i, content] of Object.values(wanted).entries()) {
      expect((await readOnHost(page, sessionManagerId, paths[i])) === content, `${paths[i]} is not what was sent`).toBe(true);
      expect(existsSync(paths[i]), 'the file is on the wrong computer').toBe(!place.uri);
    }

    // Text beside a picture: the text is the browser's to paste, and the picture is offered.
    await dispatchFile(page, 'paste', 'beside.png', 'x', 'words');
    await expect(items).toHaveCount(0);
    await expect(acpChat(page).getByTestId('chat-attachment-offer')).toBeVisible();

    await shutDownChat(page, acpChat(page), acpChatCloseBtn(page), place.uri ? [place.uri] : undefined);
    await closeAllSessions();
  });
}
