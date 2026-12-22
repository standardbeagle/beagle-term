// e2e: windows: opens a Windows shell through WSL interop
import { resolve } from 'node:path';
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  checkWslFixture,
  checkWslSessionServer,
  closeAllSessions,
  focusXterm,
  getDefaultWslDistro,
  isWindows,
  readXtermContent,
  waitForSession,
} from '../fixtures';

/**
 * A Windows shell on a `wsl://` host (docs/features/windows-shells.md): picked by name, owned by the distro's
 * session server, and still the same shell after the window reloads.
 *
 * The boxes start WSL elevated, where a real user's daemon refuses; an E2E daemon opens it all the same
 * (BEAGLE_E2E_MINIMAL_SHELLS), and the terminal then says "Administrator".
 */
/** Kept after a pass, unlike a test's own output directory. */
const SHOTS = resolve(__dirname, '../../../test-results/windows-shell-shots');

test.describe.configure({ mode: 'serial' });

test.describe('a Windows shell through a WSL connection', () => {
  let context: BrowserContext | undefined;
  let page: Page;
  let why = 'only runs on Windows';

  test.beforeAll(async ({ browser }) => {
    test.setTimeout(240_000);
    if (!isWindows) return;
    why = 'WSL not available, or no session server for it';
    if (!(await checkWslFixture()) || !(await checkWslSessionServer())) return;
    const distro = await getDefaultWslDistro();
    if (!distro) return;
    context = await browser.newContext({ viewport: { width: 1280, height: 800 } });
    page = await context.newPage();
    await waitForSession(page, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
    why = '';
  });

  test.afterAll(async () => {
    await context?.close();
    if (context) await closeAllSessions();
  });

  test.beforeEach(() => test.skip(why !== '', why));

  const screen = () => expect.poll(() => readXtermContent(page), { timeout: 30_000 });

  async function type(line: string): Promise<void> {
    await focusXterm(page);
    await page.keyboard.type(line);
    await page.keyboard.press('Enter');
  }

  test('is offered by the New session picker with the computer\'s name, and opens as a terminal', async () => {
    test.setTimeout(120_000);
    await page.getByTestId('status-more').click();
    await page.getByTestId('status-menu-new').click();
    const row = page.locator('[data-shell="windows:pwsh"]');
    await expect(row).toBeVisible({ timeout: 30_000 });
    await expect(row).toContainText(/PowerShell 7 \(Windows · .+\)/);
    await expect(row).not.toHaveAttribute('aria-disabled', 'true');
    await page.screenshot({ path: `${SHOTS}/picker.png` });
    await row.click();

    await screen().toContain('PS ');
    // Computed by the shell, so the echo of the typing cannot match: Windows' own PowerShell, not the distro's.
    await type('$mark = 6*7; "shell-$mark-$IsWindows-$($env:BEAGLE_PROCESS_TOKEN.Length)"');
    await screen().toContain('shell-42-True-0');
    await page.screenshot({ path: `${SHOTS}/terminal.png` });
  });

  test('resizes with the window, and Ctrl+C stops a running program', async () => {
    test.setTimeout(120_000);
    const width = async (tag: string) => {
      await type(`"${tag}=" + [Console]::WindowWidth`);
      await screen().toMatch(new RegExp(`${tag}=\\d+`));
      return Number(new RegExp(`${tag}=(\\d+)`).exec(await readXtermContent(page))![1]);
    };
    const before = await width('wide');
    await page.setViewportSize({ width: 900, height: 800 });
    await page.waitForTimeout(1_500); // the resize is debounced on its way to the host
    expect(await width('narrow')).toBeLessThan(before);

    await type('ping -t 127.0.0.1');
    await screen().toMatch(/TTL=/);
    await focusXterm(page);
    await page.keyboard.press('Control+c');
    await type('"after-" + (20+1)');
    await screen().toContain('after-21');
  });

  test('is the same shell after the window reloads', async () => {
    test.setTimeout(180_000);
    // Not reload(): the address still says ?auto-session, which opens another tab in front.
    await page.goto('/');
    await screen().toContain('PS ');
    await type('"kept-$($mark + 1)"');
    await screen().toContain('kept-43');
    await page.screenshot({ path: `${SHOTS}/after-reload.png` });
  });
});
