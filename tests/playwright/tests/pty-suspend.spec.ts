// e2e: windows: drives WSL
import type { BrowserContext, Locator, Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { test, expect } from '../fixtures/shared';
import {
  waitForSession,
  textarea,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  checkSshFixture,
  isWindows,
} from '../fixtures';

/**
 * Ctrl+Z in a terminal on a Linux host suspends the program into the dock, and restoring it resumes it.
 *
 * It did nothing before: a PTY child of the session server is a session leader whose process group is
 * orphaned, and the kernel discards SIGTSTP sent to an orphaned group — `claude` on WSL simply ignored
 * Ctrl+Z. The daemon now runs every Linux PTY program as a job of a monitor-mode bash
 * (`JobControlParent`), sees the stop, and tells the GUI, which docks the block marked suspended and
 * gives the prompt back; restoring the card is `fg`.
 *
 * The program is `sed -u s/^/got-/`. Its `got-<line>` output exists only while it RUNS — the terminal
 * echoes a typed line even to a stopped program, so the echo alone would prove nothing.
 */
test.describe.configure({ mode: 'serial' });

const ACTIVE = '.desktop-content:not(.hidden)';

function pane(page: Page, token: string): Locator {
  return page
    .locator(`${ACTIVE} .exec-slot:not(.parked) .inline-pty:not(.exited)`)
    .filter({ hasText: `susp-ready-${token}` });
}

async function focusPane(p: Locator): Promise<void> {
  await p.locator('.xterm').click({ position: { x: 20, y: 6 } });
  await expect(p.locator('.xterm-helper-textarea')).toBeFocused({ timeout: 5_000 });
}

async function typeLine(p: Locator, line: string): Promise<void> {
  await focusPane(p);
  await p.page().keyboard.type(line);
  await p.page().keyboard.press('Enter');
}

const HOSTS = [
  {
    name: 'WSL',
    async uri(): Promise<string | null> {
      if (!isWindows || !(await checkWslFixture()) || !(await checkWslSessionServer())) return null;
      const distro = await getDefaultWslDistro();
      return distro ? `wsl://${distro}` : null;
    },
  },
  {
    name: 'SSH',
    async uri(): Promise<string | null> {
      return (await checkSshFixture()) ? 'workspace://testuser@beagle-test-ssh' : null;
    },
  },
];

for (const host of HOSTS) {
  test.describe(`Ctrl+Z on ${host.name}`, () => {
    let context: BrowserContext | undefined;
    let page: Page;
    let skipReason: string | null = null;

    test.beforeAll(async ({ browser }) => {
      test.setTimeout(240_000);
      const uri = await host.uri();
      if (!uri) {
        skipReason = `${host.name} fixture unavailable`;
        return;
      }
      context = await browser.newContext();
      page = await context.newPage();
      await waitForSession(page, `/?auto-session=${encodeURIComponent(uri)}`);
    });

    test.afterAll(async () => {
      await context?.close();
    });

    test('suspends the program into the dock, frees the prompt, and restoring resumes it', async () => {
      test.skip(skipReason !== null, skipReason ?? '');
      test.setTimeout(180_000);
      const token = randomUUID().slice(0, 8);

      await textarea(page).fill(`/x sh -c 'echo susp-ready-${token}; exec sed -u s/^/got-/'`);
      await textarea(page).press('Enter');
      const p = pane(page, token);
      await expect(p, 'the program never started').toHaveCount(1, { timeout: 60_000 });

      await typeLine(p, 'a1');
      await expect(p, 'the program is not running before Ctrl+Z').toContainText('got-a1', { timeout: 15_000 });

      // Ctrl+Z: the block leaves the desktop for the dock, marked suspended.
      await focusPane(p);
      await page.keyboard.press('Control+z');
      const card = page.locator('aside.dock-sidebar .dock-card').filter({ has: page.locator('[data-testid="dock-suspended"]') });
      await expect(card, 'Ctrl+Z did not suspend the program into the dock').toHaveCount(1, { timeout: 15_000 });
      await expect(p, 'the suspended block is still in front').toHaveCount(0, { timeout: 10_000 });

      // The prompt is the user's again: a command runs while the program waits.
      const freed = `prompt-free-${token}`;
      await textarea(page).fill(`echo ${freed}`);
      await textarea(page).press('Enter');
      await expect(page.locator(`${ACTIVE} .exec-slot:not(.parked)`).filter({ hasText: freed }).first(),
        'the prompt was not freed by the suspend').toBeVisible({ timeout: 30_000 });

      // Restore is `fg`: the program continues and handles input again.
      await card.first().locator('.dock-restore').click();
      await expect(card, 'the suspended card stayed after restore').toHaveCount(0, { timeout: 15_000 });
      await expect(p, 'the restored terminal did not come back').toHaveCount(1, { timeout: 30_000 });
      await typeLine(p, 'b2');
      await expect(p, 'the program did not resume after restore').toContainText('got-b2', { timeout: 15_000 });

      // A second suspend works too (a stopped job used to end the wrapper's loop).
      await focusPane(p);
      await page.keyboard.press('Control+z');
      await expect(card, 'a second Ctrl+Z did not suspend').toHaveCount(1, { timeout: 15_000 });
      await card.first().locator('.dock-restore').click();
      await expect(p).toHaveCount(1, { timeout: 30_000 });
      await typeLine(p, 'c3');
      await expect(p).toContainText('got-c3', { timeout: 15_000 });

      // End it: Ctrl+D closes sed's input and the block exits.
      await focusPane(p);
      await page.keyboard.press('Control+d');
      await expect(pane(page, token), 'the program did not exit on EOF').toHaveCount(0, { timeout: 15_000 });
    });
  });
}
