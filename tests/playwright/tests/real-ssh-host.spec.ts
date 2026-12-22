// e2e: linux
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '@playwright/test';
import {
  waitForSession,
  closeAllSessions,
  runCommand,
  textarea,
  executionOutput,
  xtermContainer,
  activePty,
  focusXterm,
  readXtermContent,
} from '../fixtures';

/**
 * A connect to a REAL host, through the user's own ~/.ssh/config — opt-in.
 *
 *   BEAGLE_E2E_REAL_SSH_HOST=basebox tman e2e1 tests/real-ssh-host.spec.ts
 *
 * The Docker fixtures cover the transport against configs this repo wrote. They could not
 * cover "couldn't ssh to basebox": that host's config used `Match exec`, which the app's
 * config reader refused (0dd2b40), and no fixture config had one. The host alias must resolve
 * the way it does for the user, so the backend is NOT backend-e2e (its -SshTestState points SSH
 * at the fixture config) — and not the dev backend either, because closeAllSessions clears the
 * layout of whatever instance it talks to. Start the e2e instance without the fixture config:
 *
 *   tman run --name backend --replace --no-queue -- pwsh -NoProfile -File
 *     scripts/start-backend.ps1 -Port 5280 -IsolatedRuntime
 *
 * Instance `e2e` deploys to ~/.beagle-term-e2e on the host and never touches the installed
 * app's daemon (~/.beagle-term) or the dev backend's (~/.beagle-term-dev) there.
 *
 * Without the variable every test skips with that reason, so a full run reports it rather
 * than passing silently.
 */
const host = process.env.BEAGLE_E2E_REAL_SSH_HOST ?? '';

test.describe.configure({ mode: 'serial' });

test.describe('real SSH host', () => {
  let context: BrowserContext;
  let page: Page;

  test.beforeAll(async ({ browser }) => {
    if (!host) return;
    test.setTimeout(180_000);
    await closeAllSessions();
    context = await browser.newContext();
    page = await context.newPage();
    // A failed connect is a FAILURE here: the host was named, so it is expected to work.
    await waitForSession(page, `/?auto-session=${encodeURIComponent(`workspace://${host}`)}`);
  });

  test.afterAll(async () => {
    await context?.close();
  });

  test.beforeEach(() => {
    test.skip(!host, 'BEAGLE_E2E_REAL_SSH_HOST is not set (opt-in: a real host from ~/.ssh/config)');
  });

  test('a command runs on the host, not locally', async () => {
    // Not `uname -s`: ps-bash emulates uname and answers MINGW64_NT-<release> on every platform.
    // A file only a Linux kernel provides cannot be read on the Windows side by accident.
    await runCommand(page, 'cat /proc/sys/kernel/ostype');
    const output = executionOutput(page).last();
    await expect(output).toContainText('Linux', { timeout: 30_000 });
  });

  test('a TUI opens in a terminal on the host and exits cleanly', async () => {
    await textarea(page).fill('htop');
    await textarea(page).press('Enter');
    await expect(xtermContainer(page).last()).toBeVisible({ timeout: 30_000 });
    // htop's header names the load average; anything drawn proves the remote PTY is live.
    await expect.poll(() => readXtermContent(page), { timeout: 20_000 }).toMatch(/Load average|Tasks/i);
    await focusXterm(page);
    await page.keyboard.press('q');
    await expect(activePty(page)).toBeHidden({ timeout: 15_000 });
    await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });
  });
});
