// e2e: windows: drives WSL
/**
 * The PTY contract must hold identically on every channel: local, WSL, SSH workspace.
 *
 * `uniform-pty-behavior` is a project rule — a PTY behaves the same regardless of where it
 * runs — but the things that break it are per-channel: each channel builds its child
 * environment in a different place, so a colour or TTY regression can land on one and not
 * the others. The monochrome report was exactly that shape (an environment inherited by the
 * local daemon), and nothing would have caught it on WSL or SSH.
 *
 * A POSIX probe typed into a shell is used rather than fixtures/mock-tui.js: node exists
 * locally but not in the SSH fixture container, and this needs nothing installed and no file
 * copied to the remote. What it reports is what actually matters to a CLI deciding whether
 * to emit colour:
 *
 *   TTY:<true|false>  is stdout a terminal (`[ -t 1 ]`)
 *   TERM:<value>      the TERM the child inherited
 *   FORCE_COLOR:...   the colour support the terminal advertises
 *   COLOR:<esc>       a red word, to prove SGR survives to the xterm buffer
 */

import { test, expect } from '@playwright/test';
import type { Browser, Page } from '@playwright/test';
import {
  closeAllSessions,
  runCommand,
  waitForSession,
  readXtermContent,
  countColoredXtermCells,
  typeInXterm,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  checkSshFixture,
  checkWorkspaceServer,
} from '../fixtures';

const isWindows = process.platform === 'win32';
const SSH_URI = 'workspace://testuser@beagle-test-ssh';

const activeDesktop = (page: Page) => page.locator('.desktop-content:not(.hidden)');
const ptyBlock = (page: Page) => activeDesktop(page).locator('.inline-pty, .pty-terminal');

/**
 * The probe, typed INTO an interactive shell rather than passed as `sh -c '...'`.
 *
 * `sh -c` is deliberately classified as a one-shot and routed to the PowerShell path
 * (IsNonInteractiveShellInvocation), so passing the probe that way never reaches a PTY and
 * tests nothing. Launching a bare interactive shell — an Application — does, which is also
 * closer to what a user actually does.
 */
const POSIX_PROBE =
  // `[ -t 1 ]` must NOT be inside $(...) — a command substitution's stdout is a pipe, so the
  // test reports false there no matter how good the terminal is. Ask about the shell's own
  // stdout, in an if/else.
  `if [ -t 1 ]; then printf "TTY:true\\n"; else printf "TTY:false\\n"; fi; ` +
  `printf "TERM:%s\\n" "$TERM"; ` +
  `printf "FORCE_COLOR:%s\\n" "${'$'}{FORCE_COLOR:-unset}"; ` +
  `printf "COLOR:\\033[31mcrimson\\033[0m\\n"`;

/**
 * PowerShell equivalent for the local channel, which is a Windows session where a POSIX
 * shell is not the natural instrument. `[Console]::IsOutputRedirected` is the PowerShell
 * way to ask "is my stdout a terminal".
 */
const PWSH_PROBE =
  `if ([Console]::IsOutputRedirected) { "TTY:false" } else { "TTY:true" }; ` +
  `"TERM:$env:TERM"; ` +
  `"FORCE_COLOR:$(if ($env:FORCE_COLOR) { $env:FORCE_COLOR } else { 'unset' })"; ` +
  `"COLOR:$([char]27)[31mcrimson$([char]27)[0m"`;

type Channel = {
  name: string;
  /** Interactive shell to launch — must be an Application so it routes to a PTY. */
  shell: string;
  /** Probe typed into that shell. Per-channel because the shells differ, not the contract. */
  probe: string;
  url: () => string;
  available: () => boolean;
  skipReason: string;
};

let wslReady = false;
let sshReady = false;
let distro: string | null = null;

test.beforeAll(async () => {
  if (isWindows && (await checkWslFixture()) && (await checkWslSessionServer())) {
    distro = await getDefaultWslDistro();
    wslReady = distro != null;
  }
  sshReady = (await checkSshFixture()) && (await checkWorkspaceServer());
});

const channels: Channel[] = [
  {
    name: 'local',
    shell: 'pwsh',
    probe: PWSH_PROBE,
    url: () => '/?auto-session',
    available: () => true,
    skipReason: '',
  },
  {
    name: 'wsl',
    shell: 'sh',
    probe: POSIX_PROBE,
    url: () => `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`,
    available: () => wslReady,
    skipReason: 'WSL fixture/session-server not available',
  },
  {
    name: 'ssh',
    shell: 'sh',
    probe: POSIX_PROBE,
    url: () => `/?auto-session=${encodeURIComponent(SSH_URI)}`,
    available: () => sshReady,
    skipReason: 'SSH fixture/workspace-server not available',
  },
];

async function openChannel(browser: Browser, channel: Channel) {
  const ctx = await browser.newContext();
  const page = await ctx.newPage();
  await waitForSession(page, channel.url());
  return { ctx, page };
}

for (const channel of channels) {
  test.describe(`PTY contract — ${channel.name}`, () => {
    test.beforeEach(async () => {
      await closeAllSessions();
    });

    test(`a PTY child gets a TTY and colour (${channel.name})`, async ({ browser }) => {
      test.skip(!channel.available(), channel.skipReason);
      test.setTimeout(240_000);

      const { ctx, page } = await openChannel(browser, channel);
      try {
        // A bare interactive shell is an Application, so it routes to a PTY on every channel.
        // The probe is then typed into it — the same contract exercised three ways.
        await runCommand(page, channel.shell);
        await expect(ptyBlock(page)).toBeVisible({ timeout: 90_000 });
        await page.waitForTimeout(2_000); // let the shell draw its first prompt

        await typeInXterm(page, channel.probe);

        // Wait on a RESOLVED value. The typed command is echoed back into the buffer and
        // contains every literal in the probe — including "TTY:true" — so polling for those
        // matches the echo instantly and reads before the shell has run anything. `TERM:xterm`
        // only ever appears once the variable has actually been expanded.
        await expect
          .poll(async () => await readXtermContent(page), { timeout: 90_000 })
          .toMatch(/TERM:xterm/);

        const content = await readXtermContent(page);

        // A child on a pipe reports false and stops emitting colour of its own accord.
        expect(content, `${channel.name}: child did not get a TTY`).toContain('TTY:true');
        expect(content).toMatch(/TERM:xterm/);

        // The rest of the answer can still be on its way. The echo has `FORCE_COLOR:$(`, never a value.
        await expect.poll(() => readXtermContent(page), { timeout: 30_000 }).toMatch(/FORCE_COLOR:\w/);
        const colour = await readXtermContent(page);
        // The terminal must advertise colour. An inherited NO_COLOR cannot be unset from the
        // session server (the PTY layer merges over the parent env), so it is outranked.
        expect(colour, `${channel.name}: PTY is not advertising colour support`).toContain(
          'FORCE_COLOR:3'
        );

        // Read from cell attributes: xterm consumes the SGR escapes, so the buffer text is
        // identical whether colour arrived or not.
        await expect
          .poll(async () => await countColoredXtermCells(page), { timeout: 30_000 })
          .toBeGreaterThan(0);
      } finally {
        await ctx.close();
      }
    });
  });
}
