// e2e: windows: drives WSL
/**
 * A user's alias must land in the same terminal the aliased command would.
 *
 * From the report: `cdsp` (a personal alias for `claude --dangerously-skip-permissions`)
 * failed complaining about stdin and `--print`, while typing `claude` directly worked and
 * opened in xterm. Cause: PTY routing classified the TYPED TOKEN. `claude` is an
 * Application and got a PTY; the alias resolved to Alias/Function and did not, so the CLI
 * ran with no TTY — and a TUI denied a TTY either fails or demands a non-interactive flag.
 *
 * CommandAliasResolverTests covers the routing decision directly and cheaply. This proves
 * the whole path: an alias defined in the live session actually opens a terminal.
 */

import { test, expect } from '@playwright/test';
import type { Page } from '@playwright/test';
import { resolve } from 'node:path';
import {
  closeAllSessions,
  runCommand,
  waitForSession,
  readXtermContent,
  checkWslFixture,
  e2eWslDistro,
  wslCommand,
} from '../fixtures';

const MOCK_TUI = resolve(__dirname, '../fixtures/mock-tui.js').replace(/\\/g, '/');
const activeDesktop = (page: Page) => page.locator('.desktop-content:not(.hidden)');
const ptyBlock = (page: Page) => activeDesktop(page).locator('.inline-pty, .pty-terminal');

test.describe('Alias PTY routing', () => {
  test.beforeEach(async () => {
    await closeAllSessions();
  });

  // Each test leaves its program running: bt-argv waits on a line so it is still there to read.
  // The WSL one runs on the distro's daemon, which outlives the backend restart between E2E
  // batches, and only THIS backend can still name its session manager to end it. Left there, it
  // was listed under the dock's Unplaced with Show and End disabled (no window knows its manager),
  // and background.spec's empty-dock check failed on it in the next batch.
  test.afterAll(async () => {
    await closeAllSessions();
  });

  test('an alias for a CLI opens a terminal, like the CLI itself does', async ({ browser }) => {
    // Regression guard for the runspace split. Routing is a Get-Command lookup, so it only
    // answers correctly in the runspace the command EXECUTES in. Resolution used to be keyed
    // on the PS session id while execution used the session-manager id, so the server minted
    // a second, empty runspace: every interactively-defined alias came back "unknown", which
    // routed to a PTY that then could not exec the alias name.
    test.setTimeout(180_000);
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    try {
      await waitForSession(page, '/?auto-session');

      // The `cdsp` shape: a wrapper pinning flags onto a CLI. Using a function (rather than
      // Set-Alias) because that is the only form that can carry arguments, which is why users
      // reach for it — and it was routed away from the PTY just like a plain alias.
      await runCommand(page, `function bt-cdsp { node "${MOCK_TUI}" --skip-permissions }`);
      await page.waitForTimeout(1_000);

      await runCommand(page, 'bt-cdsp');

      // It must open a terminal at all...
      await expect(ptyBlock(page)).toBeVisible({ timeout: 60_000 });

      // ...with a real TTY, and the flags the wrapper pinned on.
      await expect
        .poll(async () => await readXtermContent(page), { timeout: 60_000 })
        .toContain('TTY:true');

      const content = await readXtermContent(page);
      expect(content).toContain('ARGV:--skip-permissions');

      // And nothing asked for a non-interactive fallback.
      expect(content).not.toContain('PRINT');
    } finally {
      await ctx.close();
    }
  });

  // `cdsp -c` must continue the conversation: the words typed after a wrapper reach the program
  // after the flags it pins, as the function would receive them in $args.
  test('the words typed after a wrapper reach the program in the terminal', async ({ browser }) => {
    test.setTimeout(180_000);
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    try {
      await waitForSession(page, '/?auto-session');
      await runCommand(page, `function bt-cdsp-args { node "${MOCK_TUI}" --skip-permissions @args }`);
      await page.waitForTimeout(1_000);

      await runCommand(page, `bt-cdsp-args -c 'two words'`);

      await expect(ptyBlock(page)).toBeVisible({ timeout: 60_000 });
      await expect
        .poll(async () => await readXtermContent(page), { timeout: 60_000 })
        .toContain('ARGV:--skip-permissions -c two words');
    } finally {
      await ctx.close();
    }
  });

  test('an alias for a cmdlet still runs as PowerShell', async ({ browser }) => {
    // The other half of the contract, and why "unknown → PTY" is not good enough on its own:
    // following aliases must not drag genuine PowerShell into a PTY and cost its rich output.
    test.setTimeout(120_000);
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    try {
      await waitForSession(page, '/?auto-session');

      // The other half of the contract: following aliases must not drag genuine PowerShell
      // into a PTY and cost it its rich object output.
      await runCommand(page, 'Set-Alias -Name bt-ll -Value Get-ChildItem');
      await page.waitForTimeout(1_000);
      await runCommand(page, 'bt-ll');

      await expect(activeDesktop(page).locator('.execution-block').last()).toBeVisible({
        timeout: 30_000,
      });
      await expect(ptyBlock(page)).toHaveCount(0);
    } finally {
      await ctx.close();
    }
  });

  // An alias that exists only in the HOST's ~/.bashrc. ps-bash used to learn aliases from
  // ~/.psbashrc alone, so on a host without one — every fresh SSH or WSL host — `cdsp` was
  // "not found on the host's PATH" while the user's own terminal there ran it. The daemon's
  // shell probe (bash -il, once per daemon) now reports the aliases bash defined and each
  // session imports them. The alias and its program are provisioned into the dedicated E2E
  // distro (provision-e2e-distro.sh); the program is on the interactive PATH only.
  test('an alias from the host\'s ~/.bashrc opens its program in a terminal', async ({ browser }) => {
    const distro = e2eWslDistro();
    test.skip(!distro, 'needs the dedicated E2E distro (tman e2e-distro), which carries the ~/.bashrc alias');
    test.skip(!(await checkWslFixture()), 'the E2E WSL distro is not available');
    const { execSync } = await import('node:child_process');
    const provisioned = (() => {
      try {
        return execSync(`${wslCommand()} bash -ic "alias bt-cdsp"`, { stdio: 'pipe', encoding: 'utf8', timeout: 30_000 })
          .includes('bt-argv');
      } catch {
        return false;
      }
    })();
    test.skip(!provisioned, 'the E2E distro predates the bt-cdsp alias: re-run tman e2e-distro');

    test.setTimeout(240_000);
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    try {
      await waitForSession(page, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);

      await runCommand(page, 'bt-cdsp --typed');

      await expect(ptyBlock(page)).toBeVisible({ timeout: 60_000 });
      await expect
        .poll(async () => await readXtermContent(page), { timeout: 60_000 })
        .toContain('ARGV:--typed');
      const content = await readXtermContent(page);
      expect(content).toContain('TTY:true');
      expect(content).toContain('ARGV:--dangerously-skip-permissions');
      expect(content).not.toContain('not found');
    } finally {
      await ctx.close();
    }
  });
});
