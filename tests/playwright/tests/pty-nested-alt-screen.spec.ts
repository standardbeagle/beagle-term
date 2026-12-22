// e2e: windows: branches on win32
import { test, expect } from '@playwright/test';
import type { Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession, checkSshFixture, checkWorkspaceServer } from '../fixtures';

/**
 * A full-screen program started from another full-screen program must leave the OUTER screen
 * behind when it exits, not the shell's.
 *
 * xterm (and so xterm.js) has one alternate screen: the inner program's `CSI ? 1049 l` drops to the
 * main screen and the outer program's frame is gone until it redraws — vim from less, an agent
 * opening `$EDITOR`. The daemon's emulator stacks alternate screens (Terminal.AltScreenStack.cs)
 * and repaints the window from the restored one (PtyOutputPump's repaint path).
 *
 * The fake is an outer program that draws one screen, then runs an inner program as its CHILD
 * (as less runs vim) which enters its own alternate screen, draws, and leaves; the outer then never
 * draws again. Stacking needs two programs: the daemon tells nesting from a program re-entering its
 * own screen by who is in the PTY's foreground (PtyScreenOwners), which exists on Linux only — so the
 * local channel runs on Linux hosts only, and the SSH channel (a Linux container) everywhere.
 */
const isWindows = process.platform === 'win32';
const SSH_URI = 'workspace://testuser@beagle-test-ssh';

function posixFake(token: string): string {
  return [
    '#!/bin/sh',
    `printf '\\033[?1049h\\033[H\\033[2J  outer-${token}\\n  (the outer program draws once)\\n'`,
    // Pause with builtins only: a `sleep` child running when the daemon reads the entry would be
    // named the screen's owner, and once it exited the inner entry would read as re-entry.
    'i=0; while [ $i -lt 300000 ]; do i=$((i+1)); done',
    // The inner program: its own process, a child of the outer one.
    `sh -c "printf '\\033[?1049h\\033[H\\033[2J  inner-${token}\\n'; sleep 1; printf '\\033[?1049l'"`,
    `while :; do sleep 2; printf '\\033[?2004h'; done`,
    ''
  ].join('\n');
}

/** The active buffer's text and type of the block that has shown this token, or null. */
async function block(page: Page, token: string): Promise<{ text: string; type: string } | null> {
  return page.evaluate((tok) => {
    const all = Array.from(document.querySelectorAll('.desktop-content:not(.hidden) .xterm')) as Array<
      HTMLElement & { __beagleXterm?: { buffer: { active: { type: string; length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } } }>;
    for (const el of all) {
      const buf = el.__beagleXterm?.buffer.active;
      if (!buf) continue;
      let text = '';
      for (let i = 0; i < buf.length; i++) text += (buf.getLine(i)?.translateToString(true) ?? '') + '\n';
      if (text.includes(`outer-${tok}`) || text.includes(`inner-${tok}`)) return { text, type: buf.type };
    }
    return null;
  }, token);
}

async function writePosixFake(page: Page, token: string): Promise<string> {
  const b64 = Buffer.from(posixFake(token), 'utf8').toString('base64');
  const path = `/tmp/bt-nested-alt-${token}`;
  await runCommand(page,
    `[IO.File]::WriteAllBytes('${path}', [Convert]::FromBase64String('${b64}')); chmod +x ${path}`);
  return path;
}

const channels = [
  {
    name: 'local',
    url: () => '/?auto-session',
    // Windows' ConPTY has no foreground process group to ask: nothing stacks there, by design.
    available: async () => !isWindows,
    prepare: (page: Page, token: string) => writePosixFake(page, token),
  },
  {
    name: 'ssh',
    url: () => `/?auto-session=${encodeURIComponent(SSH_URI)}`,
    available: async () => (await checkSshFixture()) && (await checkWorkspaceServer()),
    prepare: (page: Page, token: string) => writePosixFake(page, token),
  },
];

for (const channel of channels) {
  test(`a nested full-screen program's exit shows the outer screen again (${channel.name})`, async ({ browser }) => {
    test.setTimeout(240_000);
    test.skip(!(await channel.available()), `${channel.name} channel not available`);
    await closeAllSessions();
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    try {
      await waitForSession(page, channel.url());
      const token = randomUUID().slice(0, 8);
      await runCommand(page, await channel.prepare(page, token));

      // The inner screen is seen first, then replaced by the outer one — which no byte the fake
      // wrote after the inner exit could have drawn: only the daemon's repaint does.
      await expect.poll(async () => (await block(page, token))?.text ?? '', { timeout: 20_000 })
        .toContain(`inner-${token}`);
      await expect.poll(async () => {
        const b = await block(page, token);
        return b && b.text.includes(`outer-${token}`) && !b.text.includes(`inner-${token}`) ? b.type : '';
      }, { timeout: 20_000, message: 'the block never showed the outer screen again' }).toBe('alternate');
    } finally {
      await ctx.close();
      // The fake never exits, and its desktop lives on the host's daemon (see pty-draw-once.spec.ts).
      await closeAllSessions();
    }
  });
}
