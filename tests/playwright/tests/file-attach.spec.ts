// e2e: windows: local shell or ConPTY terminal
/**
 * A file dropped or pasted into a terminal goes to the terminal's host and its path is put at the prompt — any file,
 * not only an image (docs/design/web-client/DESIGN.md, "Files"; one mechanism with the phone's attach button). And a
 * file is read back from the host in capped slices through the same relay (`files:download`) the phone saves with.
 *
 * A real OS drag or clipboard cannot be scripted, so these dispatch the DOM events the browser would — a `drop` with
 * a DataTransfer holding a File, a `paste` whose clipboardData holds one — at the elements that listen for them, and
 * assert on the HOST's filesystem afterwards. The host is this computer's own session server, so its files are read
 * directly. Folders keep their copy-into-the-directory path (drop-upload.spec.ts).
 */

import { test, expect, type Page } from '@playwright/test';
import { mkdtempSync, writeFileSync, chmodSync, readFileSync, existsSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, textarea, waitForSession, isWindows } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const ACTIVE = '.desktop-content:not(.hidden)';
const MOCK = resolve(__dirname, '../fixtures/mock-agent-prompt.js');

/** A path as typed (bare, or quoted for the host's shell) back to the path. */
function unquote(typed: string): string {
  const t = typed.trim();
  if (t.startsWith("'") && t.endsWith("'")) return t.slice(1, -1).replace(/'\\''/g, "'");
  if (t.startsWith('"') && t.endsWith('"')) return t.slice(1, -1);
  return t;
}

/** Dispatches a drop (or a paste) of one file with these bytes on the first element matching `selector`. */
async function dispatchFile(page: Page, selector: string, kind: 'drop' | 'paste', name: string, bytes: number[]): Promise<void> {
  await page.evaluate(({ selector, kind, name, bytes }) => {
    const target = document.querySelector(selector);
    if (!target) throw new Error(`no ${selector}`);
    const data = new DataTransfer();
    data.items.add(new File([new Uint8Array(bytes)], name, { type: 'application/octet-stream' }));
    if (kind === 'paste') {
      target.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
      return;
    }
    const rect = target.getBoundingClientRect();
    const at = { clientX: rect.left + rect.width / 2, clientY: rect.top + rect.height / 2 };
    target.dispatchEvent(new DragEvent('dragenter', { dataTransfer: data, bubbles: true, cancelable: true, ...at }));
    target.dispatchEvent(new DragEvent('dragover', { dataTransfer: data, bubbles: true, cancelable: true, ...at }));
    target.dispatchEvent(new DragEvent('drop', { dataTransfer: data, bubbles: true, cancelable: true, ...at }));
  }, { selector, kind, name, bytes });
}

/** The text of the inline terminal running the mock agent, wrapped rows joined. */
async function agentText(page: Page, token: string): Promise<string> {
  return page.evaluate(({ tok, active }) => {
    const all = Array.from(document.querySelectorAll(`${active} .xterm`)) as Array<
      HTMLElement & { __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { isWrapped: boolean; translateToString(t?: boolean): string } | undefined } } } }>;
    for (const el of all) {
      const buf = el.__beagleXterm?.buffer.active;
      if (!buf) continue;
      let text = '';
      for (let i = 0; i < buf.length; i++) {
        const next = buf.getLine(i + 1)?.isWrapped;
        text += (buf.getLine(i)?.translateToString(!next) ?? '') + (next ? '' : '\n');
      }
      if (text.includes(`agent-${tok}`)) return text;
    }
    return '';
  }, { tok: token, active: ACTIVE });
}

const bytesOf = (s: string) => Array.from(Buffer.from(s, 'utf8'));

test.describe('attach a file to a terminal', () => {
  test.setTimeout(180_000);

  test.afterEach(async () => {
    await closeAllSessions();
  });

  test('a file dropped on the console lands on its host and its path goes into the command input', async ({ page }) => {
    const token = randomUUID().slice(0, 8);
    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await textarea(page).fill('cat');

    const content = `dropped on the console ${token}\n`;
    await dispatchFile(page, `${ACTIVE} .terminal`, 'drop', `notes ${token}.log`, bytesOf(content));

    await expect(textarea(page)).toHaveValue(/^cat .*pasted-files.* $/, { timeout: 30_000 });
    const typed = (await textarea(page).inputValue()).slice('cat '.length);
    const landed = unquote(typed);
    expect(landed).toContain(`notes_${token}.log`);
    expect(existsSync(landed), `not on the host: ${landed}`).toBe(true);
    expect(readFileSync(landed, 'utf8')).toBe(content);
  });

  test('a file dropped or pasted on a terminal block goes to its program as a path, not to the console', async ({ page }) => {
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-attach-${token}-`));
    let launcher: string;
    if (isWindows) {
      launcher = join(dir, 'claude.cmd');
      writeFileSync(launcher, `@node "${MOCK}" ${token}\r\n`);
    } else {
      launcher = join(dir, 'claude');
      writeFileSync(launcher, `#!/bin/sh\nexec node '${MOCK}' ${token}\n`);
      chmodSync(launcher, 0o755);
    }

    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await runCommand(page, `/x ${launcher.replace(/\\/g, '/')}`);
    await expect.poll(() => agentText(page, token), { timeout: 30_000 }).toContain('Do you want to proceed?');
    // Past the menu: a path holds digits, which the menu would take as an answer.
    await page.locator(`${ACTIVE} .xterm`).filter({ hasText: `agent-${token}` }).first().click();
    await page.keyboard.press('1');
    await expect.poll(() => agentText(page, token), { timeout: 15_000 }).toContain('ANSWER:1');
    // Mark the block, so the events below can be dispatched at it (and at its textarea, which a paste reaches).
    await page.evaluate(({ tok, active }) => {
      const el = Array.from(document.querySelectorAll(`${active} .xterm`)).find((e) => e.textContent?.includes(`agent-${tok}`));
      el?.setAttribute('data-attach-target', 'true');
    }, { tok: token, active: ACTIVE });

    // From here the terminal is given the keyboard without a click: a path on its screen is a link, and a click that
    // lands on one opens the file.

    // ---- drop ---------------------------------------------------------------------------------------------
    const dropped = `a pdf, say ${token}`;
    await dispatchFile(page, `${ACTIVE} .xterm[data-attach-target]`, 'drop', `spec-${token}.pdf`, bytesOf(dropped));
    await expect.poll(() => agentText(page, token), { timeout: 30_000 }).toContain(`spec-${token}.pdf`);
    await page.locator(`${ACTIVE} .xterm[data-attach-target] textarea`).focus();
    await page.keyboard.press('Enter');
    await expect.poll(() => agentText(page, token), { timeout: 15_000 }).toMatch(new RegExp(`ENTER:.*spec-${token}\\.pdf`));
    const first = unquote(new RegExp(`ENTER:(.*spec-${token}\\.pdf.*)$`, 'm').exec(await agentText(page, token))![1]);
    expect(readFileSync(first, 'utf8')).toBe(dropped);
    // The console's input was left alone: the block took the drop.
    await expect(textarea(page)).toHaveValue('');

    // ---- paste --------------------------------------------------------------------------------------------
    const pasted = `a pasted zip ${token}`;
    await dispatchFile(page, `${ACTIVE} .xterm[data-attach-target] textarea`, 'paste', `bundle-${token}.zip`, bytesOf(pasted));
    await expect.poll(() => agentText(page, token), { timeout: 30_000 }).toContain(`bundle-${token}.zip`);
    await page.locator(`${ACTIVE} .xterm[data-attach-target] textarea`).focus();
    await page.keyboard.press('Enter');
    await expect.poll(() => agentText(page, token), { timeout: 15_000 }).toMatch(new RegExp(`ENTER:.*bundle-${token}\\.zip`));
    const second = unquote(new RegExp(`ENTER:(.*bundle-${token}\\.zip.*)$`, 'm').exec(await agentText(page, token))![1]);
    expect(readFileSync(second, 'utf8')).toBe(pasted);

    // ---- a picture beside a text: the text is pasted, the picture offered ---------------------------------
    await page.evaluate((name) => {
      const data = new DataTransfer();
      data.setData('text/plain', 'words');
      data.items.add(new File(['picture'], name, { type: 'image/png' }));
      document.querySelector('.xterm[data-attach-target] textarea')!
        .dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
    }, `copied-${token}.png`);
    const offer = page.locator(`${ACTIVE} [data-testid="pty-files"] [data-testid="chat-attachment-offer"]`);
    await expect(offer).toBeVisible();
    await page.screenshot({ path: test.info().outputPath('terminal-offer.png') });
    await offer.getByRole('button', { name: 'Attach', exact: true }).click();
    await expect(offer).toBeHidden();
    await page.locator(`${ACTIVE} .xterm[data-attach-target] textarea`).focus();
    await expect.poll(() => agentText(page, token), { timeout: 30_000 }).toContain(`copied-${token}.png`);
    await page.keyboard.press('Enter');
    await expect.poll(() => agentText(page, token), { timeout: 15_000 }).toMatch(new RegExp(`ENTER:words.*copied-${token}\\.png`));
  });

  test('a file on the host is read back in capped slices through the same relay', async ({ page }) => {
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-download-${token}-`));
    const path = join(dir, `out-${token}.bin`);
    const content = Buffer.alloc(1024 * 1024 + 4096, 7); // over one slice, so it takes two
    content.write(token, 0);
    writeFileSync(path, content);

    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    const got = await page.evaluate(async ({ path, maxBytes }) => {
      const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as {
        tryRequest(m: string, p: Record<string, unknown>, o?: { timeoutMs?: number }): Promise<unknown>;
      };
      const t = (await import('/src/lib/utils/host-file-transfer.ts' as string)) as {
        downloadFromHost(p: string, r: Record<string, unknown>, tr: unknown, o: { maxBytes: number }): Promise<{ name: string; blob: Blob }>;
      };
      const sessionManagerId = (window as unknown as { __beagleDesktop?: { activeSessionManagerId?: string } }).__beagleDesktop?.activeSessionManagerId;
      const file = await t.downloadFromHost(path, { sessionManagerId }, rpc.tryRequest, { maxBytes });
      return { name: file.name, bytes: Array.from(new Uint8Array(await file.blob.arrayBuffer())) };
    }, { path, maxBytes: content.length });

    expect(got.name).toBe(`out-${token}.bin`);
    expect(Buffer.from(got.bytes).equals(content)).toBe(true);
  });
});
