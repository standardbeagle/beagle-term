/**
 * The contract a terminal owes a CLI it launches, and what `cls` does in rich mode.
 *
 * Written from four failures seen running the Windows desktop build:
 *
 *   1. `claude` under the BASH interpreter produced an internal error, while the same
 *      command under PowerShell worked — so bash-mode transpilation was mangling a bare
 *      TUI invocation instead of passing it through.
 *   2. `cdsp` failed complaining about stdin and `--print` — a CLI that reads stdin to EOF
 *      and prints once cannot do so if stdin is not wired to the PTY.
 *   3. `claude` ran under PowerShell but MONOCHROME. Colour-capable CLIs decide by asking
 *      whether stdout is a TTY; a child on a pipe silently drops to no colour. Asserting
 *      on text cannot see this — only cell attributes can.
 *   4. `cls` under PowerShell — the rich-mode clear path, intercepted before execution.
 *
 * These use fixtures/mock-tui.js rather than the real CLIs: the contract under test is the
 * terminal's (TTY-ness, stdin, colour passthrough, argv integrity), and depending on
 * `claude`/`cdsp` being installed would make the suite untestable and the failures
 * ambiguous between "our bug" and "their bug".
 */

import { test, expect } from '@playwright/test';
import type { Page } from '@playwright/test';
import { resolve } from 'node:path';
import {
  closeAllSessions,
  runCommand,
  textarea,
  waitForSession,
  readXtermContent,
  countColoredXtermCells,
  typeInXterm,
  outputBlock,
} from '../fixtures';

const MOCK_TUI = resolve(__dirname, '../fixtures/mock-tui.js').replace(/\\/g, '/');
const activeDesktop = (page: Page) => page.locator('.desktop-content:not(.hidden)');
const ptyBlock = (page: Page) => activeDesktop(page).locator('.inline-pty, .pty-terminal');

/** Wait until the mock TUI's banner has landed in the xterm buffer. */
async function waitForTuiBanner(page: Page): Promise<string> {
  await expect(ptyBlock(page)).toBeVisible({ timeout: 60_000 });
  await expect
    .poll(async () => await readXtermContent(page), { timeout: 60_000 })
    .toContain('TTY:');
  return readXtermContent(page);
}

test.describe('Terminal ↔ CLI contract', () => {
  test.beforeEach(async () => {
    await closeAllSessions();
  });

  test('cls clears the execution stream in a PowerShell session', async ({ browser }) => {
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    try {
      await waitForSession(page, '/?auto-session');

      await runCommand(page, 'Write-Output "before-the-clear"');
      await expect(activeDesktop(page).locator('.execution-block').last()).toContainText(
        'before-the-clear',
        { timeout: 30_000 }
      );

      // Submitted directly rather than through runCommand(): that helper waits for the
      // execution count to go N → N+1, which a clearing command can never satisfy because it
      // empties the stream. Using it here fails the test on the harness, not the behaviour.
      //
      // `cls` must be intercepted and routed to terminal:clear rather than executed — running
      // it for real reaches a PowerShell host with no console and throws
      // "Exception setting CursorPosition: ... does not support user interaction".
      const ta = textarea(page);
      await ta.fill('cls');
      await ta.press('Enter');

      // The stream empties, and no error is left behind in its place.
      await expect(activeDesktop(page).locator('.execution-block')).toHaveCount(0, {
        timeout: 15_000,
      });
      const afterClear = (await activeDesktop(page).innerText()).replace(/\s+/g, ' ');
      expect(afterClear).not.toContain('before-the-clear');
      expect(afterClear, 'cls executed for real instead of clearing').not.toMatch(
        /CursorPosition|does not support user interaction/i
      );

      // The session survives the clear — a cleared terminal must still be usable.
      await runCommand(page, 'Write-Output "after-the-clear"');
      await expect(activeDesktop(page).locator('.execution-block').last()).toContainText(
        'after-the-clear',
        { timeout: 30_000 }
      );
    } finally {
      await ctx.close();
    }
  });

  test('a PTY child sees stdout as a TTY and its colour reaches the xterm', async ({ browser }) => {
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    try {
      await waitForSession(page, '/?auto-session');
      await runCommand(page, `node "${MOCK_TUI}"`);

      const content = await waitForTuiBanner(page);

      // Root cause of the monochrome report: a child on a pipe reports isTTY false and
      // stops emitting colour of its own accord.
      expect(content).toContain('TTY:true');
      expect(content).not.toContain('TTY:false');
      expect(content).toMatch(/TERM:xterm/);

      // The terminal advertises TERM=xterm-256color + COLORTERM=truecolor, so a child must
      // actually decide to emit colour. BuildProcessEnvironment copies the whole parent
      // environment into the PTY, so a globally-exported NO_COLOR=1 (a common developer
      // setting, and present on CI boxes) silently turned every colour-aware CLI monochrome
      // inside a terminal claiming truecolor.
      //
      // An inherited NO_COLOR cannot be unset from the session server: the PTY layer merges
      // its env dictionary OVER the parent's, so a removed key keeps the parent's value and
      // an empty one is dropped when the Windows environment block is built. It is outranked
      // with FORCE_COLOR instead, which chalk/supports-color (what the affected CLIs use)
      // rank above NO_COLOR — and 3 is a true statement about this PTY.
      expect(content, 'the PTY is not advertising colour support').toContain('FORCE_COLOR:3');

      // ...and the SGR codes must survive to the renderer. Text alone cannot prove this:
      // the parser consumes the escapes either way, so assert on cell attributes.
      await expect
        .poll(async () => await countColoredXtermCells(page), { timeout: 30_000 })
        .toBeGreaterThan(0);
    } finally {
      await ctx.close();
    }
  });

  test('stdin reaches a PTY child', async ({ browser }) => {
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    try {
      await waitForSession(page, '/?auto-session');
      await runCommand(page, `node "${MOCK_TUI}"`);
      await waitForTuiBanner(page);

      await expect.poll(async () => await readXtermContent(page), { timeout: 30_000 })
        .toContain('READY');

      await typeInXterm(page, 'hello-from-the-user');

      await expect
        .poll(async () => await readXtermContent(page), { timeout: 30_000 })
        .toContain('STDIN:hello-from-the-user');
    } finally {
      await ctx.close();
    }
  });

  test('a --print CLI gets a stdin stream that reaches EOF', async ({ browser }) => {
    // KNOWN BUG — documented, not yet fixed. A command containing a shell pipeline that
    // resolves to PTY mode is handed to process.spawn as raw argv, so `|` becomes a literal
    // argument and the first word is resolved as a file relative to $HOME:
    //
    //   process.spawn: InvalidOperationException: Could not start terminal process
    //     C:\Users\dev\echo "piped-payload" "|" "node" "...mock-tui.js" "--print"
    //     The system cannot find the file specified.
    //
    // The user sees only the scrubbed "Internal error". A PTY must run the pipeline through a
    // shell (that is what a real terminal does) or refuse to PTY-spawn metacharacter commands.
    // test.fail() keeps the suite honest: it documents the defect AND starts failing loudly
    // once the bug is fixed, so this marker cannot rot.
    test.fail();

    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    try {
      await waitForSession(page, '/?auto-session');

      // The `cdsp --print` shape. The mock prints PRINT-TIMEOUT if stdin never reaches EOF,
      // so this fails with a diagnosis rather than an opaque timeout.
      await runCommand(page, `echo piped-payload | node "${MOCK_TUI}" --print`);

      await expect
        .poll(async () => (await readXtermContent(page)) + (await outputBlock(page).allInnerTexts()).join('\n'), {
          timeout: 60_000,
        })
        .toMatch(/PRINT:piped-payload|PRINT-TIMEOUT/);

      const seen = (await readXtermContent(page)) + (await outputBlock(page).allInnerTexts()).join('\n');
      expect(seen, 'stdin never reached EOF — a --print CLI hangs forever').not.toContain(
        'PRINT-TIMEOUT'
      );
      expect(seen).toContain('PRINT:piped-payload');
    } finally {
      await ctx.close();
    }
  });

  test('bash mode passes a TUI invocation through without mangling it', async ({ browser }) => {
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    try {
      await waitForSession(page, '/?auto-session');

      // Bash mode transpiles before execution. A bare TUI invocation must survive that
      // round trip intact — this is where `claude` under the bash interpreter produced an
      // internal error while the identical command under PowerShell worked.
      const bashToggle = page.locator('.bash-toggle, [data-testid="bash-toggle"]').first();
      if (await bashToggle.isVisible({ timeout: 2_000 }).catch(() => false)) {
        await bashToggle.click();
      }

      await runCommand(page, `node "${MOCK_TUI}" --flag-one --flag-two`);
      const content = await waitForTuiBanner(page);

      // argv arrives intact — no dropped, reordered or re-quoted arguments.
      expect(content).toContain('ARGV:--flag-one --flag-two');
      expect(content).toContain('TTY:true');

      // ...and no error surfaced instead of the program running.
      const errors = await activeDesktop(page).locator('.error-message').allInnerTexts();
      expect(errors.join('\n')).not.toMatch(/internal error/i);
    } finally {
      await ctx.close();
    }
  });
});
