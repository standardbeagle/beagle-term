// e2e: windows: an SSH session never binds its foreground process on a Linux backend (Linux tier run 2026-12-13); investigate
import { test, expect } from '@playwright/test';
import type { Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession, checkSshFixture, checkWorkspaceServer } from '../fixtures';

/**
 * A program that draws ONE screen and then goes quiet must still show that screen.
 *
 * Most TUIs redraw constantly (Claude Code animates its spinner and title), so a block that lost
 * the first bytes of its stream healed itself a moment later and nobody saw the loss. A program
 * that draws a menu and waits for a key — Antigravity's `agy` sign-in menu, a picker, a pager on a
 * short file — never draws again, and the block sat at "Waiting for agy to draw…" for good while
 * the daemon's own screen held the menu.
 *
 * The fake reproduces that shape exactly: terminal queries first (what agy sends before it draws),
 * one burst ~200ms later that switches to the alternate screen and paints, then only mode
 * re-assertions every two seconds — no text, ever again. The WebSocket frames are recorded so a
 * failure says which of `process:spawned` / `process:output` reached the page, and in what order.
 */
const isWindows = process.platform === 'win32';
const SSH_URI = 'workspace://testuser@beagle-test-ssh';
const ACTIVE = '.desktop-content:not(.hidden)';

function posixFake(token: string): string {
  return [
    '#!/bin/sh',
    `printf '\\033[>c\\033[?2026$p\\033[?2027$p\\033]11;?\\007'`,
    'sleep 0.2',
    `printf '\\033[>4m\\033[?1049h\\033[?25l\\033[?2004h\\033[>5u\\033[?u\\033[H\\033[2J\\n  \\033[38;2;219;177;49mdraw-once-${token}\\033[m\\n\\n Select a thing:\\n > 1. First\\n   2. Second\\n'`,
    `while :; do sleep 2; printf '\\033[?2004h\\033[>4;2m'; done`,
    ''
  ].join('\n');
}

function pwshFake(token: string): string {
  const script =
    '$e=[char]27; [Console]::Out.Write("$e[>c$e[?2026`$p"); [Console]::Out.Flush(); Start-Sleep -Milliseconds 200;' +
    ` [Console]::Out.Write("$e[?1049h$e[?25l$e[H$e[2J\`n  draw-once-${token}\`n\`n Select a thing:\`n"); [Console]::Out.Flush();` +
    ' while ($true) { Start-Sleep 2; [Console]::Out.Write("$e[?2004h"); [Console]::Out.Flush() }';
  return Buffer.from(script, 'utf16le').toString('base64');
}

/** Every frame the page saw for terminal processes, in arrival order. */
function recordFrames(page: Page): string[] {
  const log: string[] = [];
  const t0 = Date.now();
  page.on('websocket', (ws) => {
    const note = (dir: string, raw: string | Buffer) => {
      const text = typeof raw === 'string' ? raw : raw.toString('utf8');
      const m = /"type"\s*:\s*"(process:[a-zA-Z]+|sm:exec[a-zA-Z:]*)"/.exec(text);
      if (!m) return;
      const pid = /"processId"\s*:\s*"([0-9a-f]{6})/.exec(text)?.[1] ?? '';
      const size = /"data"\s*:\s*"([^"]*)"/.exec(text)?.[1].length ?? 0;
      log.push(`+${Date.now() - t0}ms ${dir} ${m[1]} ${pid}${size ? ` b64=${size}` : ''}`);
    };
    ws.on('framereceived', (f) => note('<', f.payload));
    ws.on('framesent', (f) => note('>', f.payload));
  });
  return log;
}

async function blockText(page: Page, token: string): Promise<string> {
  return page.evaluate((tok) => {
    const all = Array.from(document.querySelectorAll('.desktop-content:not(.hidden) .xterm')) as Array<
      HTMLElement & { __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } } }>;
    for (const el of all) {
      const buf = el.__beagleXterm?.buffer.active;
      if (!buf) continue;
      let text = '';
      for (let i = 0; i < buf.length; i++) text += (buf.getLine(i)?.translateToString(true) ?? '') + '\n';
      if (text.includes(tok)) return text;
    }
    return '';
  }, `draw-once-${token}`);
}

/**
 * Writes the POSIX fake on the session's host as an executable and returns its path. Run by path,
 * it is an Application like `agy` and routes to a PTY; `sh <script>` would not — a shell given a
 * script operand runs a script, not a session, and stays in the PowerShell pipeline.
 */
async function writePosixFake(page: Page, token: string): Promise<string> {
  const b64 = Buffer.from(posixFake(token), 'utf8').toString('base64');
  const path = `/tmp/bt-draw-once-${token}`;
  await runCommand(page,
    `[IO.File]::WriteAllBytes('${path}', [Convert]::FromBase64String('${b64}')); chmod +x ${path}`);
  return path;
}

const channels = [
  {
    name: 'local',
    url: () => '/?auto-session',
    available: async () => true,
    prepare: async (page: Page, token: string) => isWindows
      ? `pwsh -NoLogo -NoProfile -EncodedCommand ${pwshFake(token)}`
      : await writePosixFake(page, token),
  },
  {
    name: 'ssh',
    url: () => `/?auto-session=${encodeURIComponent(SSH_URI)}`,
    available: async () => (await checkSshFixture()) && (await checkWorkspaceServer()),
    prepare: (page: Page, token: string) => writePosixFake(page, token),
  },
];

for (const channel of channels) {
  test(`a program that draws once and goes quiet is shown (${channel.name})`, async ({ browser }) => {
    test.setTimeout(240_000);
    test.skip(!(await channel.available()), `${channel.name} channel not available`);
    await closeAllSessions();
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    const frames = recordFrames(page);
    try {
      await waitForSession(page, channel.url());
      const token = randomUUID().slice(0, 8);
      const command = await channel.prepare(page, token);
      await runCommand(page, command);

      await expect.poll(() => blockText(page, token), {
        timeout: 20_000,
        message: `the block never showed the one screen the program drew.\nframes:\n${frames.join('\n')}`,
      }).toContain(`draw-once-${token}`);
      await expect(page.locator(`${ACTIVE} [data-testid="pty-waiting"]`)).toHaveCount(0, { timeout: 5_000 });
    } catch (err) {
      console.log(`[draw-once ${channel.name}] frames:\n${frames.join('\n')}`);
      throw err;
    } finally {
      await ctx.close();
      // The fake never exits, and its desktop lives on the host's daemon: left alone, the next
      // fresh page restores it (on the SSH host, as a remote Desktop 1) with the fake still running.
      await closeAllSessions();
    }
  });
}
