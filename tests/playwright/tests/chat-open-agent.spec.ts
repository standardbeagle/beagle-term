/**
 * `chat open` with a named agent starts THAT agent, end to end: a terminal's `beaglectl chat open acp
 * --agent <name>` crosses the daemon's `window.call`, the window's chat.open, the overlay manager and
 * the chat, and the chat's `acp:create` carries the agent the caller named.
 *
 * The hub, 2026-12-13: `ui {domain:"chat", cmd:"open", args:{kind:"acp", agent:"agy"}}` launched the
 * user's default agent (opencode) twice. The MCP server answering it was a beaglectl from before
 * chat.open took `agent`, and it dropped arguments it did not know without a word, so the window was
 * asked for an acp chat with no agent at all. beaglectl now refuses an unknown argument
 * (tools/beaglectl/window_test.go) and the window's reply names the agent it opened
 * (window-command-handlers.test.ts); this spec proves the whole path carries the name.
 *
 * No agent is launched: an init script records each `acp:create` the page sends and swallows it, so
 * the frame the app sends is what the test reads and no real agent CLI on the box is started.
 * `beaglectl` is the tmux shim under its own name (see process-messaging.spec.ts). A second desktop
 * exists throughout and must gain no chat (`.claude/rules/test-multi-desktop.md`).
 */

import { test, expect, type Page, type Locator } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { closeAllSessions, textarea, tabs, addDesktop } from '../fixtures';

const active = '.desktop-content:not(.hidden)';
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const terminals = (page: Page) => page.locator(`${active} .inline-pty .xterm`);

async function allText(page: Page): Promise<string> {
  return (await page.evaluate((selector) => [...document.querySelectorAll(selector)].map((el) => {
    const term = (el as HTMLElement & {
      __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { isWrapped: boolean; translateToString(trim?: boolean): string } | undefined } } };
    }).__beagleXterm;
    if (!term) return '';
    const buffer = term.buffer.active;
    const lines: string[] = [];
    for (let i = 0; i < buffer.length; i++) {
      const row = buffer.getLine(i);
      const text = row?.translateToString(!buffer.getLine(i + 1)?.isWrapped) ?? '';
      if (row?.isWrapped && lines.length > 0) lines[lines.length - 1] += text;
      else lines.push(text);
    }
    return lines.join('\n');
  }), `${active} .inline-pty .xterm`)).join('\n');
}

async function typeIn(page: Page, term: Locator, line: string): Promise<void> {
  await term.click({ position: { x: 20, y: 6 } });
  await term.locator('.xterm-helper-textarea').focus();
  await page.keyboard.type(line);
  await page.keyboard.press('Enter');
}

/** The `command` of every `acp:create` the page sent, in order (undefined = the default agent). */
const acpCreates = (page: Page) =>
  page.evaluate(() => [...((window as unknown as { __acpCreates?: (string | null)[] }).__acpCreates ?? [])]);

const AGENTS = ['copilot', 'agy', 'opencode', 'codex', 'cursor'];

test.describe('chat open names its agent', () => {
  test.setTimeout(240_000);

  test('beaglectl chat open acp --agent <name> starts that agent, for every built-in one', async ({ browser }) => {
    const token = randomUUID().slice(0, 8);
    const context = await browser.newContext();
    await context.addInitScript(() => {
      const w = window as unknown as { __acpCreates: (string | null)[] };
      w.__acpCreates = [];
      const send = WebSocket.prototype.send;
      WebSocket.prototype.send = function (this: WebSocket, data: string | ArrayBufferLike | Blob | ArrayBufferView) {
        if (typeof data === 'string' && data.includes('"acp:create"')) {
          try {
            const msg = JSON.parse(data) as { type?: string; payload?: { command?: string } };
            if (msg.type === 'acp:create') {
              w.__acpCreates.push(msg.payload?.command ?? null);
              return; // recorded, never sent: no agent is started
            }
          } catch { /* not ours: send it on */ }
        }
        return send.call(this, data);
      };
    });
    const page = await context.newPage();
    const results = join(tmpdir(), `chat-open-${token}.txt`);

    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      const mainTab = (await tabs(page).count()) - 1;
      await tabs(page).nth(mainTab).click();
      await addDesktop(page);
      const otherTab = (await tabs(page).count()) - 1;
      await tabs(page).nth(mainTab).click();
      await expect(tabs(page).nth(mainTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      // ---- a terminal, and beaglectl beside it --------------------------------------------------
      const initial = await processTabs(page).count();
      const script = Buffer.from(
        `Write-Output 'chatter-${token}'; $bc = Join-Path ([IO.Path]::GetTempPath()) 'beaglectl-${token}.exe'; `
        + `Copy-Item (Get-Command tmux -CommandType Application | Select-Object -First 1).Source $bc -Force`,
        'utf16le').toString('base64');
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${script}`);
      await textarea(page).press('Enter');
      await expect.poll(() => processTabs(page).count(), { timeout: 30_000, message: 'the terminal tile did not open' })
        .toBeGreaterThan(Math.max(initial, 1));
      await expect.poll(() => allText(page), { timeout: 30_000, message: 'the terminal never started' }).toContain(`chatter-${token}`);
      const term = terminals(page).first();

      // ---- each built-in agent, named through the window API ----------------------------------
      // One command line for all of them: the first chat opened becomes the desktop's foreground and
      // covers the terminal, so nothing more can be typed into it. Results go to a file read here.
      const list = AGENTS.map((a) => `'${a}'`).join(',');
      await typeIn(page, term,
        `foreach ($a in ${list}) { $r = & $bc chat open acp --agent $a | ConvertFrom-Json; "$a=$LASTEXITCODE agent=$($r.agent)" | Add-Content '${results}' }; `
        + `$null = & $bc chat open acp --agnet agy 2>&1; "typo=$LASTEXITCODE" | Add-Content '${results}'`);
      await expect.poll(() => readFile(results, 'utf8').catch(() => ''), { timeout: 90_000, message: 'beaglectl chat open did not finish' })
        .toMatch(/typo=/);
      const lines = (await readFile(results, 'utf8')).split(/\r?\n/).filter(Boolean);
      expect(lines, 'every chat open must succeed and name the agent it started').toEqual([
        ...AGENTS.map((a) => `${a}=0 agent=${a}`),
        expect.stringMatching(/^typo=[1-9]/)
      ]);
      // What each chat asked the backend for: the agent named, in order, and nothing for the typo.
      await expect.poll(() => acpCreates(page), { timeout: 30_000, message: 'a chat never asked for its agent' })
        .toHaveLength(AGENTS.length);
      expect(await acpCreates(page), 'chat open --agent started another agent').toEqual(AGENTS);

      // ---- the other desktop gained nothing ----------------------------------------------------
      await tabs(page).nth(otherTab).click();
      await expect(tabs(page).nth(otherTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(page.locator(`${active} .ai-chat`)).toHaveCount(0);
    } finally {
      await rm(results, { force: true });
      await context.close();
      await closeAllSessions();
    }
  });
});
