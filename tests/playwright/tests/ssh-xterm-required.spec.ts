// e2e: windows: local shell or ConPTY terminal
import { test, expect } from '@playwright/test';
import type { Page } from '@playwright/test';
import {
  waitForSession,
  textarea,
  xtermContainer,
  focusXterm,
  readXtermContent,
  checkSshFixture,
} from '../fixtures';

/**
 * REQUIRED baseline: SSH into a Docker fixture and open a working xterm.
 *
 * This is the floor the whole remote feature set stands on — /acp, /claude, file capabilities
 * and execution history all assume "SSH to a host, get a real terminal there". When it breaks,
 * everything above it breaks too, and diagnosing from a higher-level failure is what cost this
 * branch most of its time.
 *
 * Deliberately NOT skippable on failure. The only skip is the Docker fixture being absent
 * (`tman fixtures` not run) — a genuine environment fact, checked before any interaction.
 * Failing to connect, or a terminal that never yields a shell, is a FAILURE. That rule is the
 * reason this file exists: the /claude and /acp specs converted their assertions into skips
 * and reported green for months while completely broken.
 *
 * `workspace://`, never `ssh://` — the latter resolves to a transport with no bridge manager,
 * so it silently yields a LOCAL session and this test would pass against the developer's own
 * machine while proving nothing. See .claude/commands/domain-transport.md.
 *
 * Reads the terminal through the SAME shared helpers as ssh-pty.spec.ts. An earlier version
 * used a bespoke "newest xterm" reader on the theory that reattached PTYs from prior runs
 * would shadow the new one; that theory was wrong and the bespoke reader returned an empty
 * buffer forever. When a working spec already exercises this path, match it rather than
 * inventing a parallel way to look at the same DOM.
 */
const SSH_URI = 'workspace://testuser@beagle-test-ssh-ed25519';

test('REQUIRED: ssh to a docker host and run a shell in an xterm', async ({ browser }) => {
  test.setTimeout(180_000);
  test.skip(!(await checkSshFixture()), 'SSH Docker fixture not running — run `tman fixtures`');

  const ctx = await browser.newContext();
  const page = await ctx.newPage();

  try {
    // Connection failure is a FAILURE, not a skip: the fixture is confirmed up above.
    await Promise.race([
      waitForSession(page, `/?auto-session=${encodeURIComponent(SSH_URI)}`),
      new Promise((_, reject) =>
        setTimeout(() => reject(new Error('workspace connection timed out after 60s')), 60_000)
      ),
    ]);

    await textarea(page).fill('/x bash');
    await textarea(page).press('Enter');

    await expect(xtermContainer(page), 'no xterm appeared — the remote PTY never started')
      .toBeVisible({ timeout: 30_000 });

    // The element exists a beat before the remote shell prints its prompt, and input typed
    // into that gap is swallowed. Wait for the prompt itself — the deterministic
    // "ready for input" signal — rather than sleeping a guessed interval.
    await expect
      .poll(() => readXtermContent(page), { timeout: 45_000 })
      .toMatch(/[$#]\s*$/);

    await focusXterm(page);

    // Prove it is a real shell ON THE CONTAINER, not a local one: uname cannot say Linux on
    // the Windows host running these tests.
    await page.keyboard.type('uname -s\n');
    await expect
      .poll(() => readXtermContent(page), { timeout: 30_000 })
      .toContain('Linux');

    // Prove the shell EVALUATES rather than echoing — a computed value the prompt text
    // cannot coincidentally contain.
    await page.keyboard.type('echo "xterm-$((6*7))-ok"\n');
    await expect
      .poll(() => readXtermContent(page), { timeout: 30_000 })
      .toContain('xterm-42-ok');

    // Exiting hands control back. Asserting on `.pty-layer` would be meaningless: PTYs render
    // INLINE (.claude/rules/uniform-pty-behavior.md), so that locator matches nothing and
    // toBeHidden passes whether or not the shell ever exited.
    await page.keyboard.type('exit\n');
    await expect(
      textarea(page),
      'the terminal input never came back after the remote shell exited'
    ).toBeEnabled({ timeout: 30_000 });
  } finally {
    await ctx.close();
  }
});
